// Tier-3 harness: scripted input replay + screenshots, headless.
//
// WHY THIS EXISTS
// The Tier-0 probe (ProfilerRecorderSmokeTest) answers "can a custom marker be read per frame in a
// Development player". This file answers the next two questions, both of which previously needed a
// human at the keyboard:
//
//   1. MOVEMENT - does injected input actually move the player? Not "does the input object hold a
//      value", but "did transform.position change, in the right direction, and stop when released".
//   2. SCREENSHOTS - does the headless player render anything at all, and does the frame change over
//      time? Today nothing in this repo asserts that the tile atlas composites to a non-blank image.
//
// INPUT IS INJECTED AT THE DEVICE, NOT AT InputReader.
// Writing InputReader.MoveInput.Value directly is the obvious shortcut and it is worthless: the
// action callback (InputReader.SetupEventSubscriptions) assigns MoveInput.Value itself, so the
// injected value is overwritten and a broken binding chain still "passes". QueueStateEvent instead
// drives the real path:
//     KeyboardState -> 2DVector composite -> Move action -> performed -> MoveInput.Value
// so a wrong key, a broken composite or a disabled action map all show up as "the player did not
// move". That is the whole point of the test.
//
// SCREENSHOTS: BOTH PATHS IN ONE RUN, DELIBERATELY.
// docs/Perf_HeadlessProfileHarness_Feasibility.md recommends rendering into a RenderTexture over
// ScreenCapture.CaptureScreenshot, which reads the back buffer and "is not guaranteed under
// -batchmode with no window". That is a claim, not a measurement, and the answer decides the design.
// So each shot is taken BOTH ways and both are measured:
//     <tag>/shot_0000_rt.png     ScreenCapture.CaptureScreenshotIntoRenderTexture + ReadPixels
//     <tag>/shot_0000_file.png   ScreenCapture.CaptureScreenshot + read-back + decode
// Whichever produces non-blank pixels wins; the other is reported as blank with its statistics.
// CaptureScreenshotIntoRenderTexture is used rather than Camera.Render() because this project is URP
// and Camera.Render() is not the supported path under SRP; the URP render-request API would need a
// new asmdef reference on PFE.Core, and this does not.
//
// HOW TO RUN
//   PFE_Unity.exe -batchmode -logFile <WINDOWS path> -pfe-scenario move+shots \
//     -pfe-scenario-tag m1 -pfe-scenario-frames 180 -pfe-scenario-warmup 60 \
//     -pfe-scenario-move right -pfe-scenario-shots 4
//   ./run-scenario.sh move+shots m1
//
// REVIEW RECORDING (opt-in, netcheck only)
//   -pfe-scenario-record-fps 10 [-pfe-scenario-record-width 640 -pfe-scenario-record-height 360]
//   Writes <dir>/frames/frame_NNNNNN.png plus frames.txt from the first replicated snapshot to the
//   run's verdict, at one frame per `max(1, round(60 / fps))` frames. The player must NOT be launched
//   with -nographics: that flag is exactly "render nothing", so there is nothing to capture. The
//   orchestrator (tools/netcheck/Run-NetCheck.ps1 -Record) drops it, pins the window size and stitches
//   the two series side by side into review.webm.
//
// A HARD WATCHDOG, same as the Tier-0 probe, and for the same reason: on 2026-09-28 a throw inside
// Update() skipped the frame counter, so Finish() was never reached, Application.Quit() was never
// called and the player had to be killed from Task Manager - twice. A probe whose only exit is the
// end of its own measurement loop has no exit path at all. _updates increments OUTSIDE every try
// block and forces the exit.
//
// OUTPUT (player: %USERPROFILE%\AppData\LocalLow\DefaultCompany\PFE_Unity\ProfilerCaptures\scenario\)
//   scenario_<tag>_<stamp>.csv   one row per frame: phase, position, live input, shot index
//   scenario_<tag>_<stamp>.txt   verdict: movement deltas, screenshot statistics, pass/fail
//   scenario_<tag>_<stamp>/      the PNGs

using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PFE.Core.Input;
using PFE.Core.Scripting;
using PFE.Entities.Player;
// `using System;` is deliberately absent: this file writes `Object` for UnityEngine.Object in a
// dozen places, and importing System makes every one of them CS0104 ambiguous. Exception and
// StringComparison are spelled `System.…` at their two call sites instead.
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using VContainer;

namespace PFE.Core.Profiling
{
    public sealed class PfeScenarioTest : MonoBehaviour
    {
        // ── Command line ─────────────────────────────────────────────────────────────

        const string EnableArg = "-pfe-scenario";
        const string TagArg = "-pfe-scenario-tag";
        const string DirArg = "-pfe-scenario-dir";
        const string FramesArg = "-pfe-scenario-frames";
        const string WarmupArg = "-pfe-scenario-warmup";
        const string MoveArg = "-pfe-scenario-move";
        const string ShotsArg = "-pfe-scenario-shots";
        const string ShotModeArg = "-pfe-scenario-shotmode";

        // ── netcheck ─────────────────────────────────────────────────────────────────
        // `-pfe-scenario netcheck` replaces the move/shots script with a phase machine that waits for
        // real conditions instead of counting frames: connected, baseline applied, room entered,
        // enemies projected. See NetCheckTick(). The alternative — a fixed sleep — is what makes a
        // net harness report "passed" on the machine where the client was simply slow to join.
        const string NetRoomXArg = "-pfe-scenario-net-room-x";
        const string NetRoomYArg = "-pfe-scenario-net-room-y";
        const string NetConnectSecondsArg = "-pfe-scenario-net-connect-seconds";
        const string NetBaselineSecondsArg = "-pfe-scenario-net-baseline-seconds";
        const string NetEnemySecondsArg = "-pfe-scenario-net-enemy-seconds";
        const string NetHoldSecondsArg = "-pfe-scenario-net-hold-seconds";
        const string NetTotalSecondsArg = "-pfe-scenario-net-total-seconds";
        // The optional steps that run after the room and enemy phases. A comma list, because the
        // interesting runs are combinations: "move,fire" is one session that proves both channels,
        // and two separate sessions would double the wall-clock cost of every regression run.
        const string NetSuiteArg = "-pfe-scenario-net-suite";
        const string NetMoveSecondsArg = "-pfe-scenario-net-move-seconds";
        const string NetFireSecondsArg = "-pfe-scenario-net-fire-seconds";

        // Opt-in review recording. 0 fps = off, and "off" means the coroutine is never started: a
        // recorder that runs and throws frames away still pays a capture and a GPU readback per
        // frame, which is exactly the kind of cost that quietly changes the thing being measured.
        const string RecordFpsArg = "-pfe-scenario-record-fps";
        const string RecordWidthArg = "-pfe-scenario-record-width";
        const string RecordHeightArg = "-pfe-scenario-record-height";
        const int DefaultRecordWidth = 640;
        const int DefaultRecordHeight = 360;
        // Bounded because the orchestrator stitches whatever it finds: 600 frames at 10 fps is a
        // minute of review, and an unbounded capture would fill a run directory at 60 fps for the
        // length of a whole session.
        const int MaxRecordFrames = 600;
        // The stride is derived from a 60 Hz reference so "10 fps" means the same thing on a machine
        // running at 30 as on one running at 200.
        const float RecordStrideBase = 60f;

        // WALL-CLOCK seconds, not frames. A frame is a fixed slice of time only if the frame rate is
        // bounded, and in a headless Development player it is not - 600 frames is one second at
        // 600 fps and ten at 60. "The client did not connect" is a duration, so every timeout here
        // is one. PfeNetCheck pins the frame rate as well, but the gates no longer depend on it.
        const float DefaultNetConnectSeconds = 20f;
        const float DefaultNetBaselineSeconds = 25f;
        const float DefaultNetEnemySeconds = 30f;
        const float DefaultNetHoldSeconds = 3f;
        const float DefaultNetTotalSeconds = 120f;
        const float DefaultNetMoveSeconds = 4f;
        const float DefaultNetFireSeconds = 3f;

        // How far the PEER's body has to travel before the move step counts as replicated, in game
        // pixels. Small on purpose: a threshold near the distance the local player covers would turn
        // every slow snapshot into a failure, and the question here is "did the peer's copy of me
        // move at all", not "did it move as far as I did". 12 px is a couple of tiles' worth of
        // clearance — far above interpolation jitter, far below what four seconds of walking covers.
        const float NetMoveDistancePixels = 12f;

        // PhaseSentinel: the "run is alive but this phase never satisfied its precondition" row.
        // Deliberately not zero-based from the move phases: a netcheck CSV and a move CSV must be
        // distinguishable by their phase column alone, without reading the file name.
        //
        // Numbered in the order the machine walks them, including the optional steps. The steps sit
        // BETWEEN enemies and hold because that is when they run; numbering them after Done would
        // have left a reader of the CSV watching the phase column go 13 -> 17 -> 14 -> 16 and
        // concluding the run restarted.
        const int PhaseNetWait = 10;        // waiting to connect
        const int PhaseNetBaseline = 11;    // connected; waiting for the first replicated snapshot
        const int PhaseNetRoom = 12;        // sending the room transition, waiting for it to apply
        const int PhaseNetEnemies = 13;     // room is live; waiting for projected enemy records
        const int PhaseNetMove = 14;        // suite: walking, waiting for the peer's body to follow
        const int PhaseNetFire = 15;        // suite: firing, waiting for the peer to see the shot
        const int PhaseNetHold = 16;        // every step done; letting the stream run
        const int PhaseNetDone = 17;        // the run's own verdict is in
        const int PhaseNetFailed = 18;      // a precondition could not be met; recorded, not thrown

        // Step ids. Deliberately NOT the phase numbers that run them: a step is a request ("move"),
        // a phase is a state the machine is in. Sharing the numbering made the suite string and the
        // CSV's phase column look interchangeable, and they are not — the same step runs in a phase
        // whose number changes the moment another step is inserted before it.
        const int NetStepMove = 1;
        const int NetStepFire = 2;

        /// <summary>One suite step: its command-line name, its id, and the phase that runs it.</summary>
        readonly struct NetStepDef
        {
            public readonly string Name;
            public readonly int Id;
            public readonly int Phase;
            public NetStepDef(string name, int id, int phase) { Name = name; Id = id; Phase = phase; }
        }

        /// <summary>
        /// The step vocabulary, and the ONLY place a step is enumerated.
        ///
        /// <para>Everything that used to be a second list now reads this: <c>all</c>'s expansion, the
        /// name-to-id dispatch, <see cref="NextStep"/>'s id-to-phase lookup and the summary's id-to-name.
        /// They were four hand-maintained parallel lists, which is a shape that fails silently rather
        /// than loudly: adding a third step would have left <c>-Suite all</c> covering two of them, and
        /// the id-to-phase ternary would have routed the third into `fire`'s phase — a run that reports
        /// a clean verdict for a step it never executed. One row here, and every one of those follows.</para>
        ///
        /// <para>Order is the order <c>all</c> runs in. <c>move,fire</c> and <c>fire,move</c> are
        /// different runs (walking while firing vs firing standing still), so this order is a decision,
        /// not an accident: walk first, then shoot from where the walk ended.</para>
        /// </summary>
        static readonly NetStepDef[] NetStepTable =
        {
            new NetStepDef("move", NetStepMove, PhaseNetMove),
            new NetStepDef("fire", NetStepFire, PhaseNetFire),
        };


        const int DefaultFrames = 180;
        const int DefaultWarmup = 60;
        const int DefaultShots = 4;
        const int MaxFrames = 20000;

        // ── Phases ───────────────────────────────────────────────────────────────────
        // 0 settle (no input) -> 1 hold the direction -> 2 release (no input).
        // Phase 2 is not decoration: without it "the player moved" cannot be distinguished from
        // "something else moved the player", and it proves the release path (Move.canceled ->
        // MoveInput.Value = zero) actually reaches the controller.
        const int PhaseSettle = 0;
        const int PhaseHold = 1;
        const int PhaseRelease = 2;

        // ── State ────────────────────────────────────────────────────────────────────

        PlayerController _player;
        InputReader _input;
        Camera _camera;
        GameLifetimeScope _scope;
        // Frame on which the player was FIRST resolved, or -1. The player is not a scene-authored
        // object - it is a prefab instance that MapBridge.SpawnPlayer repositions once a room has
        // loaded - so the settle baseline is only valid from the frame the player actually exists.
        // Without this, a player resolved after the warmup would be differenced against the default
        // (0,0) and the reported displacement would be pure noise.
        int _playerFirstFrame = -1;

        int _measuredFrames;
        int _warmupFrames;
        int _totalFrames;
        int _shotCount;
        int _holdEndFrame;
        string _tag;
        string _dirOverride;
        string _moveName;
        Key[] _holdKeys;
        Key[] _holdKeysWithNudge;

        /// <summary>
        /// The key the netcheck steps knock on the door with while the player is not in control.
        ///
        /// <para><b>F7 is free on purpose.</b> The important-message popup (<c>ImpMessView</c>)
        /// dismisses on ANY key press — <c>keyboard.anyKey.wasPressedThisFrame</c>, the oracle's
        /// "ctr.active" — and while it is up it sets <c>ModalInputBlocked</c>, which closes
        /// <c>ControlActive</c> and zeroes the move vector in <c>LocalPlayerInputSampler</c>. So the
        /// walk cannot start until something presses a key, and a headless run has nothing to press
        /// with. Every other function key is taken: F1-F6 and F8-F10 are debug overlays, F11 is
        /// fullscreen, and the rest of the keyboard is bound by <c>InputReader</c>.</para>
        /// </summary>
        const Key DismissKey = Key.F7;

        bool _wantsRt;
        bool _wantsFile;

        // Per-frame rows. Preallocated: a per-frame allocation would make this harness the thing
        // being measured.
        int[] _phase;
        float[] _posX;
        float[] _posY;
        float[] _inputX;
        float[] _inputY;
        // ── netcheck state ───────────────────────────────────────────────────────────
        bool _netCheck;
        int _netRoomX, _netRoomY;
        float _netConnectSeconds, _netBaselineSeconds, _netEnemySeconds, _netHoldSeconds;
        float _netTotalSeconds;
        // The clock the phase budget is measured on. Wall clock, NOT frames: a Development player is
        // not a UNITY_SERVER build, so the server-side frame-rate clamp is compiled out and the frame
        // rate is whatever the machine gives. Counting frames made every timeout depend on the host's
        // FPS - at 500 FPS a "600 frame" baseline timeout is 1.2 seconds, which is shorter than the
        // client's launch delay, so the host gave up before the client had even started.
        float _netStartTime;            // unscaledTime at the first netcheck tick
        float _netPhaseStartTime;       // unscaledTime when the current phase was entered
        bool _netClockStarted;
        int _netPhase = PhaseNetWait;
        int _netConnectFrame = -1;      // first frame the transport reported joined
        int _netBaselineFrame = -1;     // first frame a snapshot had been applied
        int _netRoomFrame = -1;         // first frame the room transition had been applied
        int _netEnemiesFrame = -1;      // first frame a mirrored unit existed in the active room
        string _netFailReason;          // non-null once a precondition failed
        bool _roomRequested;
        int _netRoomBefore;             // host: roomTx applied count before the request
        int _netRoomSentBefore;         // client: roomTx sent count before the request

        // ── the optional suite steps ──────────────────────────────────────────────────
        // The requested steps, in order, and where the machine is in that list. A list rather than
        // a set of bools: the steps are run in the order they were asked for, and `move,fire` and
        // `fire,move` are different runs - one fires while walking, the other fires standing still.
        readonly List<int> _netSteps = new List<int>();
        // -1 so NextStep()'s increment lands on the first requested step. Starting at 0 skipped it
        // and ran the suite one step short, which reads as "the last step never happened".
        int _netStepIndex = -1;
        // Non-null when the suite string named a step that does not exist. Checked on the first tick.
        string _netSuiteError;
        float _netMoveSeconds, _netFireSeconds;
        // Set on the first tick of a step phase and cleared on entry to any phase: the step baselines
        // have to be sampled once, AFTER the phase starts, because the peer's body may still be
        // interpolating toward its first target when the previous phase ends.
        bool _netStepSampled;
        // Whether a step has pressed anything. The release is guarded on it so a run with no suite
        // never touches the input system at all: InjectKeys creates a virtual keyboard when there is
        // none, and a base netcheck must not add a device to the process just to release keys nobody
        // pressed.
        bool _netKeysHeld;
        bool _netMouseHeld;
        float _netPeerX0, _netPeerY0;   // the peer's body, as THIS machine draws it, at step entry
        float _netLocalX0, _netLocalY0; // this machine's own player, at step entry
        int _netPeerShots0;             // host: rounds the peer's sim body had fired at step entry
        int _netPeerFire0;              // client: fire clips the peer's view body had been given
        int _netPeerProjectiles0;       // client: views built for stream rounds at step entry
        // The step's precondition latch. A step phase may not sample its baselines until the body it
        // is about to move exists: `map.spawnPlayer` runs ~11 s after boot, and everything before
        // that is a player with no simulation attached, which cannot walk no matter what input it
        // gets. Cleared by Enter() for every phase, so the wait is per step rather than per run.
        bool _netStepArmed;

        // Per-frame net columns. -1 means "the session has not published this yet", which the checker
        // distinguishes from 0 ("the session says zero").
        int[] _netTicks;
        int[] _netLocalProj;
        int[] _netProjUnits;
        int[] _netProjPlayers;
        int[] _netSync;
        int[] _netLive;
        int[] _netRoomTxApplied;
        int[] _netSnapOther;
        int[] _netSnapSelf;
        // Where this machine drew the peer's body, per frame, in Unity WORLD units - the same space
        // as posX/posY and as the CSV's peerX/peerY columns. NaN when no body row was published.
        // NaN rather than 0 because 0 is a legitimate position and "no body" is not: a move
        // assertion that read the absence as the origin would report a huge displacement the
        // moment the peer's body was finally built.
        float[] _netPeerX;
        float[] _netPeerY;
        // The peer's fire evidence, per frame, as the body row carried it. Kept as a SERIES rather
        // than read once at the end because the row disappears: the host outlives the client, the
        // client's departure destroys the peer body, and the panel then has no row to harvest
        // `shots=` from. That is why the host sidecar's `row.shots` is absent on every dump - the
        // counter existed all along, but only in the frames before the disconnect.
        int[] _netPeerShots;
        int[] _netPeerFire;
        int[] _netPeerProjectiles;
        // The two gates that can zero the move vector, per frame, as 0/1. `inputX` is the RAW action
        // value, so these are what turn "inputX was zero" into a cause: input never arrived
        // (inputX=0), it arrived and the control lock refused it (control=0), or it arrived and an
        // interface had the world frozen (paused=1). Without them a walk that never happened has
        // three indistinguishable explanations and the failure line can only say "with D held".
        int[] _netControl;
        int[] _netPaused;

        int[] _shotIndex;
        int[] _unityFrame;

        int _frame;
        // Incremented OUTSIDE every try block - the watchdog depends on it, so nothing may skip it.
        int _updates;
        int _exceptions;
        string _lastException = "(none)";
        bool _finished;
        readonly System.Diagnostics.Stopwatch _wall = new System.Diagnostics.Stopwatch();

        // ── Screenshots ──────────────────────────────────────────────────────────────

        RenderTexture _rt;
        Texture2D _rtReadback;
        int _shotW, _shotH;
        readonly List<ShotResult> _shots = new List<ShotResult>();
        // file-path captures are asynchronous: remember which frame each was requested on so the
        // read-back happens after the encoder has written it.
        readonly List<PendingFileShot> _pendingFileShots = new List<PendingFileShot>();
        string _shotDir;

        // ── Review recording (opt-in) ─────────────────────────────────────────────────
        // A frame series per side, stitched side-by-side by the orchestrator into one video. It is
        // the only artifact that answers "what did the two players actually SEE", which no counter
        // can: "the peer's body moved 12 px" and "the peer's body was drawn half a room away" are
        // both consistent with every number this harness publishes.
        int _recordFps;
        int _recordStride = 1;
        int _recordW = 640;
        int _recordH = 360;
        int _recordCount;
        bool _recordArmed;
        bool _recordStarted;
        bool _recordPending;
        int _recordPendingFrame;
        int _recordPendingPhase;
        int _recordErrors;
        RenderTexture _recordRt;
        RenderTexture _recordFlipRt;
        Texture2D _recordTex;
        string _recordDir;
        readonly List<string> _recordManifest = new List<string>();

        struct PendingFileShot
        {
            public int Index;
            public int RequestedFrame;
            public string Path;
        }

        sealed class ShotResult
        {
            public int Index;
            public string Mode;      // "rt" | "file"
            public bool Written;
            public string Path;
            public string Note = "";
            public int Width;
            public int Height;
            public double Mean;
            public double Std;
            public string Fingerprint = "";

            public bool NonBlank => Written && Std >= 1.0 && Mean >= 1.0;
        }

        // ── Entry hook ───────────────────────────────────────────────────────────────

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Hook()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            if (!HasArg(args, EnableArg)) return;

            var go = new GameObject("[PfeScenarioTest]");
            Object.DontDestroyOnLoad(go);
            var test = go.AddComponent<PfeScenarioTest>();
            test.Configure(args);
        }

        static bool HasArg(string[] args, string name)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, name, System.StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static int IntArg(string[] args, string name, int fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int value))
                {
                    return value;
                }
            }
            return fallback;
        }

        /// <summary>
        /// A decimal argument. <c>InvariantCulture</c> for the same reason as <see cref="IntArg"/>: a
        /// machine whose decimal separator is a comma would otherwise read "20.5" as 205, and the
        /// timeout would silently become ten times longer.
        /// </summary>
        static float FloatArg(string[] args, string name, float fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture,
                        out float value))
                {
                    return value;
                }
            }
            return fallback;
        }

        static string StringArg(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return fallback;
        }

        void Configure(string[] args)
        {
            // `-pfe-scenario move+shots` and `-pfe-scenario shots` are both valid; the value itself
            // selects the work, so only its PRESENCE is required.
            string mode = StringArg(args, EnableArg, "move+shots").ToLowerInvariant();
            bool wantsMove = mode.Contains("move") || mode.Contains("all");
            bool wantsShots = mode.Contains("shot") || mode.Contains("all");
            if (!wantsMove && !wantsShots) wantsMove = true;

            _netCheck = mode.Contains("netcheck");
            if (_netCheck)
            {
                // netcheck is its own script. It drives no keyboard and takes no screenshots: the
                // subject is the wire, and a shot of a headless back buffer says nothing about it.
                wantsMove = false;
                wantsShots = false;

                _netRoomX = IntArg(args, NetRoomXArg, int.MinValue);
                _netRoomY = IntArg(args, NetRoomYArg, int.MinValue);
                _netConnectSeconds = Mathf.Clamp(FloatArg(args, NetConnectSecondsArg, DefaultNetConnectSeconds), 1f, 600f);
                _netBaselineSeconds = Mathf.Clamp(FloatArg(args, NetBaselineSecondsArg, DefaultNetBaselineSeconds), 1f, 600f);
                _netEnemySeconds = Mathf.Clamp(FloatArg(args, NetEnemySecondsArg, DefaultNetEnemySeconds), 1f, 600f);
                _netHoldSeconds = Mathf.Clamp(FloatArg(args, NetHoldSecondsArg, DefaultNetHoldSeconds), 0f, 600f);
                _netTotalSeconds = Mathf.Clamp(FloatArg(args, NetTotalSecondsArg, DefaultNetTotalSeconds), 5f, 1800f);
                _netMoveSeconds = Mathf.Clamp(FloatArg(args, NetMoveSecondsArg, DefaultNetMoveSeconds), 0.5f, 60f);
                _netFireSeconds = Mathf.Clamp(FloatArg(args, NetFireSecondsArg, DefaultNetFireSeconds), 0.5f, 60f);

                ParseNetSuite(StringArg(args, NetSuiteArg, string.Empty));

                // The phase budget above is in seconds, but the artifact is frame-indexed and the
                // panel is rebuilt on a frame cadence, so the rate still has to be bounded or a
                // second of wall clock buys 500 rows on one machine and 30 on another. Capped here
                // as well as in PfeNetCheck because netcheck must not depend on a flag that belongs
                // to the forensics dump: the two set the same constant, so whichever hook runs
                // second is a no-op. Update() re-asserts it, because FishNet writes
                // targetFrameRate back to 500 when the session connects.
                PfeNetCheck.EnforceFrameRate();
            }

            _measuredFrames = Mathf.Clamp(IntArg(args, FramesArg, DefaultFrames), 1, MaxFrames);
            _warmupFrames = Mathf.Clamp(IntArg(args, WarmupArg, DefaultWarmup), 0, MaxFrames);
            _shotCount = wantsShots ? Mathf.Clamp(IntArg(args, ShotsArg, DefaultShots), 0, 64) : 0;
            _tag = Sanitize(StringArg(args, TagArg, "scenario"));

            // Where the CSV and the summary land. Without this the file goes to
            // persistentDataPath/ProfilerCaptures/scenario, which is ONE directory shared by every
            // process on the machine - so the host and the client write into the same folder, and a
            // harness looking in <run>/host cannot find either. Naming the directory per side is what
            // makes a paired diff possible at all.
            _dirOverride = StringArg(args, DirArg, null);
            _moveName = StringArg(args, MoveArg, "right").ToLowerInvariant();
            _holdKeys = KeysFor(_moveName);
            // The same keys plus the dismiss nudge, built ONCE: the nudge runs inside the move phase,
            // which is the one place in this harness that measures timing, so it must not allocate
            // per frame.
            _holdKeysWithNudge = new Key[_holdKeys.Length + 1];
            System.Array.Copy(_holdKeys, _holdKeysWithNudge, _holdKeys.Length);
            _holdKeysWithNudge[_holdKeys.Length] = DismissKey;

            string shotMode = StringArg(args, ShotModeArg, "both").ToLowerInvariant();
            _wantsRt = shotMode == "both" || shotMode == "rt";
            _wantsFile = shotMode == "both" || shotMode == "file";

            // Review recording. Parsed up front rather than lazily on the first captured frame, so a
            // run that asked for a video and produced none says so in its summary instead of looking
            // exactly like a run that never asked.
            _recordFps = Mathf.Clamp(IntArg(args, RecordFpsArg, 0), 0, 60);
            if (_recordFps > 0)
            {
                _recordStride = Mathf.Max(1, Mathf.RoundToInt(RecordStrideBase / _recordFps));
                _recordW = Mathf.Clamp(IntArg(args, RecordWidthArg, DefaultRecordWidth), 64, 3840);
                _recordH = Mathf.Clamp(IntArg(args, RecordHeightArg, DefaultRecordHeight), 64, 2160);
                // Only the netcheck phase machine has a window worth recording. A plain move/shot run
                // would arm the coroutine and then never capture, which reads as a broken recorder.
                _recordArmed = _netCheck;
                if (!_netCheck)
                {
                    Debug.LogWarning("[Scenario] -pfe-scenario-record-fps needs -pfe-scenario netcheck; " +
                                     "recording disabled.");
                }
            }

            _totalFrames = _warmupFrames + _measuredFrames;
            _holdEndFrame = _warmupFrames + _measuredFrames / 2;

            if (_netCheck)
            {
                // The phase budget is wall-clock, but the CSV is frame-indexed and every column is a
                // preallocated array of _totalFrames. Size those from the budget at the harness frame
                // cap, with headroom: a run that reaches the wall-clock cap must never run off the
                // end of its own artifact, because the artifact is the only thing a verdict reads.
                int budgetFrames = Mathf.CeilToInt(_netTotalSeconds * PfeNetCheck.HarnessFrameRate) + 600;
                if (budgetFrames > _totalFrames) _totalFrames = budgetFrames;
            }

            _phase = new int[_totalFrames];
            _posX = new float[_totalFrames];
            _posY = new float[_totalFrames];
            _inputX = new float[_totalFrames];
            _inputY = new float[_totalFrames];
            _shotIndex = new int[_totalFrames];
            _unityFrame = new int[_totalFrames];
            for (int i = 0; i < _totalFrames; i++) _shotIndex[i] = -1;

            if (_netCheck)
            {
                _netTicks = new int[_totalFrames];
                _netLocalProj = new int[_totalFrames];
                _netProjUnits = new int[_totalFrames];
                _netProjPlayers = new int[_totalFrames];
                _netSync = new int[_totalFrames];
                _netLive = new int[_totalFrames];
                _netRoomTxApplied = new int[_totalFrames];
                _netSnapOther = new int[_totalFrames];
                _netSnapSelf = new int[_totalFrames];
                _netPeerX = new float[_totalFrames];
                _netPeerY = new float[_totalFrames];
                _netPeerShots = new int[_totalFrames];
                _netPeerFire = new int[_totalFrames];
                _netPeerProjectiles = new int[_totalFrames];
                _netControl = new int[_totalFrames];
                _netPaused = new int[_totalFrames];
                for (int i = 0; i < _totalFrames; i++)
                {
                    _netTicks[i] = -1;
                    _netLocalProj[i] = -1;
                    _netProjUnits[i] = -1;
                    _netProjPlayers[i] = -1;
                    _netSync[i] = -1;
                    _netLive[i] = -1;
                    _netRoomTxApplied[i] = -1;
                    _netSnapOther[i] = -1;
                    _netSnapSelf[i] = -1;
                    _netPeerX[i] = float.NaN;
                    _netPeerY[i] = float.NaN;
                    _netPeerShots[i] = -1;
                    _netPeerFire[i] = -1;
                    _netPeerProjectiles[i] = -1;
                }
            }

            // Tests must not make noise. Harness detail, not game behaviour: the user had to kill
            // hung players by hand twice; loud audio on top of that is just rude.
            AudioListener.volume = 0f;
            AudioListener.pause = true;

            _shotDir = null;

            _wall.Start();

            Debug.Log($"[Scenario] start mode={mode} tag={_tag} warmup={_warmupFrames} " +
                      $"frames={_measuredFrames} move={_moveName} shots={_shotCount} " +
                      $"shotmode={shotMode} isDebugBuild={Debug.isDebugBuild} " +
                      $"batchmode={Application.isBatchMode} screen={Screen.width}x{Screen.height}");
            if (_netCheck)
            {
                Debug.Log($"[Scenario] netcheck room=({_netRoomX},{_netRoomY}) " +
                          $"seconds connect={_netConnectSeconds} baseline={_netBaselineSeconds} " +
                          $"enemies={_netEnemySeconds} hold={_netHoldSeconds} " +
                          $"total={_netTotalSeconds} framerate={Application.targetFrameRate}");
            }
        }

        static Key[] KeysFor(string name)
        {
            switch (name)
            {
                case "left": return new[] { Key.A };
                case "up": return new[] { Key.W };
                case "down": return new[] { Key.S };
                case "right": return new[] { Key.D };
                case "none": return new Key[0];
                default: return new[] { Key.D };
            }
        }

        static Vector2 ExpectedDirection(string name)
        {
            switch (name)
            {
                case "left": return new Vector2(-1f, 0f);
                case "up": return new Vector2(0f, 1f);
                case "down": return new Vector2(0f, -1f);
                default: return new Vector2(1f, 0f);
            }
        }

        // ── Per-frame ────────────────────────────────────────────────────────────────

        void Update()
        {
            if (_finished) return;
            if (_phase == null) return;

            // Before the frame counter, and every frame: FishNet's NetworkManager writes
            // Application.targetFrameRate from its own FrameRate (default MAXIMUM_FRAMERATE = 500)
            // whenever a connection state changes, so the pin applied in Configure() is gone the
            // moment the session connects - which is precisely when _totalFrames stops meaning a
            // duration. See PfeNetCheck.EnforceFrameRate.
            PfeNetCheck.EnforceFrameRate();

            // Started here rather than in Configure: StartCoroutine on a component whose GameObject
            // is not active yet throws, and Configure runs during the launch hook, before the
            // scenario object is necessarily live. One frame of delay costs one frame of video.
            if (_recordArmed && !_recordStarted)
            {
                _recordStarted = true;
                StartCoroutine(RecordLoop());
            }

            _updates++;

            // HARD WATCHDOG - see the header. No exception can skip this, because _updates is
            // incremented above the try block.
            if (_updates > _totalFrames + 120)
            {
                Finish();
                return;
            }

            try
            {
                Tick();
            }
            catch (System.Exception e)
            {
                _exceptions++;
                _lastException = e.GetType().Name + ": " + e.Message;
                if (_exceptions <= 3)
                {
                    Debug.LogError($"[Scenario] tick threw (frame {_frame}): {_lastException}");
                }
            }
        }

        void Tick()
        {
            if (_frame >= _totalFrames)
            {
                Finish();
                return;
            }

            // Lazy, and every frame until it succeeds: at AfterSceneLoad the container may not be
            // built yet, and a null here would be a timing artefact rather than a wiring fault.
            ResolveSceneObjects();

            if (_netCheck)
            {
                NetCheckTick();
                return;
            }

            int phase = _frame < _warmupFrames
                ? PhaseSettle
                : (_frame < _holdEndFrame ? PhaseHold : PhaseRelease);

            // Injection happens on the phase BOUNDARY, not every frame. The Input System device holds
            // its state until it is changed, so re-queueing the same state every frame is pointless;
            // and the release must be a distinct event, because Move.canceled is what zeroes
            // MoveInput.Value.
            int previousPhase = _frame > 0 ? _phase[_frame - 1] : PhaseSettle;
            if (_frame == 0 || phase != previousPhase)
            {
                InjectFor(phase);
            }

            _phase[_frame] = phase;
            if (_player != null)
            {
                Vector3 p = _player.transform.position;
                _posX[_frame] = p.x;
                _posY[_frame] = p.y;
            }
            // The LIVE input the controller will read this frame. If this stays zero while keys are
            // held, the binding chain is broken and the movement verdict below is meaningless - so
            // it is recorded rather than assumed.
            if (_input != null)
            {
                Vector2 live = _input.CurrentMoveInput;
                _inputX[_frame] = live.x;
                _inputY[_frame] = live.y;
            }
            // Fully qualified on purpose: `namespace PFE.Core.Time` exists, so a bare `Time` inside
            // PFE.Core.* resolves to that namespace, not UnityEngine.Time (CS0234).
            _unityFrame[_frame] = UnityEngine.Time.frameCount;

            if (_shotCount > 0 && IsShotFrame(_frame, out int shotIdx))
            {
                _shotIndex[_frame] = shotIdx;
                BeginShot(shotIdx);
            }

            PumpFileShotReadbacks();

            _frame++;
        }

        /// <summary>
        /// Evenly spaced inside the MEASURED window (not the warmup), so shots land on frames where
        /// the player is actually moving rather than on scene-load frames that are already known to
        /// dominate the run.
        /// </summary>
        bool IsShotFrame(int frame, out int index)
        {
            index = -1;
            if (frame < _warmupFrames) return false;
            int span = _totalFrames - _warmupFrames;
            for (int i = 0; i < _shotCount; i++)
            {
                int at = _warmupFrames + (int)((long)span * (i + 1) / (_shotCount + 1));
                if (at == frame)
                {
                    index = i;
                    return true;
                }
            }
            return false;
        }

        // ── netcheck phase machine ──────────────────────────────────────────────────

        /// <summary>
        /// The net script, as a sequence of CONDITIONS rather than a sequence of sleeps.
        ///
        /// <para><b>Why a phase machine and not a timeline.</b> A frame-scheduled script encodes "the
        /// client is connected by frame 300", which is true on the machine that wrote it. On a slower
        /// one the room step fires before the session exists, no transition is sent, and the run
        /// reaches its frame budget with all counters zero — reported as a net fault when it is a
        /// timing fault. Every transition below therefore waits on the readback that the NEXT phase
        /// needs, and the CSV carries the frame each one was met on, so a failure points at the step
        /// that did not happen instead of at the end of the run.</para>
        ///
        /// <para><b>Why a timeout is a recorded verdict and not an exception.</b> The whole value of
        /// this harness is the artifact it leaves behind. A throw unwinds past the CSV writer and
        /// leaves nothing; a phase recorded as <see cref="PhaseNetFailed"/> plus a reason string keeps
        /// the run readable and lets the checker say which step stalled.</para>
        ///
        /// <para><b>The precondition rule.</b> No phase may report success on the frame its own
        /// precondition is missing. Concretely: the enemy phase cannot be judged before the room
        /// phase applied (a projection from the OLD room would satisfy "units were projected"), and
        /// the baseline phase cannot be judged before the session has published a tick count. Each
        /// gate below names the readback it waits on, and a missing readback is a failed phase, never
        /// a default.</para>
        /// </summary>
        void NetCheckTick()
        {
            NetReadbacks rb = ReadNetReadbacks();

            // The clock starts on the first tick, not in Configure: the gap between arming and the
            // first tick is the scene load, and charging the budget for it would shorten every
            // timeout by however long the map took to come up.
            if (!_netClockStarted)
            {
                _netClockStarted = true;
                _netStartTime = UnityEngine.Time.unscaledTime;
                _netPhaseStartTime = _netStartTime;

                // A bad suite string is reported on the first tick, before any phase can look
                // healthy. Configure is too early (Fail writes a phase, and the CSV is not sized
                // yet), and waiting for a phase to notice would let a typo produce a green run.
                if (_netSuiteError != null) Fail("suite", _netSuiteError);
            }

            if (_netPhase != PhaseNetDone && _netPhase != PhaseNetFailed)
            {
                // The run-level cap. Per-phase timeouts cannot bound a run whose phases each succeed
                // slowly, and a host that waits for its peer to leave (see PhaseNetHold) has no other
                // way out. Recording it as a failure names the phase it died in, which is the one
                // piece of information a hung run would otherwise lose.
                float elapsed = UnityEngine.Time.unscaledTime - _netStartTime;
                if (elapsed > _netTotalSeconds)
                {
                    Fail("budget", $"run exceeded {_netTotalSeconds:0.#}s after {elapsed:0.0}s in phase " +
                                   $"{_netPhase} (ticks={Fmt(rb.Ticks)} peers={Fmt(rb.Peers)})");
                }
                else
                {
                    AdvanceNetCheck(rb);
                }
            }

            // The row is written AFTER the advance, and that ordering is the whole point. Writing it
            // first recorded the phase the run was LEAVING: a run that reached the verdict frame
            // wrote 14 (hold) and then closed the file, so the CSV's last row never said 15 and a
            // checker asking "did this run finish" answered no on every healthy run.
            _phase[_frame] = _netPhase;
            _netTicks[_frame] = rb.Ticks;
            _netLocalProj[_frame] = rb.LocalProjected;
            _netProjUnits[_frame] = rb.ProjectedUnits;
            _netProjPlayers[_frame] = rb.ProjectedPlayers;
            _netSync[_frame] = rb.SyncedUnits;
            _netLive[_frame] = rb.LiveUnits;
            _netRoomTxApplied[_frame] = rb.RoomApplied;
            _netSnapOther[_frame] = rb.SnapshotsOtherRoom;
            _netSnapSelf[_frame] = rb.SnapshotsThisRoom;
            // NaN, not 0, when no body row carried a position: the checker has to be able to tell
            // "the peer's body was not published" from "the peer was standing at the origin".
            _netPeerX[_frame] = rb.HasPeer ? rb.PeerX : float.NaN;
            _netPeerY[_frame] = rb.HasPeer ? rb.PeerY : float.NaN;
            _netPeerShots[_frame] = rb.HasPeer ? rb.PeerShots : -1;
            _netPeerFire[_frame] = rb.HasPeer ? rb.PeerFire : -1;
            _netPeerProjectiles[_frame] = rb.HasPeer ? rb.PeerProjectiles : -1;
            // The LOCAL player's position, in the same world space as peerX/peerY. Written here and
            // not only in Tick(): a netcheck run never executes Tick(), so every row of every
            // netcheck CSV carried posX=0.0000 - and move/peer-followed measures the walk from these
            // two columns, so it was guaranteed to fail with "the walk itself never happened" while
            // the walk was in fact happening.
            if (_player != null)
            {
                Vector3 localPosition = _player.transform.position;
                _posX[_frame] = localPosition.x;
                _posY[_frame] = localPosition.y;
            }
            // The three numbers that decide whether a walk was even possible, per frame:
            //   inputX  the RAW move action, before either gate - "did the key reach the action"
            //   control the control lock - "was the player allowed to move"
            //   paused  the interface pause gate - "was the world allowed to step"
            // A netcheck run never executes Tick(), which is where these were filled before, so
            // every netcheck row of every run carried inputX=0.000 and the only available conclusion
            // was the wrong one: the walk was being measured against a column nobody wrote.
            if (_input != null)
            {
                Vector2 live = _input.CurrentMoveInput;
                _inputX[_frame] = live.x;
                _inputY[_frame] = live.y;
            }
            if (_player != null)
            {
                _netControl[_frame] = _player.ControlActive ? 1 : 0;
                _netPaused[_frame] = _player.WorldPaused ? 1 : 0;
            }
            _playerFirstFrame = _player != null && _playerFirstFrame < 0 ? _frame : _playerFirstFrame;
            _unityFrame[_frame] = UnityEngine.Time.frameCount;

            _frame++;

            if (_netPhase == PhaseNetDone || _netPhase == PhaseNetFailed)
            {
                // The verdict row is now on disk; close the file.
                Finish();
            }
        }

        void AdvanceNetCheck(NetReadbacks rb)
        {
            // Seconds, never frames. See _netStartTime for why: the frame rate of a Development
            // player is unbounded, so a frame count is not a duration.
            float waited = UnityEngine.Time.unscaledTime - _netPhaseStartTime;

            switch (_netPhase)
            {
                case PhaseNetWait:
                    if (rb.Ticks >= 0 && rb.Ticks > 0)
                    {
                        if (_netConnectFrame < 0) _netConnectFrame = _frame;
                        Enter(PhaseNetBaseline);
                    }
                    else if (waited > _netConnectSeconds)
                    {
                        Fail("connect", $"no session tick after {waited:0.0}s " +
                                        "(ticks=" + Fmt(rb.Ticks) + " panel=" + Fmt(rb.PanelLines) + ")");
                    }
                    break;

                case PhaseNetBaseline:
                    // The precondition differs by ROLE, and running one gate on both sides is why the
                    // host could never leave this phase: `SnapshotsThisRoom` counts snapshots RECEIVED,
                    // and a host receives none by construction - it originates them. A host's baseline
                    // is "my own player is projected and a peer is bound"; a client's is "a snapshot
                    // arrived and my player carries an identity". Either gate alone is unsatisfiable on
                    // one of the two sides.
                    bool baselineMet = rb.IsHost
                        ? rb.LocalProjected > 0 && rb.Peers > 0
                        : rb.SnapshotsThisRoom > 0 && rb.LocalProjected > 0;

                    if (baselineMet)
                    {
                        if (_netBaselineFrame < 0) _netBaselineFrame = _frame;
                        Enter(PhaseNetRoom);
                    }
                    else if (waited > _netBaselineSeconds)
                    {
                        Fail("baseline", $"role={(rb.IsHost ? "host" : "client")} snapshots=" +
                                         $"{Fmt(rb.SnapshotsThisRoom)} localProj={Fmt(rb.LocalProjected)} " +
                                         $"peers={Fmt(rb.Peers)} after {waited:0.0}s");
                    }
                    break;

                case PhaseNetRoom:
                    if (_netRoomX == int.MinValue || _netRoomY == int.MinValue)
                    {
                        // No room configured: the run is the client's own boot room, and there is no
                        // transition to wait for. Recorded as such rather than silently reusing the
                        // room phase, because "the room step did nothing" is otherwise indistinguishable
                        // from "the room step was never asked to".
                        Enter(PhaseNetEnemies);
                        break;
                    }

                    if (!_roomRequested)
                    {
                        // The baseline has to be sampled AFTER the boot declaration, or the request's
                        // own transition is indistinguishable from the one every client sends the
                        // moment it joins: PublishLocalRoomTransition is id-change based, so it fires
                        // once when the local room first resolves - possibly several seconds into this
                        // phase, and on a host possibly after `applied` was already read as 0. Sampling
                        // first would let the boot declaration satisfy the gate and report a room
                        // change that never happened.
                        bool bootSeen = rb.IsHost ? rb.RoomApplied >= 1 : rb.RoomSent >= 1;
                        if (!bootSeen)
                        {
                            if (waited > _netEnemySeconds)
                            {
                                Fail("room", $"role={(rb.IsHost ? "host" : "client")} the peer's boot " +
                                             $"declaration was never observed: applied={Fmt(rb.RoomApplied)} " +
                                             $"sent={Fmt(rb.RoomSent)} refused={Fmt(rb.RoomRefused)} " +
                                             $"after {waited:0.0}s");
                            }
                            break;
                        }

                        // Both counters are sampled BEFORE the request, and each side then waits on the
                        // counter its own role can observe. `applied` counts transitions the HOST has
                        // admitted for a peer, and Apply() returns immediately on a client - so a gate
                        // on `applied` is permanently unsatisfiable on the client and every
                        // -RoomX/-RoomY run failed there. `sent` is the client's own account of the same
                        // event: it increments when the local room id actually changed and the wire
                        // accepted the declaration.
                        _netRoomBefore = rb.RoomApplied;
                        _netRoomSentBefore = rb.RoomSent;
                        string reply = ExecuteConsole($"room {_netRoomX} {_netRoomY}");
                        _roomRequested = true;
                        Debug.Log("[Scenario] netcheck room request: " + reply);

                        // The command's own verdict, not an inference from the counters. Every failure
                        // path in TeleportToRoom returns "[player] ..." ("LandMap not available",
                        // "No room at (x, y)") and only success says "Teleported to room". Waiting for
                        // a transition that cannot happen converts that one line into a 30-second
                        // timeout on both sides, and the refusal is the only thing that says why.
                        if (reply == null ||
                            reply.IndexOf("Teleported to room", System.StringComparison.Ordinal) < 0)
                        {
                            Fail("room", $"the room command did not teleport: {reply}");
                            break;
                        }
                    }

                    // The transition is applied when the readback MOVES from where it was when the
                    // request went out. Comparing to > 0 would pass on a machine that had already
                    // sent a transition of its own before this script ran.
                    bool roomMet = rb.IsHost
                        ? rb.RoomApplied > _netRoomBefore
                        : rb.RoomSent > _netRoomSentBefore;

                    if (_roomRequested && roomMet)
                    {
                        if (_netRoomFrame < 0) _netRoomFrame = _frame;
                        Enter(PhaseNetEnemies);
                    }
                    else if (waited > _netEnemySeconds)
                    {
                        Fail("room", $"role={(rb.IsHost ? "host" : "client")} " +
                                     $"applied={Fmt(rb.RoomApplied)} (before {_netRoomBefore}) " +
                                     $"sent={Fmt(rb.RoomSent)} (before {_netRoomSentBefore}) " +
                                     $"after {waited:0.0}s; refused=" + Fmt(rb.RoomRefused));
                    }
                    break;

                case PhaseNetEnemies:
                    // Same asymmetry, opposite evidence. The client proves replication by MIRRORING
                    // host units: `sync` counts stamped units on this machine (its own player
                    // included), and `HostUnitsSeen` proves at least one host record resolved to an id.
                    // The host proves it by PROJECTING the peer's unit, because it never receives a
                    // unit record at all - the client's test is unsatisfiable there, and the host's is
                    // unsatisfiable on the client.
                    bool enemiesMet = rb.IsHost
                        ? rb.ProjectedUnits >= 1
                        : rb.SyncedUnits > 1 && rb.HostUnitsSeen > 0;

                    if (enemiesMet)
                    {
                        if (_netEnemiesFrame < 0) _netEnemiesFrame = _frame;
                        // The suite, not a direct jump to Hold. The steps run here because this is
                        // the first moment the peer's body exists to move and shoot at.
                        NextStep();
                    }
                    else if (waited > _netEnemySeconds)
                    {
                        Fail("enemies", $"role={(rb.IsHost ? "host" : "client")} sync={Fmt(rb.SyncedUnits)} " +
                                        $"live={Fmt(rb.LiveUnits)} hostUnits={Fmt(rb.HostUnitsSeen)} " +
                                        $"projUnits={Fmt(rb.ProjectedUnits)} after {waited:0.0}s");
                    }
                    break;

                case PhaseNetMove:
                {
                    // The baselines are sampled on this phase's FIRST tick, never inherited from the
                    // phase before it: the peer's body may still be interpolating toward wherever it
                    // stood when the enemy phase ended, and charging that settle to the walk would
                    // credit the walk with movement it did not cause.
                    if (!_netStepSampled)
                    {
                        if (_player == null)
                        {
                            Fail("move", "no local player to walk, so the peer's copy proves nothing");
                            break;
                        }
                        // ── The body must exist before the walk is timed ────────────────────────
                        //
                        // `map.spawnPlayer` runs ~11 s after boot: until then the player has no
                        // simulation attached, no motor store and no drive, and cannot walk whatever
                        // input it is given. The move phase starts ~1 s after boot, so on this build
                        // the first 10 s of its 12 s budget were spent measuring a body that did not
                        // exist yet - and the walk that DID happen in the last 2 s was reported as
                        // "the walk itself never happened" with D held. Measured 2026-12-06: both
                        // sides sat at exactly posX=8.4000 for ~600 frames and then moved the moment
                        // the spawn landed.
                        //
                        // So the phase clock does not start until the body is sim-driven. The wait
                        // itself is bounded, and bounded SEPARATELY from the walk: a player that never
                        // attaches must not be reported as a walk failure, because nothing about the
                        // wire was tested.
                        if (!_netStepArmed)
                        {
                            if (!_player.SimulationAttached)
                            {
                                if (waited > _netEnemySeconds)
                                {
                                    Fail("move", $"the local player never got a simulation after " +
                                                 $"{waited:0.0}s, so it cannot walk at all " +
                                                 $"(input gate {GateText()})");
                                }
                                break;
                            }
                            _netStepArmed = true;
                            // Re-arm the phase clock: the walk's budget starts now, not at boot.
                            _netPhaseStartTime = UnityEngine.Time.unscaledTime;
                        }
                        // The peer's body may not exist on this phase's very first tick: BodyBuilt
                        // lands within a frame or two of the enemy phase completing, and the panel
                        // rebuilds at 4 Hz, so "no body row yet" is a timing artefact, not a fault.
                        // Waiting lets the phase's own timeout be the failure - and it has to BE the
                        // phase's timeout, not the run's: breaking here forever would burn the whole
                        // 175 s budget and then report the run-level cap, which names neither the
                        // step nor the missing body.
                        if (!rb.HasPeer)
                        {
                            if (waited > _netMoveSeconds + _netEnemySeconds)
                            {
                                Fail("move", "the peer's body never appeared here, so the walk has " +
                                             "nothing to follow");
                            }
                            break;
                        }

                        _netStepSampled = true;
                        _netLocalX0 = _player.transform.position.x;
                        _netLocalY0 = _player.transform.position.y;
                        _netPeerX0 = rb.PeerX;
                        _netPeerY0 = rb.PeerY;
                        _netKeysHeld = true;
                    }

                    // Re-queued EVERY tick, and that is not the same event a thousand times. A
                    // queued state event survives only until the device's own source reports again:
                    // a physical keyboard submits "all keys up" on the next update and the held key
                    // disappears. Measured 2026-12-06 on this build and scene - queued once,
                    // inputX stayed 0.000 for all 2013 move frames; queued per tick, max |x| was
                    // 1.000 for 119/120. The cost is one event per frame, which is what a real
                    // keyboard sends anyway.
                    //
                    // While the player is NOT in control the nudge rides along, and it has to
                    // ALTERNATE: the popup dismisses on a key PRESS, so holding F7 is one edge and
                    // then silence. Toggling it every other frame makes a fresh edge while the
                    // movement keys stay in every state event, so a walk already in progress is not
                    // interrupted. A run where the gate is open never sends F7 at all.
                    bool gateClosed = _player != null && !_player.ControlActive;
                    if (gateClosed && (_frame & 1) == 0) InjectKeys(_holdKeysWithNudge);
                    else InjectKeys(_holdKeys);

                    // Pixels on BOTH sides, because the threshold is a distance a player can see.
                    // The transform and the readback are both world units (100 px to the unit), so
                    // the conversion happens once, here, rather than being folded into the constant
                    // where nobody would find it.
                    float localPx = Vector2.Distance(
                        PFE.Systems.Map.WorldCoordinates.UnityToPixel(_player.transform.position),
                        PFE.Systems.Map.WorldCoordinates.UnityToPixel(
                            new Vector3(_netLocalX0, _netLocalY0, 0f)));
                    float peerPx = Vector2.Distance(
                        PFE.Systems.Map.WorldCoordinates.UnityToPixel(
                            new Vector3(rb.PeerX, rb.PeerY, 0f)),
                        PFE.Systems.Map.WorldCoordinates.UnityToPixel(
                            new Vector3(_netPeerX0, _netPeerY0, 0f)));

                    if (waited >= _netMoveSeconds &&
                        localPx >= NetMoveDistancePixels && peerPx >= NetMoveDistancePixels)
                    {
                        Debug.Log($"[Scenario] netcheck move ok: local={localPx:0.#}px peer={peerPx:0.#}px " +
                                  $"in {waited:0.0}s");
                        NextStep();
                    }
                    else if (waited > _netMoveSeconds + _netEnemySeconds)
                    {
                        // Two different faults, named apart. "Nothing moved" is the input chain;
                        // "I moved and the peer's copy did not" is the replication chain, and a
                        // single "the move step failed" would send the next reader to the wrong one.
                        //
                        // The gate is printed with the first one because "the walk never happened"
                        // has two causes that look identical in the numbers: the input never arrived,
                        // or it arrived and the game refused it. ControlActive/ModalBlocked is the
                        // difference, and without it the reader is left guessing which.
                        Fail("move", localPx < NetMoveDistancePixels
                            ? $"the local player moved {localPx:0.#}px in {waited:0.0}s with " +
                              $"{KeyList(_holdKeys)} held: the walk itself never happened " +
                              $"(input gate {GateText()})"
                            : $"the local player moved {localPx:0.#}px but the peer's body moved only " +
                              $"{peerPx:0.#}px: the movement did not replicate");
                    }
                    break;
                }

                case PhaseNetFire:
                {
                    if (!_netStepSampled)
                    {
                        // The same arming wait the walk step does, and for the same reason: a shot
                        // fired by a body with no simulation attached never leaves this machine, so a
                        // fire step that starts before the spawn is measuring nothing.
                        if (!_netStepArmed)
                        {
                            if (_player != null && !_player.SimulationAttached)
                            {
                                if (waited > _netEnemySeconds)
                                {
                                    Fail("fire", $"the local player never got a simulation after " +
                                                 $"{waited:0.0}s, so it cannot fire at all " +
                                                 $"(input gate {GateText()})");
                                }
                                break;
                            }
                            _netStepArmed = true;
                            _netPhaseStartTime = UnityEngine.Time.unscaledTime;
                        }
                        // Same wait as the move step, for the same reason: the body is built by the
                        // previous phase's last few frames, so its absence here is timing, not fault -
                        // and the phase's own timeout, not the run's, is what should report it.
                        if (!rb.HasPeer)
                        {
                            if (waited > _netFireSeconds + _netEnemySeconds)
                            {
                                Fail("fire", "the peer's body never appeared here, so there is " +
                                             "nothing to read the shot from");
                            }
                            break;
                        }

                        _netStepSampled = true;
                        _netPeerShots0 = rb.PeerShots;
                        _netPeerFire0 = rb.PeerFire;
                        _netPeerProjectiles0 = rb.PeerProjectiles;
                        _netMouseHeld = true;
                    }

                    // Re-queued every tick for the same reason the walk key is: a state event is
                    // overwritten by the device's own source on the next update, so a single press
                    // is a press the game never sees. Holding the button is what this phase means,
                    // and Attack.started fires once whether the state is queued once or sixty times.
                    // Attack's binding is <Mouse>/leftButton - see InjectAttack for why the previous
                    // Key.Enter press could never fire anything.
                    InjectAttack(true);

                    // Role-split evidence, and neither side can produce the other's. The HOST owns the
                    // peer's simulated body, so it can count the rounds that body actually fired. The
                    // CLIENT owns a display body with no simulation behind it, so its evidence is the
                    // fire CLIP being triggered on that body - or, independently, a round arriving and
                    // being DISPLAYED here. Asking the client for `shots` would be unsatisfiable;
                    // asking the host for `fire` would be too.
                    //
                    // Both client signals are required to be possible, and measured 2026-12-06 they
                    // are not equivalent: the client's `peerFire` stayed at 0 for the whole run while
                    // 701 projectile views were spawned from the host's stream and
                    // `counter.ProjectileAccepted` reached 1338. A fire clip is an ANIMATION event on
                    // a display body and the view layer does not deliver it to a client's peer body;
                    // the arriving round is the fact the step is actually about. Gating on the clip
                    // alone made the client's fire step unsatisfiable on a healthy wire.
                    //
                    // `projCaptured` is still deliberately NOT part of this. It is the LOCAL
                    // projector's count, so on the client it counts what this machine projected, not
                    // what arrived from the host - it reads 0 on a client that is receiving rounds
                    // fine. `projView spawned` is the opposite number: views built FOR stream
                    // projectiles, which is exactly "a round arrived here and was drawn".
                    bool sawShot = rb.IsHost
                        ? rb.PeerShots > _netPeerShots0
                        : rb.PeerFire > _netPeerFire0 || rb.PeerProjectiles > _netPeerProjectiles0;

                    if (waited >= _netFireSeconds && sawShot)
                    {
                        Debug.Log($"[Scenario] netcheck fire ok: role={(rb.IsHost ? "host" : "client")} " +
                                  $"shots={rb.PeerShots}(from {_netPeerShots0}) " +
                                  $"fire={rb.PeerFire}(from {_netPeerFire0}) " +
                                  $"projView={rb.PeerProjectiles}(from {_netPeerProjectiles0}) " +
                                  $"in {waited:0.0}s");
                        NextStep();
                    }
                    else if (waited > _netFireSeconds + _netEnemySeconds)
                    {
                        Fail("fire", $"role={(rb.IsHost ? "host" : "client")} the peer never saw the shot: " +
                                     $"shots={Fmt(rb.PeerShots)} (from {_netPeerShots0}) " +
                                     $"fire={Fmt(rb.PeerFire)} (from {_netPeerFire0}) " +
                                     $"projView={Fmt(rb.PeerProjectiles)} (from {_netPeerProjectiles0}) " +
                                     $"after {waited:0.0}s");
                    }
                    break;
                }

                case PhaseNetHold:
                    // A host OWNS the session. Quitting while a peer is still bound tears the server
                    // down under a client that is still running, and that client then fails its own
                    // enemy phase for a reason that has nothing to do with replication. So the host
                    // waits for the peer to leave; the run-level budget is what stops it waiting
                    // forever if the peer never does.
                    bool peerGone = !rb.IsHost || rb.Peers <= 0;
                    if (waited >= _netHoldSeconds && peerGone) Enter(PhaseNetDone);
                    break;
            }
        }

        void Enter(int phase)
        {
            Debug.Log($"[Scenario] netcheck phase {_netPhase} -> {phase} at frame {_frame}");
            _netPhase = phase;
            _netPhaseStartTime = UnityEngine.Time.unscaledTime;
            // Every phase clears it, so a step phase samples its baselines on its own first tick. If
            // it did not, a second step would inherit the first step's baselines and "the peer moved"
            // would be measured from before the previous step had finished moving it.
            _netStepSampled = false;
            // And the precondition latch with it: each step waits for its own preconditions on its own
            // clock. A latch that survived the phase would let a later step start walking before the
            // body exists again after a room change.
            _netStepArmed = false;

            // Release the keys on the way OUT of the steps, not when the next step starts: the device
            // holds its state until it is changed, so a walk that was never released keeps walking
            // through the hold phase - and the positions the next phase samples would already be
            // stale by the time it looked. Entering another step immediately re-presses its own keys.
            //
            // Guarded on _netKeysHeld so a base run never creates a keyboard it will not use.
            //
            // Released on leaving MOVE, and only move: the fire step presses a MOUSE button now, so
            // holding D through it is not "the fire step's input", it is the walk continuing into the
            // fire step - the player would keep walking while firing, and the fire phase's evidence
            // would be measured against a body that is still moving.
            if (_netKeysHeld && phase != PhaseNetMove)
            {
                InjectKeys(NoKeys);
                _netKeysHeld = false;
            }
            // The mouse button is a separate device and a separate release. Left held, it keeps
            // Attack down through the hold phase, so the local player keeps firing rounds that no
            // later assertion accounts for - and the client's fire count would be attributed to a
            // step that had already finished.
            if (_netMouseHeld && phase != PhaseNetFire)
            {
                InjectAttack(false);
                _netMouseHeld = false;
            }
        }

        /// <summary>
        /// The requested suite, in order. Unknown tokens are NOT ignored: a typo in a suite string
        /// would otherwise produce a run that quietly tested less than it was asked to, which is
        /// exactly the failure mode this harness exists to remove. The error is deferred to the first
        /// tick because <see cref="Fail"/> writes a phase and this runs during Configure.
        /// </summary>
        void ParseNetSuite(string suite)
        {
            _netSteps.Clear();
            if (string.IsNullOrEmpty(suite)) return;

            string[] tokens = suite.Split(',');
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i].Trim().ToLowerInvariant();
                if (token.Length == 0) continue;

                // `all` LOOPS the table. Written as two literal AddStep calls it would silently stop
                // covering a step added later, and `-Suite all` would then test less than all while
                // still reporting a verdict - a green that cannot fail.
                if (token == "all")
                {
                    for (int s = 0; s < NetStepTable.Length; s++) AddStep(NetStepTable[s].Id);
                }
                else if (TryStepId(token, out int id)) AddStep(id);
                else if (_netSuiteError == null)
                {
                    _netSuiteError = "unknown suite step '" + token + "' (known: " +
                                     StepVocabulary() + ", all)";
                }
            }
        }

        /// <summary>Name to id, over the table. False means the name is not a step.</summary>
        static bool TryStepId(string name, out int id)
        {
            for (int i = 0; i < NetStepTable.Length; i++)
            {
                if (NetStepTable[i].Name == name) { id = NetStepTable[i].Id; return true; }
            }
            id = 0;
            return false;
        }

        /// <summary>Id to phase, over the table. -1 means the id is not in the table, which is a
        /// programming error rather than a runtime condition: every id comes from the table.</summary>
        static int StepPhase(int id)
        {
            for (int i = 0; i < NetStepTable.Length; i++)
            {
                if (NetStepTable[i].Id == id) return NetStepTable[i].Phase;
            }
            return -1;
        }

        /// <summary>Id to name, over the table. Never a ternary on one id: that reports every other
        /// step under the wrong name, which is how a summary ends up naming a step nobody ran.</summary>
        static string StepName(int id)
        {
            for (int i = 0; i < NetStepTable.Length; i++)
            {
                if (NetStepTable[i].Id == id) return NetStepTable[i].Name;
            }
            return "step" + id.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The vocabulary, in table order, for the unknown-step message. Derived, so a new
        /// step is named in the message without a second edit.</summary>
        static string StepVocabulary()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < NetStepTable.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(NetStepTable[i].Name);
            }
            return sb.ToString();
        }

        void AddStep(int step)
        {
            // Idempotent: "move,all" means "move", not "move twice". Running a step twice would
            // double its budget and make the second run's baselines already satisfied, so it would
            // pass without proving anything.
            if (!_netSteps.Contains(step)) _netSteps.Add(step);
        }

        /// <summary>
        /// Leave the current step and start the next one, or finish the chain. Called from every step
        /// phase's success path and from the enemy phase, so the chain's order lives in exactly one
        /// place: the list.
        /// </summary>
        void NextStep()
        {
            _netStepIndex++;
            if (_netStepIndex >= _netSteps.Count)
            {
                Enter(_netHoldSeconds > 0f ? PhaseNetHold : PhaseNetDone);
                return;
            }

            int phase = StepPhase(_netSteps[_netStepIndex]);
            if (phase < 0)
            {
                // Unreachable while every id comes from the table, which is the point: if it is ever
                // reached, a step was added to the id list without a row here, and the run says so
                // instead of quietly running the wrong phase.
                Fail("suite", "step " + _netSteps[_netStepIndex].ToString(CultureInfo.InvariantCulture) +
                              " has no row in NetStepTable");
                return;
            }
            Enter(phase);
        }

        void Fail(string step, string detail)
        {
            _netFailReason = step + ": " + detail;
            Debug.LogError("[Scenario] netcheck FAILED at " + _netFailReason);
            _netPhase = PhaseNetFailed;
            _netPhaseStartTime = UnityEngine.Time.unscaledTime;
        }

        static string Fmt(int value) => value < 0 ? "(absent)" : value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// The session's own readbacks, read out of the published panel rows.
        ///
        /// <para><b>Why the rows and not the session object.</b> The rows are the session's public
        /// account of itself, rebuilt once per quarter second from live state, and they are exactly
        /// what a human reads in the F2 tab. Reading them means this harness cannot see a healthier
        /// number than the tab shows — a counter the session stops publishing is absent here too, and
        /// <c>-1</c> says so instead of defaulting to zero.</para>
        /// </summary>
        NetReadbacks ReadNetReadbacks()
        {
            var rb = new NetReadbacks
            {
                Ticks = -1, LocalProjected = -1, ProjectedUnits = -1, ProjectedPlayers = -1,
                SyncedUnits = -1, LiveUnits = -1, RoomApplied = -1, RoomSent = -1, RoomRefused = -1,
                SnapshotsThisRoom = -1, SnapshotsOtherRoom = -1, HostUnitsSeen = -1, Peers = -1,
                PanelLines = PFE.Core.Scripting.NetReplicationDebugPanel.LineCount,
                IsHost = NetForensics.Role == NetForensicsRole.Host
            };

            IReadOnlyList<string> rows = PFE.Core.Scripting.NetReplicationDebugPanel.Lines;
            for (int i = 0; i < rows.Count; i++)
            {
                string row = rows[i];
                if (row.IndexOf('=') < 0) continue;

                // Keys that appear on exactly one row: safe to take from whichever row carries them.
                rb.Ticks = Pick(row, "ticks", rb.Ticks);
                rb.LocalProjected = Pick(row, "localProj", rb.LocalProjected);
                rb.ProjectedUnits = Pick(row, "projUnits", rb.ProjectedUnits);
                rb.ProjectedPlayers = Pick(row, "projPlayers", rb.ProjectedPlayers);
                rb.SyncedUnits = Pick(row, "sync", rb.SyncedUnits);
                rb.Peers = Pick(row, "peers", rb.Peers);

                // Keys that COLLIDE across rows, and therefore have to be scoped to the row that owns
                // them. `live=` is published three times - the projector's live view count, the body
                // list, and the projectile list - and a last-wins scan recorded the projectile count,
                // which is 0 in a run with no projectiles. `applied=` and `refused=` are published by
                // interacts, doors, doorStates, units and roomTx; a last-wins scan happened to land on
                // roomTx only because of row ordering, which is not a property anyone agreed to keep.
                if (row.StartsWith("projTick=", System.StringComparison.Ordinal))
                {
                    rb.LiveUnits = Pick(row, "live", rb.LiveUnits);
                }
                else if (row.StartsWith("roomTx ", System.StringComparison.Ordinal))
                {
                    rb.RoomSent = Pick(row, "sent", rb.RoomSent);
                    rb.RoomApplied = Pick(row, "applied", rb.RoomApplied);
                    rb.RoomRefused = Pick(row, "refused", rb.RoomRefused);
                }
                else if (row.StartsWith("projView ", System.StringComparison.Ordinal))
                {
                    // Rounds from the STREAM that this machine built a view for - the client's answer
                    // to "did the peer's shot arrive here". Scoped by the row's own prefix because
                    // `spawned=` is published twice: once by the projectile views and once by the
                    // door-drop list, which is 0 in every run with no doors and would have won a
                    // last-wins scan. `projCaptured` was the previous source and is the opposite
                    // number - the LOCAL projector's count - so on a client it read 0 while 701
                    // remote rounds were being displayed.
                    rb.PeerProjectiles = Pick(row, "spawned", rb.PeerProjectiles);
                }
                else if (row.StartsWith("  slot ", System.StringComparison.Ordinal))
                {
                    // The per-body rows, which are the only rows carrying a POSITION. Scoped by
                    // shape ("two spaces then slot ") rather than by index, because the body list is
                    // appended after every other row and its length varies with the peer count.
                    //
                    // First body wins, and with one peer that is the peer. With several it is
                    // whichever body the session listed first, which is why the suite is documented
                    // for a two-process run: a "the peer moved" assertion over an arbitrary one of
                    // three bodies would be a coin toss dressed as a test.
                    if (!rb.HasPeer)
                    {
                        rb.HasPeer = true;
                        rb.PeerX = PickFloat(row, "peerX", 0f);
                        rb.PeerY = PickFloat(row, "peerY", 0f);
                        rb.PeerShots = Pick(row, "shots", 0);
                        rb.PeerFire = Pick(row, "fire", 0);
                    }
                }
            }

            // Snapshot counts and the host-unit count come from the recorder, not the panel.
            // "Did a snapshot land" and "did a host unit record arrive" are the recorder's questions,
            // and the panel has never published a `host=` token at all - so scraping one left this
            // readback permanently at its -1 sentinel and made the enemy phase unsatisfiable.
            rb.SnapshotsThisRoom = NetForensics.CountOf(NetForensicsLink.SnapshotReceived);
            rb.SnapshotsOtherRoom = NetForensics.CountOf(NetForensicsLink.SnapshotRefused);
            rb.HostUnitsSeen = NetForensics.HostUnitCount;

            return rb;
        }

        /// <summary>
        /// The integer after <paramref name="key"/>= in a published row, or the current value when the
        /// row does not carry it. Matched on the token boundary, because <c>projUnits=</c> and
        /// <c>units=</c> and <c>localProj=</c> all coexist in these rows and a bare substring search
        /// would read the wrong one.
        /// </summary>
        static int Pick(string row, string key, int current)
        {
            int at = 0;
            while ((at = row.IndexOf(key, at, System.StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = at == 0 || !char.IsLetterOrDigit(row[at - 1]) && row[at - 1] != '_';
                int eq = at + key.Length;
                if (leftOk && eq < row.Length && row[eq] == '=')
                {
                    int start = eq + 1;
                    int end = start;
                    while (end < row.Length && (char.IsDigit(row[end]) || row[end] == '-')) end++;
                    if (end > start &&
                        int.TryParse(row.Substring(start, end - start), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int value))
                    {
                        return value;
                    }
                }
                at += key.Length;
            }
            return current;
        }

        /// <summary>
        /// Run one developer-console command. Batched runs have no keyboard, so this is the only way
        /// an automated scenario can ask the game to do something — and it goes through the same
        /// public entry a typed command uses, so a command that is broken in the console is broken
        /// here too rather than being bypassed.
        /// </summary>
        string ExecuteConsole(string command)
        {
            var console = DeveloperConsoleController.Instance;
            if (console == null) console = Object.FindFirstObjectByType<DeveloperConsoleController>();
            if (console == null) return "(no console in this process)";

            try
            {
                return console.ExecuteInput(command) ?? string.Empty;
            }
            catch (System.Exception e)
            {
                return "(command threw: " + e.GetType().Name + ": " + e.Message + ")";
            }
        }

        struct NetReadbacks
        {
            public int Ticks;
            public int LocalProjected;
            public int ProjectedUnits;
            public int ProjectedPlayers;
            public int SyncedUnits;
            public int LiveUnits;
            public int RoomApplied;
            public int RoomSent;
            public int RoomRefused;
            public int SnapshotsThisRoom;
            public int SnapshotsOtherRoom;
            public int HostUnitsSeen;
            public int Peers;
            public int PanelLines;
            public bool IsHost;

            // The peer's body as THIS machine draws it. `HasPeer` is separate from the numbers on
            // purpose: (0,0) is a real position, so a body that was never built must not be readable
            // as "the peer is standing at the origin" - that is a 400-pixel "movement" on the first
            // snapshot, which would make every move assertion pass for the wrong reason.
            public bool HasPeer;
            public float PeerX;
            public float PeerY;
            public int PeerShots;        // host: rounds the peer's simulated body fired
            public int PeerFire;         // client: fire clips the peer's display body was given
            public int PeerProjectiles;  // client: projectile views built from the stream
        }
        /// <summary>
        /// The float after <paramref name="key"/>= in a published row, or <paramref name="fallback"/>
        /// when the row does not carry it. A separate helper from <see cref="Pick"/> because that one
        /// stops at the decimal point: <c>peerX=1234.5</c> would have been read as 1234 and a slow
        /// walk would have looked like no walk at all.
        /// </summary>
        static float PickFloat(string row, string key, float fallback)
        {
            int at = 0;
            while ((at = row.IndexOf(key, at, System.StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = at == 0 || !char.IsLetterOrDigit(row[at - 1]) && row[at - 1] != '_';
                int eq = at + key.Length;
                if (leftOk && eq < row.Length && row[eq] == '=')
                {
                    int start = eq + 1;
                    int end = start;
                    while (end < row.Length &&
                           (char.IsDigit(row[end]) || row[end] == '-' || row[end] == '.')) end++;
                    if (end > start &&
                        float.TryParse(row.Substring(start, end - start), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out float value))
                    {
                        return value;
                    }
                }
                at += key.Length;
            }
            return fallback;
        }

        /// <summary>
        /// Queue a keyboard state at the DEVICE, which is the only injection point that reaches the
        /// action callbacks (see the header). Split out of <see cref="InjectFor"/> so the netcheck
        /// steps can drive the same device without pretending to be one of the move phases.
        /// </summary>
        void InjectKeys(Key[] keys)
        {
            var keyboard = Keyboard.current;
            if (keyboard == null) keyboard = InputSystem.AddDevice<Keyboard>();
            if (keyboard == null)
            {
                Debug.LogWarning("[Scenario] Keyboard.current is null and AddDevice failed - cannot inject input.");
                return;
            }
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(keys));
        }

        /// <summary>
        /// Press or release Attack at the DEVICE.
        ///
        /// <para><b>Attack is a mouse button, not a key.</b> <c>InputReader</c> builds the action from
        /// <c>&lt;Mouse&gt;/leftButton</c>; <c>Key.Enter</c> is what Unity's unused default
        /// <c>.inputactions</c> template maps to Attack, and this game never reads that asset. The
        /// previous version pressed Enter, so the step pressed a key nobody was listening for and then
        /// reported "the peer never saw the shot" on every run - a verdict about the harness, not
        /// about replication.</para>
        ///
        /// <para>A virtual Mouse is created when there is none, for the same reason the keyboard is:
        /// a headless player has no pointing device, and <c>QueueStateEvent</c> with no device has
        /// nothing to deliver to.</para>
        /// </summary>
        void InjectAttack(bool pressed)
        {
            var mouse = Mouse.current;
            if (mouse == null) mouse = InputSystem.AddDevice<Mouse>();
            if (mouse == null)
            {
                Debug.LogWarning("[Scenario] Mouse.current is null and AddDevice failed - cannot inject Attack.");
                return;
            }
            var state = new MouseState();
            state.WithButton(MouseButton.Left, pressed);
            InputSystem.QueueStateEvent(mouse, state);
        }

        static readonly Key[] NoKeys = new Key[0];

        void InjectFor(int phase)
        {
            var keyboard = Keyboard.current;
            if (keyboard == null)
            {
                // Batchmode players have no keyboard device — QueueStateEvent has nothing to
                // deliver to and every hold phase silently records zero movement (seen in the
                // netrepro and baseline runs: "Keyboard.current is null"). A virtual keyboard is
                // exactly what the Input System docs recommend for headless input, and it exists
                // only inside this scenario-driven process.
                keyboard = InputSystem.AddDevice<Keyboard>();
            }
            if (keyboard == null)
            {
                Debug.LogWarning("[Scenario] Keyboard.current is null and AddDevice failed - cannot inject input.");
                return;
            }

            // PhaseSettle and PhaseRelease both inject an EMPTY state, which is exactly the release
            // path under test. PhaseHold presses the direction keys.
            Key[] keys = phase == PhaseHold ? _holdKeys : new Key[0];
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(keys));
        }

        // ── Screenshots ──────────────────────────────────────────────────────────────

        void BeginShot(int index)
        {
            if (_shotDir == null)
            {
                _shotDir = DumpDirectory();
                try
                {
                    // Both variants write into this directory, so it must exist before the FIRST
                    // shot - CaptureScreenshot into a missing directory fails silently.
                    Directory.CreateDirectory(_shotDir);
                }
                catch (System.Exception e)
                {
                    Debug.LogError($"[Scenario] cannot create shot dir {_shotDir}: {e.Message}");
                }
            }

            if (_wantsRt)
            {
                EnsureRenderTarget();
                if (_rt != null) StartCoroutine(CaptureRt(index));
            }

            if (_wantsFile)
            {
                string path = Path.Combine(_shotDir, $"shot_{index:D4}_file.png");
                try
                {
                    ScreenCapture.CaptureScreenshot(path);
                    _pendingFileShots.Add(new PendingFileShot
                    {
                        Index = index,
                        RequestedFrame = _frame,
                        Path = path
                    });
                }
                catch (System.Exception e)
                {
                    _shots.Add(new ShotResult
                    {
                        Index = index,
                        Mode = "file",
                        Written = false,
                        Path = path,
                        Note = "CaptureScreenshot threw: " + e.Message
                    });
                }
            }
        }

        void EnsureRenderTarget()
        {
            if (_rt != null) return;

            // Prefer the real back-buffer size so the capture is 1:1. In batchmode Screen.width can
            // legitimately be 0, hence the floor - a 0-sized RenderTexture would throw.
            _shotW = Screen.width > 0 ? Screen.width : 640;
            _shotH = Screen.height > 0 ? Screen.height : 360;
            _rt = new RenderTexture(_shotW, _shotH, 24, RenderTextureFormat.ARGB32);
            _rt.name = "PfeScenarioShot";
            _rtReadback = new Texture2D(_shotW, _shotH, TextureFormat.RGBA32, false);
            _rtReadback.name = "PfeScenarioShotReadback";
            Debug.Log($"[Scenario] render target {_shotW}x{_shotH} (Screen {Screen.width}x{Screen.height})");
        }

        /// <summary>
        /// The docs for CaptureScreenshotIntoRenderTexture are explicit: "always wait until the frame
        /// rendering process is complete before calling this method... call it from a coroutine that
        /// yields on WaitForEndOfFrame". So this is a coroutine, not an Update call. The watchdog
        /// still guarantees the run ends even if this never resumes.
        /// </summary>
        IEnumerator CaptureRt(int index)
        {
            yield return new WaitForEndOfFrame();

            try
            {
                ScreenCapture.CaptureScreenshotIntoRenderTexture(_rt);
            }
            catch (System.Exception e)
            {
                _shots.Add(new ShotResult
                {
                    Index = index,
                    Mode = "rt",
                    Written = false,
                    Note = "CaptureScreenshotIntoRenderTexture threw: " + e.Message
                });
                yield break;
            }

            // One more frame so the GPU has finished filling the target before a synchronous read.
            yield return null;

            var result = new ShotResult { Index = index, Mode = "rt" };
            try
            {
                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = _rt;
                _rtReadback.ReadPixels(new Rect(0, 0, _shotW, _shotH), 0, 0);
                _rtReadback.Apply();
                RenderTexture.active = previous;

                result.Width = _rtReadback.width;
                result.Height = _rtReadback.height;
                result.Path = Path.Combine(_shotDir, $"shot_{index:D4}_rt.png");
                WriteAndMeasure(_rtReadback, result, writePng: true);
            }
            catch (System.Exception e)
            {
                result.Note = "readback failed: " + e.Message;
            }

            _shots.Add(result);
        }

        /// <summary>
        /// One capture per stride across the netcheck window, into
        /// <c>&lt;DumpDirectory()&gt;/frames/frame_NNNNNN.png</c>.
        ///
        /// <para><b>Why a coroutine and not an Update pump.</b> The API's own documentation requires
        /// the call to happen after the frame has finished rendering, which is what
        /// <c>WaitForEndOfFrame</c> is for; the existing shot path learned this first and this
        /// follows it. The loop lives for the whole run rather than one coroutine per frame, because
        /// a <c>StartCoroutine</c> per captured frame resumes a state machine per frame — at 10 fps
        /// over a minute that is 600 of them, and the recording would become a measurement of its
        /// own overhead.</para>
        /// </summary>
        IEnumerator RecordLoop()
        {
            while (!_finished)
            {
                yield return new WaitForEndOfFrame();
                if (_finished) yield break;

                // The read happens one frame AFTER the capture. CaptureScreenshotIntoRenderTexture
                // fills the target at the end of the frame it was called in, so a synchronous
                // ReadPixels in the same frame can read a target the GPU is still writing - a
                // half-drawn image, which looks like a corrupted frame rather than a late one.
                if (_recordPending) WriteRecordFrame();

                // The window: from the first replicated snapshot to the run's own verdict. The
                // connect phase would spend the whole frame budget on a loading screen, and the
                // teardown would end the clip on a black window.
                if (!_netCheck || _netPhase < PhaseNetBaseline || _netPhase >= PhaseNetDone) continue;
                if (_frame % _recordStride != 0) continue;
                if (_recordCount >= MaxRecordFrames) yield break;

                CaptureRecordFrame();
            }
        }

        /// <summary>Issues the capture. The image is written by the NEXT loop iteration.</summary>
        void CaptureRecordFrame()
        {
            try
            {
                if (_recordRt == null)
                {
                    _recordRt = new RenderTexture(_recordW, _recordH, 24, RenderTextureFormat.ARGB32);
                    _recordRt.name = "PfeScenarioRecord";
                    // The flip target: no depth buffer, because nothing renders into it - it only
                    // receives the captured frame turned the right way up (see WriteRecordFrame).
                    _recordFlipRt = new RenderTexture(_recordW, _recordH, 0, RenderTextureFormat.ARGB32);
                    _recordFlipRt.name = "PfeScenarioRecordFlip";
                    _recordTex = new Texture2D(_recordW, _recordH, TextureFormat.RGBA32, false);
                    _recordDir = Path.Combine(DumpDirectory(), "frames");
                    Directory.CreateDirectory(_recordDir);
                    Debug.Log($"[Scenario] recording {_recordW}x{_recordH} at {_recordFps} fps " +
                              $"(every {_recordStride} frame(s)) into {_recordDir}");
                }

                ScreenCapture.CaptureScreenshotIntoRenderTexture(_recordRt);
                _recordPending = true;
                _recordPendingFrame = _frame;
                _recordPendingPhase = _netPhase;
            }
            catch (System.Exception e)
            {
                // Logged, never thrown: a recording failure must not take the run down. The summary's
                // record_frames then says how far it got, which is the honest report - and the cap on
                // the number of messages keeps a per-frame failure from burying the verdict.
                if (_recordErrors++ < 3)
                {
                    Debug.LogError($"[Scenario] record capture failed ({_recordErrors}): {e.Message}");
                }
            }
        }

        void WriteRecordFrame()
        {
            _recordPending = false;
            try
            {
                // VERTICAL FLIP, and it is not optional. CaptureScreenshotIntoRenderTexture stores
                // the frame the way the GPU does - bottom row first - and ReadPixels copies it out
                // without turning it over, so every recorded frame came out upside down. Measured
                // 2026-12-06 against the same build's file path: the RT frame had the HUD at the top
                // and the dialogue bar along the bottom, and a FLIP_TOP_BOTTOM of it matched the
                // file capture exactly. One blit with a negative Y scale fixes it on the GPU; the
                // alternative, reversing rows on the CPU, pushes ~900 KB per frame through managed
                // memory at 10 fps for no benefit.
                Graphics.Blit(_recordRt, _recordFlipRt, new Vector2(1f, -1f), new Vector2(0f, 1f));

                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = _recordFlipRt;
                _recordTex.ReadPixels(new Rect(0, 0, _recordW, _recordH), 0, 0);
                _recordTex.Apply();
                RenderTexture.active = previous;

                string name = $"frame_{_recordCount:D6}.png";
                File.WriteAllBytes(Path.Combine(_recordDir, name), _recordTex.EncodeToPNG());
                // The manifest carries what a file name cannot: which phase and which scenario frame
                // this image came from. Without it the stitched video cannot be aligned with the CSV
                // row that explains what is on screen.
                _recordManifest.Add($"{name},{_recordPendingFrame},{_recordPendingPhase}");
                _recordCount++;
            }
            catch (System.Exception e)
            {
                if (_recordErrors++ < 3)
                {
                    Debug.LogError($"[Scenario] record write failed ({_recordErrors}): {e.Message}");
                }
            }
        }

        /// <summary>The manifest, so the stitcher can tell which side is which and when each frame was.</summary>
        void WriteRecordManifest()
        {
            if (_recordDir == null) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("file,scenarioFrame,phase");
                foreach (string line in _recordManifest) sb.AppendLine(line);
                File.WriteAllText(Path.Combine(_recordDir, "frames.txt"), sb.ToString());
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[Scenario] record manifest failed: {e.Message}");
            }
        }

        void PumpFileShotReadbacks()
        {
            for (int i = _pendingFileShots.Count - 1; i >= 0; i--)
            {
                PendingFileShot pending = _pendingFileShots[i];
                // CaptureScreenshot writes at the END of the requested frame, so give it two frames
                // before reading; a shorter wait reads a file that does not exist yet and would be
                // misreported as "blank".
                if (_frame < pending.RequestedFrame + 2) continue;
                _pendingFileShots.RemoveAt(i);

                var result = new ShotResult { Index = pending.Index, Mode = "file", Path = pending.Path };
                try
                {
                    if (!File.Exists(pending.Path))
                    {
                        result.Note = "no file written";
                    }
                    else
                    {
                        byte[] bytes = File.ReadAllBytes(pending.Path);
                        if (bytes.Length == 0)
                        {
                            result.Note = "file is empty";
                        }
                        else
                        {
                            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                            bool decoded = ImageConversion.LoadImage(tex, bytes);
                            if (!decoded)
                            {
                                result.Note = "LoadImage returned false";
                            }
                            else
                            {
                                result.Width = tex.width;
                                result.Height = tex.height;
                                result.Path = pending.Path;
                                result.Note = bytes.Length + " bytes";
                                WriteAndMeasure(tex, result, writePng: false);
                            }
                            Object.Destroy(tex);
                        }
                    }
                }
                catch (System.Exception e)
                {
                    result.Note = "readback failed: " + e.Message;
                }

                _shots.Add(result);
            }
        }

        /// <summary>
        /// Encodes the texture to PNG and computes the statistics that make the screenshot a TEST
        /// rather than a file: a blank frame and a correct frame both produce a valid PNG, so the
        /// only thing that distinguishes them is the pixel content.
        ///
        ///   Mean  - average luminance; 0 means black.
        ///   Std   - spread; near 0 means a uniform fill (blank), regardless of its brightness.
        ///   Fingerprint - an 8x8 grid of cell luminance as hex. Comparing two fingerprints detects
        ///                 "the frame never changes", which a per-shot mean cannot.
        /// </summary>
        static void WriteAndMeasure(Texture2D tex, ShotResult result, bool writePng)
        {
            // The file variant was already encoded and written by Unity itself, so it only needs
            // measuring - re-encoding it here would rewrite the same bytes for no reason.
            if (writePng)
            {
                try
                {
                    File.WriteAllBytes(result.Path, tex.EncodeToPNG());
                }
                catch (System.Exception e)
                {
                    result.Note = "encode/write failed: " + e.Message;
                    return;
                }
            }

            result.Written = true;

            Color32[] px = tex.GetPixels32();
            double sum = 0;
            double sumSq = 0;
            for (int i = 0; i < px.Length; i++)
            {
                double lum = 0.299 * px[i].r + 0.587 * px[i].g + 0.114 * px[i].b;
                sum += lum;
                sumSq += lum * lum;
            }
            double n = px.Length > 0 ? px.Length : 1;
            double mean = sum / n;
            double variance = (sumSq / n) - (mean * mean);
            result.Mean = mean;
            result.Std = variance > 0 ? System.Math.Sqrt(variance) : 0;

            var sb = new StringBuilder(64);
            for (int gy = 0; gy < 8; gy++)
            {
                for (int gx = 0; gx < 8; gx++)
                {
                    int x0 = gx * tex.width / 8;
                    int x1 = System.Math.Max(x0 + 1, (gx + 1) * tex.width / 8);
                    int y0 = gy * tex.height / 8;
                    int y1 = System.Math.Max(y0 + 1, (gy + 1) * tex.height / 8);
                    double acc = 0;
                    int count = 0;
                    for (int y = y0; y < y1; y += 2)
                    {
                        for (int x = x0; x < x1; x += 2)
                        {
                            Color32 c = tex.GetPixel(x, y);
                            acc += 0.299 * c.r + 0.587 * c.g + 0.114 * c.b;
                            count++;
                        }
                    }
                    double cell = count > 0 ? acc / count : 0;
                    int bucket = Mathf.Clamp((int)(cell / 16.0), 0, 15);
                    sb.Append("0123456789abcdef"[bucket]);
                }
            }
            result.Fingerprint = sb.ToString();
        }

        // ── Report ───────────────────────────────────────────────────────────────────

        void Finish()
        {
            if (_finished) return;
            _finished = true;
            _wall.Stop();

            // Drain any file shots still in flight rather than losing them. One more frame is enough
            // because the capture was requested at least two frames ago by now in the common case;
            // anything still missing is reported as missing, which is itself a result.
            try
            {
                PumpFileShotReadbacks();
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[Scenario] final readback failed: {e.Message}");
            }

            if (_rt != null)
            {
                _rt.Release();
                Object.Destroy(_rt);
                _rt = null;
            }
            if (_rtReadback != null)
            {
                Object.Destroy(_rtReadback);
                _rtReadback = null;
            }

            // A capture still in flight is written before the target goes away: the RT holds the last
            // completed frame, so dropping it here would lose exactly the frame the run ended on -
            // usually the one the verdict is about.
            if (_recordPending) WriteRecordFrame();
            WriteRecordManifest();

            if (_recordRt != null)
            {
                _recordRt.Release();
                Object.Destroy(_recordRt);
                _recordRt = null;
            }
            if (_recordFlipRt != null)
            {
                _recordFlipRt.Release();
                Object.Destroy(_recordFlipRt);
                _recordFlipRt = null;
            }
            if (_recordTex != null)
            {
                Object.Destroy(_recordTex);
                _recordTex = null;
            }

            string dir = DumpDirectory();
            string stamp = System.DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string baseName = "scenario_" + _tag + "_" + stamp;

            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, baseName + ".csv"), BuildCsv());
                string summary = BuildSummary();
                File.WriteAllText(Path.Combine(dir, baseName + ".txt"), summary);
                Debug.Log(summary);
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[Scenario] could not write report: {e.Message}");
            }

            // Hard exit through two doors, same contract as the Net tab dump's writer: a clean
            // Application.Quit, and a watchdog for the wedged case. A client that never connected can
            // sit in a scene load forever, and a harness waiting on it would hang rather than fail.
            var guard = new GameObject("[PfeScenarioQuitGuard]");
            Object.DontDestroyOnLoad(guard);
            guard.AddComponent<HardExitWatchdog>().Arm(2.0f, 0);
            Application.Quit();
        }

        string BuildCsv()
        {
            var sb = new StringBuilder(_totalFrames * 48);

            if (_netCheck)
            {
                // The net columns are appended to the move schema rather than replacing it, so one
                // reader handles both files and a netcheck CSV still has the position columns a
                // regression investigation needs.
                sb.AppendLine("frame,unityFrame,phase,inputX,inputY,posX,posY,shot," +
                              "control,paused," +
                              "netTicks,localProj,projUnits,projPlayers,sync,live,roomTxApplied," +
                              "snapOther,snapSelf,peerX,peerY,peerShots,peerFire,peerProjectiles");
                for (int i = 0; i < _frame; i++)
                {
                    sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_unityFrame[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_phase[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_inputX[i].ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_inputY[i].ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_posX[i].ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_posY[i].ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_shotIndex[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      // 0/1, not -1: unlike the session's counters these are read from the local
                      // player, which either exists or does not. A row with no player carries 0 for
                      // both, which reads correctly as "neither gate let anything through".
                      .Append(_netControl[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netPaused[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netTicks[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netLocalProj[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netProjUnits[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netProjPlayers[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netSync[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netLive[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netRoomTxApplied[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netSnapOther[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netSnapSelf[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      // Invariant "R" round-trips a float exactly and writes NaN as "NaN", which is
                      // what the checker looks for. A "F2" would have turned NaN into "NaN" too, but
                      // a fixed format would also have quantised the walk to 1/100 px per row and made
                      // a slow drift indistinguishable from jitter.
                      .Append(_netPeerX[i].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netPeerY[i].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                      // -1, not 0, when no body row carried the token: "the peer's body was not
                      // published" and "the body had fired nothing yet" are different facts, and a
                      // checker that read the absence as zero would call an unbuilt body a quiet one.
                      .Append(_netPeerShots[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netPeerFire[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netPeerProjectiles[i].ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
                return sb.ToString();
            }

            sb.AppendLine("frame,unityFrame,phase,inputX,inputY,posX,posY,shot");
            for (int i = 0; i < _frame; i++)
            {
                sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(_unityFrame[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(_phase[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(_inputX[i].ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                  .Append(_inputY[i].ToString("F3", CultureInfo.InvariantCulture)).Append(',')
                  .Append(_posX[i].ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                  .Append(_posY[i].ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                  .Append(_shotIndex[i].ToString(CultureInfo.InvariantCulture)).AppendLine();
            }
            return sb.ToString();
        }

        string BuildSummary()
        {
            var lines = new List<string>();
            lines.Add("=== PFE scenario test ===");
            lines.Add($"tag                : {_tag}");
            lines.Add($"move direction     : {_moveName}   (keys: {KeyList(_holdKeys)})");
            // The gate, at the end of the run. Printed unconditionally rather than only on failure:
            // "the walk happened" and "the walk happened with the gate shut" are the same numbers,
            // and only this line tells them apart.
            lines.Add($"input gate         : {GateText()}");
            if (_netCheck && _frame > 0)
            {
                // The per-frame gate, counted rather than sampled. The line above is the state at the
                // END of the run, which is the one moment a walk step is not looking at: a popup that
                // closed on frame 40 and a gate that was open all along print identically. These
                // counts say how many rows had the key, the control lock and the world, so a walk
                // that did not happen names its own cause.
                int keys = 0, control = 0, paused = 0;
                for (int i = 0; i < _frame; i++)
                {
                    if (Mathf.Abs(_inputX[i]) > 0.01f) keys++;
                    if (_netControl[i] > 0) control++;
                    if (_netPaused[i] > 0) paused++;
                }
                lines.Add($"input rows         : {keys}/{_frame} with a key, " +
                          $"{control} in control, {paused} world-paused");
            }
            lines.Add($"warmup / measured  : {_warmupFrames} / {_measuredFrames}   (hold ends at frame {_holdEndFrame})");
            lines.Add($"frames recorded    : {_frame}");
            lines.Add($"ticks / exceptions : {_updates} / {_exceptions}   last={_lastException}");
            lines.Add($"probe wall time    : {_wall.Elapsed.TotalSeconds:F2} s for {_updates} ticks");
            lines.Add($"isDebugBuild       : {Debug.isDebugBuild}   (False makes every custom marker a silent zero)");
            lines.Add($"batchmode          : {Application.isBatchMode}");
            lines.Add($"screen             : {Screen.width}x{Screen.height}");
            lines.Add($"camera             : {(_camera == null ? "(none found)" : _camera.name)}");
            lines.Add($"player             : {(_player == null ? "(NOT FOUND)" : _player.name)}");
            lines.Add($"input reader       : {(_input == null ? "(NOT RESOLVED)" : "resolved")}");
            lines.Add("");

            if (_netCheck)
            {
                AppendNetCheckSection(lines);

                // The move/shot questions below belong to the other script entirely: netcheck never
                // presses a key and never takes a shot, so answering "player did not move" here would
                // be a harness fault dressed as a finding. The net verdict was printed above.
                return string.Join("\n", lines);
            }

            // ── Movement ──
            lines.Add("--- movement ---");
            if (_player == null)
            {
                lines.Add("Q1 player resolved                                 : NO  (movement INCONCLUSIVE)");
            }
            else if (_input == null)
            {
                lines.Add("Q1 player resolved                                 : YES");
                lines.Add("Q2 InputReader resolved from container              : NO  - could not inject");
            }
            else if (_frame <= _holdEndFrame || _playerFirstFrame >= _holdEndFrame)
            {
                // Either the run ended before the hold phase finished, or the player only appeared
                // after it had already ended. Reported rather than indexed into, because an
                // IndexOutOfRange here would abort the report - and the report is the only output.
                lines.Add("Q1 player resolved                                 : YES");
                lines.Add("Q2 InputReader resolved from container              : YES");
                lines.Add($"Q3 hold window measurable                           : " +
                          $"INCONCLUSIVE - run ended at frame {_frame}, hold ends at {_holdEndFrame}, " +
                          $"player first seen at frame {_playerFirstFrame}");
            }
            else
            {
                Vector2 expected = ExpectedDirection(_moveName);
                // Baseline = the later of the scheduled settle end and the frame the player was
                // first resolved (see _playerFirstFrame). Differencing against a frame where the
                // player did not exist yet would report the spawn position as displacement.
                int baseline = _playerFirstFrame > _warmupFrames ? _playerFirstFrame : _warmupFrames;
                double holdDx = _posX[_holdEndFrame] - _posX[baseline];
                double holdDy = _posY[_holdEndFrame] - _posY[baseline];
                double releaseDx = _posX[_frame - 1] - _posX[_holdEndFrame];
                double releaseDy = _posY[_frame - 1] - _posY[_holdEndFrame];

                // Along the expected axis, so a diagonal player or a diagonal input does not muddy it.
                double holdAlong = holdDx * expected.x + holdDy * expected.y;
                double releaseAlong = releaseDx * expected.x + releaseDy * expected.y;

                int heldFrames = 0, liveFrames = 0;
                for (int i = baseline; i < _holdEndFrame; i++)
                {
                    heldFrames++;
                    if (Mathf.Abs(_inputX[i]) > 0.01f || Mathf.Abs(_inputY[i]) > 0.01f) liveFrames++;
                }

                lines.Add("Q1 player resolved                                 : YES");
                lines.Add("Q2 InputReader resolved from container              : YES");
                lines.Add($"Q3 live input non-zero while keys held              : " +
                          $"{(liveFrames > 0 ? "YES" : "NO")}   ({liveFrames}/{heldFrames} frames; " +
                          $"max |x|={MaxAbs(_inputX, baseline, _holdEndFrame):F3})");
                lines.Add($"Q4 player MOVED during hold                         : " +
                          $"{(holdAlong > 0.1 ? "YES" : "NO")}   ({holdAlong:F4} along {_moveName}; " +
                          $"dx={holdDx:F4} dy={holdDy:F4})");
                lines.Add($"   baseline / hold end / run end frames             : " +
                          $"{baseline} / {_holdEndFrame} / {_frame - 1}" +
                          (_playerFirstFrame > _warmupFrames
                              ? $"   (player first seen at frame {_playerFirstFrame})"
                              : ""));
                lines.Add($"   position at baseline / hold end / run end        : " +
                          $"({_posX[baseline]:F4},{_posY[baseline]:F4}) -> " +
                          $"({_posX[_holdEndFrame]:F4},{_posY[_holdEndFrame]:F4}) -> " +
                          $"({_posX[_frame - 1]:F4},{_posY[_frame - 1]:F4})");
                // Not a failure either way: a controller with momentum drifts, one without stops dead.
                // What WOULD be damning is moving further after release than during the hold, because
                // that means something other than the injected input is driving the player.
                bool releaseIsSane = System.Math.Abs(releaseAlong) <= System.Math.Abs(holdAlong) + 0.01;
                lines.Add($"Q5 after release, drift <= hold displacement        : " +
                          $"{(releaseIsSane ? "YES" : "NO")}   ({releaseAlong:F4} along {_moveName}; " +
                          $"INFO only - momentum is not a failure)");
                if (holdAlong <= 0.1)
                {
                    lines.Add("   NOTE: no displacement. Check the action map is enabled, the composite binding");
                    lines.Add("   keys match -pfe-scenario-move, and that the player is not blocked by geometry");
                    lines.Add("   (the player spawns into a room; a wall in the hold direction looks identical).");
                }
            }
            lines.Add("");

            // ── Screenshots ──
            lines.Add("--- screenshots ---");
            if (_shotCount == 0)
            {
                lines.Add("not requested");
            }
            else
            {
                lines.Add($"requested / produced                              : {_shotCount} / {_shots.Count}");
                // The rt variant completes via a coroutine and the file variant via a read-back, so
                // they arrive out of order; sort so the report reads shot by shot.
                _shots.Sort((a, b) => a.Index != b.Index
                    ? a.Index.CompareTo(b.Index)
                    : string.CompareOrdinal(a.Mode, b.Mode));
                var fingerprints = new List<string>();
                int nonBlank = 0;
                foreach (ShotResult s in _shots)
                {
                    if (s.NonBlank) nonBlank++;
                    if (!string.IsNullOrEmpty(s.Fingerprint)) fingerprints.Add(s.Fingerprint);
                    lines.Add($"  #{s.Index} {s.Mode,-4} " +
                              $"{(s.Written ? "written" : "FAILED ")} " +
                              $"{s.Width}x{s.Height} mean={s.Mean:F2} std={s.Std:F2} " +
                              $"{s.Path}" + (s.Note.Length > 0 ? "  [" + s.Note + "]" : ""));
                    if (s.Fingerprint.Length > 0) lines.Add($"        fp {s.Fingerprint}");
                }

                lines.Add($"Q6 at least one non-blank shot                      : " +
                          $"{(nonBlank > 0 ? "YES" : "NO")}   ({nonBlank} non-blank)");
                if (fingerprints.Count > 0)
                {
                    int distinct = 1;
                    for (int i = 1; i < fingerprints.Count; i++)
                    {
                        if (fingerprints[i] != fingerprints[i - 1]) distinct++;
                    }
                    lines.Add($"Q7 frames differ over the run                       : " +
                              $"{(distinct > 1 ? "YES" : "NO")}   ({distinct} distinct fingerprints " +
                              $"of {fingerprints.Count})");
                }
                if (nonBlank == 0)
                {
                    lines.Add("   NOTE: every shot was blank. If BOTH the rt and file variants are blank the");
                    lines.Add("   headless player is not rendering a frame - which is a real finding about the");
                    lines.Add("   harness, not about the game. See the rt-vs-file comparison above.");
                }
            }

            return string.Join("\n", lines);
        }

        /// <summary>
        /// The netcheck verdict, written as a sequence of <c>step: value</c> lines the checker reads
        /// directly.
        ///
        /// <para><b>Why the step frames and not just a pass/fail.</b> "The run failed" is not a
        /// diagnosis. The frame each step was met on says where the session was slow, and a step with
        /// no frame says where it stopped — which is the difference between a genuinely broken wire
        /// and a client that joined after the room request had already been answered by nothing.</para>
        /// </summary>
        void AppendNetCheckSection(List<string> lines)
        {
            lines.Add("--- netcheck ---");
            lines.Add($"room requested             : ({_netRoomX}, {_netRoomY})" +
                      (_netRoomX == int.MinValue ? "   (none — using the boot room)" : ""));
            // What the run was ASKED to do, before what it did. A suite string that was never parsed
            // would otherwise be invisible in the artifact, and the run would look like a plain
            // netcheck that happened to pass.
            lines.Add($"suite                      : " +
                      (_netSteps.Count == 0 ? "(none — base chain only)" : SuiteList()));
            lines.Add($"final phase                : {_netPhase}   ({NetPhaseName(_netPhase)})");
            lines.Add($"verdict                    : " + (_netFailReason == null ? "COMPLETE" : "FAILED — " + _netFailReason));
            lines.Add($"connect frame              : {Frame(_netConnectFrame)}");
            lines.Add($"baseline frame             : {Frame(_netBaselineFrame)}");
            lines.Add($"room applied frame         : {Frame(_netRoomFrame)}");
            lines.Add($"enemies present frame      : {Frame(_netEnemiesFrame)}");
            lines.Add($"frames in netcheck         : {_frame}");
            // Published even when recording was never asked for, so "no video" is never ambiguous
            // between "not requested" and "requested and produced nothing". `key = value` rather than
            // the aligned prose of the lines around it: this one is meant to be greppable.
            lines.Add($"record_frames = {_recordCount}" +
                      (_recordFps > 0 ? $"   (asked for {_recordFps} fps, every {_recordStride} frame(s), " +
                                         $"cap {MaxRecordFrames})" : "   (not requested)"));
        }

        static string Frame(int frame) => frame < 0 ? "(never)" : frame.ToString(CultureInfo.InvariantCulture);

        /// <summary>The suite as it will actually run, in order, after deduping.</summary>
        string SuiteList()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _netSteps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(StepName(_netSteps[i]));
            }
            return sb.ToString();
        }

        static string NetPhaseName(int phase)
        {
            switch (phase)
            {
                case PhaseNetWait: return "wait-connect";
                case PhaseNetBaseline: return "wait-baseline";
                case PhaseNetRoom: return "enter-room";
                case PhaseNetEnemies: return "wait-enemies";
                case PhaseNetMove: return "move";
                case PhaseNetFire: return "fire";
                case PhaseNetHold: return "hold";
                case PhaseNetDone: return "done";
                case PhaseNetFailed: return "failed";
                default: return "?";
            }
        }

        static string KeyList(Key[] keys)
        {
            if (keys == null || keys.Length == 0) return "(none)";
            var parts = new string[keys.Length];
            for (int i = 0; i < keys.Length; i++) parts[i] = keys[i].ToString();
            return string.Join("+", parts);
        }

        /// <summary>
        /// The player's control gate as one line, for a failure message.
        ///
        /// <para><c>ControlActive</c> is <c>ScriptControlEnabled &amp;&amp; !ModalInputBlocked</c>, so
        /// the two operands are printed beside it: a closed gate is either a running script (the
        /// cutscene lock) or the important-message popup, and they need different fixes. A key press
        /// dismisses the popup; nothing the harness can do ends a cutscene.</para>
        /// </summary>
        string GateText()
        {
            if (_player == null) return "player not resolved";
            return $"ControlActive={_player.ControlActive} " +
                   $"ScriptControl={_player.ScriptControlEnabled} " +
                   $"ModalBlocked={_player.ModalInputBlocked} " +
                   $"WorldPaused={_player.WorldPaused} " +
                   $"Sim={_player.SimulationAttached}";
        }

        static float MaxAbs(float[] values, int from, int to)
        {
            float max = 0f;
            int end = Mathf.Min(to, values.Length);
            for (int i = Mathf.Max(0, from); i < end; i++)
            {
                float a = Mathf.Abs(values[i]);
                if (a > max) max = a;
            }
            return max;
        }

        // ── Resolution ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Resolved lazily and once, because at AfterSceneLoad the container may not be built yet -
        /// GameLifetimeScope builds in Awake, and a null container here would be a timing artefact
        /// rather than a wiring fault.
        /// </summary>
        void ResolveSceneObjects()
        {
            if (_player == null)
            {
                _player = Object.FindFirstObjectByType<PlayerController>();
                if (_player != null && _playerFirstFrame < 0) _playerFirstFrame = _frame;
            }
            if (_camera == null)
            {
                _camera = Camera.main != null ? Camera.main : Object.FindFirstObjectByType<Camera>();
            }
            if (_input == null)
            {
                if (_scope == null) _scope = Object.FindFirstObjectByType<GameLifetimeScope>();
                if (_scope != null && _scope.Container != null)
                {
                    // NOTE: no explicit <InputReader> type argument here, deliberately.
                    // VContainer's IObjectResolver declares TryResolve as a NON-generic instance
                    // method - bool TryResolve(Type type, out object resolved, object key = null) -
                    // and exposes the generic form only as an EXTENSION method in
                    // IObjectResolverExtensions. Writing TryResolve<InputReader>(...) therefore binds
                    // against the instance member and fails with CS0308 ("cannot be used with type
                    // arguments"); the extension is never consulted. Letting the out-parameter infer
                    // T is what makes the extension applicable, and it is the idiom the rest of this
                    // project already uses (HudBootstrapper.cs:335, DeveloperConsoleController.cs:132).
                    if (_scope.Container.TryResolve(out InputReader reader)) _input = reader;
                }
            }
        }

        static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "scenario";
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Where this run's CSV and summary are written: <c>-pfe-scenario-dir</c> when given, otherwise
        /// the per-machine capture folder.
        ///
        /// <para><b>Why the override is not merely convenient.</b> The default is one folder per
        /// <i>machine</i>, so two players of the same build write into it together. A harness that
        /// runs host and client side by side then has two files that cannot be attributed to a side,
        /// and a run directory that stays empty. The orchestrator passes a directory per process;
        /// this is the flag it passes.</para>
        /// </summary>
        string DumpDirectory()
        {
            if (!string.IsNullOrEmpty(_dirOverride)) return _dirOverride;
#if UNITY_EDITOR
            return Path.Combine(Application.dataPath, "..", "ProfilerCaptures", "scenario");
#else
            return Path.Combine(Application.persistentDataPath, "ProfilerCaptures", "scenario");
#endif
        }
    }
}
