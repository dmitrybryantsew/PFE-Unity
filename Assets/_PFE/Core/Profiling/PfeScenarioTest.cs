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
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Systems.Combat;
// The cutscene lock's owner. `scriptLock` in the CSV says a gate is SHUT; only the system that owns
// the runners can say whether a runner is still waiting for a key or the lock is stale.
using PFE.Systems.Map.Scripting;
using PFE.Systems.Weapons;
// The PipBuck's open flag, which is the ONLY safe way to decide whether to press Tab: the key is a
// toggle, so a press made to "make sure" is a press that opens the device instead of closing it.
using PFE.UI.PipBuck;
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

        // Opt-in in-world expected-vs-actual overlay. Its own flag rather than a value of -Record:
        // recording renders the frame, the overlay also draws into it, and a perf baseline must be
        // able to reject either one independently. Both are read by PfeNetHarnessFlags so the
        // shipping net code (which cannot reference this file's assembly direction) can see them.
        const string VisualDebugArg = "-pfe-scenario-visual-debug";

        // Unthrottled perf mode. It changes ONE thing in the player — whether PfeNetCheck pins the
        // frame rate — and that one thing is the difference between a run that can show a 4 ms
        // regression and one that cannot show anything below 16.67 ms.
        const string PerfModeArg = "-pfe-scenario-perf";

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

        /// <summary>
        /// The schema of the netcheck CSV's COLUMN SET, which is a different contract from
        /// <c>phase_schema</c> (the numbering of the phase integers).
        ///
        /// <para><b>Why it is separate.</b> The phase numbers are unchanged by a new column, so
        /// bumping <c>phase_schema</c> would claim a renumbering that did not happen and would
        /// mislead every reader of the two sidecar keys. What DOES change is the set of columns a
        /// checker may assume: 3 adds the smoothness/sync/visual columns
        /// (<c>reconcileErrPx</c>, <c>reconcileSnaps</c>, <c>facingLocal</c>, <c>facingPeer</c>,
        /// <c>animFrames</c>, <c>wpnOffPx</c>, <c>bytesOut</c>, <c>bytesIn</c>, <c>snapJitterMs</c>),
        /// and 4 adds the three that say WHY the input gate was shut (<c>scriptLock</c>,
        /// <c>modalBlocked</c>, <c>pipOpen</c>).
        /// An older player writes schema 2 or 3, and the checker refuses to read those columns out of
        /// it instead of reporting "the peer never animated" about a CSV that has no such column.</para>
        ///
        /// <para><b>Why schema 4 exists at all.</b> <c>control</c> is one bit with two causes:
        /// <c>ControlActive = ScriptControlEnabled &amp;&amp; !ModalInputBlocked</c>. The run of
        /// 2026-12-09 22:51 spent its whole move window with <c>control=0</c> and the summary could
        /// only print the gate at the END, by which time it had reopened - so the artifact could not
        /// say whether a cutscene lock or the important-message popup had stopped the walk, and the
        /// two need different fixes. One bit per cause per frame is what makes that answerable from
        /// the file. <c>pipOpen</c> is the third because the PipBuck is the one blocker that does NOT
        /// close <c>control</c>: it freezes the world through the pause gate, so <c>paused</c> is the
        /// only trace it left - and <c>paused</c> is also S.A.T.S.</para>
        /// </summary>
        public const int NetCsvSchema = 4;

        /// <summary>
        /// The frame rate an UNTHROTTLED run is assumed to reach, used only to size the CSV arrays.
        ///
        /// <para>Deliberately generous. It is not a target and nothing is pinned to it: it exists so
        /// that a perf run's preallocated columns are big enough for the frames it will actually
        /// produce. Too low and the run loses its artifact part-way through; too high and it
        /// allocates a few megabytes it never fills. The asymmetry decides the direction.</para>
        /// </summary>
        const int PerfFrameRateCeiling = 600;

        // ── Static surface for the frame-series recorder ─────────────────────────────
        // The recorder (PfeFrameSeriesRecorder) is a separate component that attaches on the same
        // command line. It needs three facts it cannot observe itself: whether this run is the
        // netcheck phase machine at all, which phase that machine is in, and where the local player
        // is. Statics rather than a reference because either component may hook first, and the
        // recorder must keep working when the scenario has already finished (it flushes on destroy).

        static PfeScenarioTest _instance;

        /// <summary>True while a netcheck phase machine is running in this process.</summary>
        public static bool IsNetCheckActive =>
            _instance != null && _instance._netCheck && !_instance._finished;

        /// <summary>The netcheck phase integer (10..18), or 0 when no netcheck run is active.</summary>
        public static int CurrentNetPhase => _instance != null ? _instance._netPhase : 0;

        /// <summary>The local player's position in Unity world units, or zero before it resolves.</summary>
        public static Vector2 CurrentPlayerPos =>
            _instance != null && _instance._player != null
                ? (Vector2)_instance._player.transform.position
                : Vector2.zero;

        /// <summary>Whether this run asked for the in-world expected-vs-actual overlay.</summary>
        public static bool VisualDebugRequested { get; private set; }

        /// <summary>Whether this run asked for unthrottled perf mode.</summary>
        public static bool PerfModeRequested { get; private set; }

        /// <summary>Whether this run asked for the review recorder, and at what cadence. Published to
        /// the sidecar so "record_frames=0" is never ambiguous between "not asked for" and "asked for
        /// and produced nothing".</summary>
        public static int RecordFpsRequested { get; private set; }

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

        /// <summary>
        /// The eight keyboard states a netcheck frame can ask for, indexed by a three-bit mask:
        /// 1 = the walk is held, 2 = a dismissal press is due, 4 = the PipBuck is open.
        ///
        /// <para><b>A table, not a concatenation.</b> <c>KeyboardState</c> resolves each
        /// <c>Key</c> to a <c>ButtonControl</c> by index and throws on <c>Key.None</c>, so the array
        /// cannot be padded to a fixed length and then sliced by count — the unused tail has to be
        /// <i>absent</i>, which means a different array per combination. Built once in
        /// <c>Configure</c>: the nudge runs inside the move phase, which is the one place in this
        /// harness that measures timing, so it must not allocate per frame.</para>
        /// </summary>
        Key[][] _chords;

        /// <summary>The mask whose state was last queued, so a frame that wants nothing new can skip
        /// the event — except in the move phase, where re-queueing every frame is measured to be
        /// required (see the comment at the injection site).</summary>
        int _netKeyMask;

        /// <summary>Frames left before <see cref="PipCloseKey"/> may be pressed again.</summary>
        int _pipCloseCooldown;

        /// <summary>How many times this run closed the PipBuck. For the summary and for the checker's
        /// "the harness never had to" reading.</summary>
        int _pipClosePresses;

        /// <summary>The device, resolved from the container. Null until the HUD has been built.</summary>
        PipBuckManager _pipBuck;

        /// <summary>Where the fire step aims the cursor, in screen pixels. Set once, when the step
        /// arms, so the click is an attack rather than an interact with whatever stands next to the
        /// player. See <see cref="NetFireAimPoint"/>.</summary>
        Vector2 _netAimScreen;
        bool _netAimSet;
        bool _netFireWeaponIsAuto = true;
        // One mouse state per frame. The skip latch is the RIGHT button (ScriptInputProbe.Poll),
        // while the fire step owns the LEFT button; both write through QueueStateEvent, and the last
        // event in a frame is the state the device sees. A per-frame field keeps the two halves from
        // silently overwriting each other on a frame where both want a press.
        bool _netAttackQueued;
        bool _netSkipHeld;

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

        /// <summary>
        /// The key that advances one line of a blocking script dialogue — <c>ctr.keyPressed</c>
        /// (<c>Ctr.as:551</c>) as the port models it, <c>ScriptInputProbe.ActionKeyPressed</c>.
        ///
        /// <para><b>F7 cannot do this one.</b> A blocking <c>dial</c> holds the cutscene control lock
        /// (<c>ScriptRunner</c> line ~454) and only releases it when the runner sees a press on this
        /// latch or the skip latch; the important-message popup it is <i>not</i>, and no amount of
        /// "any key" reaches it. That is why the 2026-12-09 run sat with <c>control=0</c> for the
        /// whole move window while the nudge was already pressing F7 every other frame: the harness
        /// was knocking on the wrong door.</para>
        ///
        /// <para>E is the port's own addition to that latch (<c>ScriptInputProbe.Poll</c> feeds it
        /// from <c>InputReader.Interact</c> so a keyboard-only player can read a conversation), so
        /// pressing it cannot skip anything the mouse path could not. It is only ever pressed while
        /// the gate is shut, and an interact is gated on <c>ControlActive</c>
        /// (<c>PlayerController.CurrentInteractTarget</c>), so this cannot turn into an interact with
        /// whatever is under the cursor.</para>
        /// </summary>
        const Key AdvanceKey = Key.E;

        /// <summary>
        /// The key that closes the PipBuck — <c>InputReader.PipToggle</c> is <c>&lt;Keyboard&gt;/tab</c>
        /// and <c>PipBuckBootstrapper</c> routes it to <c>PipBuckManager.OnOff()</c>, which is a
        /// toggle. So this is pressed <b>only</b> while <see cref="PipOpenNow"/> says the device is
        /// open: a blind press opens it, freezes the world, and covers the view — the exact symptom
        /// this is here to clear.
        /// </summary>
        const Key PipCloseKey = Key.Tab;

        /// <summary>
        /// Frames to wait after pressing <see cref="PipCloseKey"/> before pressing it again.
        ///
        /// <para><c>OnOff</c> writes <c>_vm.Active.Value</c> synchronously, so in practice one press
        /// is enough and this never elapses. It exists for the case where the device <i>refuses</i>:
        /// <c>PipBuckManager</c> drops page actions while <c>IsInputCaptureActive()</c>, and a toggle
        /// that is pressed again the very next frame would reopen what the previous one closed. Ten
        /// frames is longer than any of that takes and short enough that the walk loses a third of a
        /// second rather than the whole window.</para>
        /// </summary>
        const int PipCloseCooldownFrames = 10;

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
        // The perf series' steady-state window is opened once, on the frame the enemy phase
        // completes. That frame is the first one on which the world is fully populated and the
        // session is no longer in a handshake, so it is the same boundary the perf scenario uses -
        // and the flag exists because every step's success path can land here through NextStep(),
        // and a second NotifySteadyStateStart would move the window forward mid-run.
        bool _netSteadyNotified;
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

        /// <summary>
        /// Why <c>control</c> was 0, split into its two operands, plus the one blocker that never
        /// touches <c>control</c> at all.
        ///
        /// <para><c>control</c> alone is one bit with two causes: <c>ControlActive =
        /// ScriptControlEnabled &amp;&amp; !ModalInputBlocked</c>. The run of 2026-12-09 22:51 spent
        /// 338 rows with <c>control=0</c>, and the artifact could not say whether a cutscene lock or
        /// the important-message popup had stopped the walk - so the only honest reading was "the
        /// walk never happened", which is the symptom and not the cause. The two need different
        /// fixes: a popup is dismissed by a press, a cutscene lock by the advance key or by the script
        /// finishing.</para>
        ///
        /// <para><c>pipOpen</c> is separate because the PipBuck freezes the world through the pause
        /// gate and leaves <c>control</c> open - so <c>paused</c> was its only trace, and
        /// <c>paused</c> is also S.A.T.S. A reader that cannot tell those apart will one day
        /// "explain" a frozen walk by a device nobody opened.</para>
        /// </summary>
        int[] _netScriptLock;
        int[] _netModalBlocked;
        int[] _netPipOpen;

        // ── Phase 2 columns: smoothness, sync accuracy and visual invariants ─────────
        // Every one of these is a number the session already computes and publishes on a panel row;
        // they are copied into the per-frame series because a panel row is read once (at teardown)
        // while these questions are about the SHAPE of a window - a drift, a sign flip, a frozen
        // animation. -1 is "the session has not published this yet", which is why none of them is
        // defaulted to 0: a reconcile error of 0 and an absent reconcile are different facts.
        float[] _netReconcileErrPx;
        int[] _netReconcileSnaps;
        int[] _netFacingLocal;
        int[] _netFacingPeer;
        int[] _netAnimFrames;
        float[] _netWeaponOffPx;
        // Bytes per second, computed from consecutive changes of the published cumulative totals.
        // A rate rather than a total because the two files that would have to be joined to derive it
        // (the scenario CSV has no clock, the frames CSV has no bytes) are written by different
        // components, and a checker that joins them across two processes is a checker that can be
        // off by a whole panel period.
        float[] _netBytesOutBps;
        float[] _netBytesInBps;
        float[] _netSnapJitterMs;

        // Rate bookkeeping. The panel publishes at 4 Hz, so a rate is the delta between two
        // PUBLISHED values over the wall time between them - not a per-frame delta of a number that
        // only moves four times a second. `LastTotal` starts at -1 so the first sample SEEDS rather
        // than reporting the whole session's bytes over one frame.
        ByteRate _rateOut;
        ByteRate _rateIn;

        // ── Camera readback ──────────────────────────────────────────────────────────────────────
        // The camera was the one view element no artifact could see, and play-test #13 lost the whole
        // game view on the client for 250 frames with every counter healthy: the camera sat ~5.5
        // units BELOW its own player, so the room became a strip at the top of the screen. Recovering
        // that from a 640x360 capture meant measuring pixel shifts, and a shift cannot distinguish
        // "the camera left the player" from "the camera zoomed out" - which are different bugs with
        // different owners.
        //
        // Kept as run-level scalars rather than CSV columns: the question is a MAXIMUM and the frame
        // it happened on, not a series, and a series would have needed a schema bump to answer a
        // one-line question. `_camMaxDist` is -1 until the first sample, so "never sampled" and
        // "sampled and never moved" stay different facts.
        float _camMaxDist = -1f;
        int _camMaxDistFrame = -1;
        float _camMinOrtho = -1f;
        float _camMaxOrtho = -1f;
        bool _camStaticSeen;
        string _camTargetName;

        // A camera is a LAG, not a snap: `CameraFollow` is `Lerp(pos, target, smoothSpeed*dt)` with
        // smoothSpeed 5, so when the world TELEPORTS the player — the boot spawn, or a room change —
        // the camera is legitimately several units behind for a moment while it catches up. That
        // catch-up is not a follow defect, and counting it let the spawn frame decide the gate:
        // measured 2026-12-11, the host spawned at x=8.4 on frame 342 and the first sampled frame
        // (343) read 7.55 units, so `visual/camera-follows-player` went red on a run where nothing
        // was wrong with the follow at all.
        //
        // So a TELEPORT — a per-frame jump no walk can produce — opens a settle window during which
        // the distance is not recorded. A camera that is genuinely off its player never catches up,
        // so once the window closes its distance is still large and the gate still fails: the window
        // hides the transient, not the fault.
        Vector3 _camLastPlayerPos;
        bool _camHasLastPos;

        /// <summary>Set once, the first time <see cref="KeepDevicesAlive"/> has to correct the
        /// background-input behaviour — the proof that the Configure-time write did not stick.</summary>
        bool _backgroundBehaviourReasserted;
        /// <summary>Set once per device when <see cref="KeepDevicesAlive"/> has to re-enable a
        /// device Unity disabled while unfocused before <c>AfterSceneLoad</c>.</summary>
        bool _keyboardReenabled;
        bool _mouseReenabled;
        float _camSettleUntil;
        const float CamSettleSeconds = 0.75f;
        // A walk is ~1.25 units/s (measured: 495 px over 4 s); even at 10 fps that is 0.125 units a
        // frame, so 1 unit in a single frame is a teleport and cannot be mistaken for movement.
        const float CamTeleportUnits = 1.0f;
        // -1 until sampled, then 1/0 for "the driver's target IS the local player". A tri-state
        // because "the camera follows something else" and "there was no camera to ask" are
        // different findings, and a default 0 would report the second as the first.
        int _camFollowsPlayer = -1;

        int _scriptLockHolders = -1;
        int _scriptLockFrames = -1;
        int _scriptActionLatched = -1;
        int _scriptAdvanceLatched = -1;

        // The same six numbers, readable by `PfeNetCheck`'s sidecar writer at teardown. -1 means
        // "never sampled", which is what a non-netcheck run and a run with no camera both report —
        // and what the checker reads as "this artifact cannot answer the question" rather than as a
        // healthy zero.
        public static float CameraMaxDistance { get; private set; } = -1f;
        public static int CameraMaxDistanceFrame { get; private set; } = -1;
        public static float CameraOrthoMin { get; private set; } = -1f;
        public static float CameraOrthoMax { get; private set; } = -1f;
        public static bool CameraStaticSeen { get; private set; }
        public static int CameraFollowsPlayer { get; private set; } = -1;

        // The cutscene lock, named. `control=0` alone says a gate is shut but not who shut it: a
        // runner still WAITING can be advanced, a runner with no key latch cannot, and a lock with
        // no holder at all is stale. -1 means "never sampled", so a player without these keys is
        // visibly different from a healthy zero. Mirrored onto statics for the teardown sidecar,
        // exactly like the camera numbers.
        public static int ScriptLockHolders { get; private set; } = -1;
        public static int ScriptLockFrames { get; private set; } = -1;
        public static int ScriptActionLatched { get; private set; } = -1;
        public static int ScriptAdvanceLatched { get; private set; } = -1;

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
            _instance = this;

            // Keep injected keyboard/mouse events alive even if this windowed player launches or
            // runs unfocused. A netcheck run launches TWO players: the host first, the client 5 s
            // later, and the client window takes the foreground. Unity's Input System default
            // (`ResetAndDisableNonBackgroundDevices`) then resets and DISABLES the host's devices on
            // focus loss, and every `QueueStateEvent` the host's walk step sends is silently dropped.
            //
            // Measured 2026-12-11 on a `-Perf` run: the host armed its walk and held D for 34 s while
            // `inputX` stayed 0.000 on all 19,091 rows and `control` was 1 - the key never reached the
            // action - while the foreground client walked 495 px. The harness is the only player with
            // no hands, so it must not depend on which window the OS happened to focus.
            //
            // `PfePerfScenario` has carried this guard since it was written; the netcheck harness did
            // not, and a `-Perf` netcheck run is exactly the windowed case that needs it.
            if (InputSystem.settings != null)
            {
                InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }
            // Re-enable Keyboard/Mouse immediately if Unity's InputManager already disabled them
            // before AfterSceneLoad (when the player launched unfocused under the default
            // ResetAndDisableNonBackgroundDevices). ApplySettings() never re-enables already-
            // disabled devices, and once IgnoreFocus is set OnFocusChanged(true) returns early too.
            KeepDevicesAlive();

            // Cleared BEFORE the flags are read, so a second scenario in one process (an EditMode
            // test that constructs one, or a scene reload) cannot inherit the previous run's mode and
            // silently measure a throttled build against an unthrottled baseline.
            PfeNetHarnessFlags.Reset();
            PerfModeRequested = HasArg(args, PerfModeArg);
            VisualDebugRequested = HasArg(args, VisualDebugArg);
            PfeNetHarnessFlags.PerfMode = PerfModeRequested;
            PfeNetHarnessFlags.VisualDebug = VisualDebugRequested;
            if (PerfModeRequested && VisualDebugRequested)
            {
                // The orchestrator refuses this pair before launching anything. Reaching it here
                // means the flags were assembled by hand, and the run is invalid as a measurement:
                // say so in the log rather than producing numbers nobody can compare.
                Debug.LogError("[Scenario] -pfe-scenario-perf with -pfe-scenario-visual-debug: the " +
                               "overlay draws and allocates, so this run is NOT a perf baseline.");
            }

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

            // Every keyboard state a netcheck frame can ask for, built once. See _chords: the array
            // length IS the message, so there has to be one per combination - and building them here
            // is what keeps the move phase, which is the one place in this harness that measures
            // timing, free of a per-frame allocation.
            _chords = new Key[8][];
            for (int mask = 0; mask < _chords.Length; mask++)
            {
                var chord = new List<Key>(_holdKeys.Length + 3);
                if ((mask & 1) != 0) chord.AddRange(_holdKeys);
                if ((mask & 2) != 0)
                {
                    chord.Add(DismissKey);
                    chord.Add(AdvanceKey);
                }
                if ((mask & 4) != 0) chord.Add(PipCloseKey);
                _chords[mask] = chord.ToArray();
            }

            string shotMode = StringArg(args, ShotModeArg, "both").ToLowerInvariant();
            _wantsRt = shotMode == "both" || shotMode == "rt";
            _wantsFile = shotMode == "both" || shotMode == "file";

            // Review recording. Parsed up front rather than lazily on the first captured frame, so a
            // run that asked for a video and produced none says so in its summary instead of looking
            // exactly like a run that never asked.
            _recordFps = Mathf.Clamp(IntArg(args, RecordFpsArg, 0), 0, 60);
            RecordFpsRequested = _recordFps;
            if (PerfModeRequested && _recordFps > 0)
            {
                // Recording renders a frame, encodes a PNG and reads it back - per captured frame,
                // on the same thread the timing columns are measuring. A run that does both is not a
                // perf baseline, it is a perf baseline with a per-frame spike every stride. The
                // orchestrator refuses this pair before it launches anything; a hand-assembled
                // command line that reaches here loses the recording rather than the measurement,
                // because the measurement is the thing that cannot be reconstructed afterwards.
                Debug.LogError($"[Scenario] -pfe-scenario-perf with -pfe-scenario-record-fps {_recordFps}: " +
                               "recording DISABLED - this run is a perf baseline.");
                _recordFps = 0;
                RecordFpsRequested = 0;
            }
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
                //
                // PERF MODE IS NOT CAPPED, so the cap above is the wrong multiplier for it. A 200 s
                // unthrottled run on this machine renders several hundred frames a second, and sizing
                // its arrays at 60 Hz would run off the end inside the first minute - losing the
                // artifact exactly when there is the most of it to read. The ceiling is an assumption,
                // and it is why NetCheckTick also has a hard guard: an assumption that is wrong must
                // produce a named failure, not an IndexOutOfRange inside the per-frame try/catch.
                int assumedFps = PerfModeRequested ? PerfFrameRateCeiling : PfeNetCheck.HarnessFrameRate;
                int budgetFrames = Mathf.CeilToInt(_netTotalSeconds * assumedFps) + 600;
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
                _netScriptLock = new int[_totalFrames];
                _netModalBlocked = new int[_totalFrames];
                _netPipOpen = new int[_totalFrames];
                _netReconcileErrPx = new float[_totalFrames];
                _netReconcileSnaps = new int[_totalFrames];
                _netFacingLocal = new int[_totalFrames];
                _netFacingPeer = new int[_totalFrames];
                _netAnimFrames = new int[_totalFrames];
                _netWeaponOffPx = new float[_totalFrames];
                _netBytesOutBps = new float[_totalFrames];
                _netBytesInBps = new float[_totalFrames];
                _netSnapJitterMs = new float[_totalFrames];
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
                    _netReconcileErrPx[i] = -1f;
                    _netReconcileSnaps[i] = -1;
                    _netFacingLocal[i] = -1;
                    _netFacingPeer[i] = -1;
                    _netAnimFrames[i] = -1;
                    _netWeaponOffPx[i] = -1f;
                    _netSnapJitterMs[i] = -1f;
                }
                // Seed sentinel: `ByteRate.Sample` treats LastTotal < 0 as "no previous publish",
                // and a default 0 would make the first sample look like a delta from the start of
                // the session - one enormous rate on the first frame the wire reports anything.
                _rateOut.LastTotal = -1;
                _rateIn.LastTotal = -1;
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
            // Out of rows. Only reachable when a run produces more frames than the CSV was sized
            // for - in practice an unthrottled run faster than PerfFrameRateCeiling, or a budget
            // raised after the arrays were allocated. Named and closed here rather than allowed to
            // throw: an IndexOutOfRange would be caught by the per-frame try/catch, counted as a
            // tick exception, and reported as "the run threw" - a verdict about the harness that
            // says nothing about what to change. This writes the artifact that does exist and says
            // exactly which number was too small.
            if (_frame >= _totalFrames)
            {
                Fail("budget", $"the CSV ran out of rows: frame {_frame} of {_totalFrames} " +
                               $"(perf_mode={PerfModeRequested} targetFrameRate=" +
                               $"{Application.targetFrameRate}). Raise -Frames or the phase budgets.");
                Finish();
                return;
            }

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

            // ── Phase 2 columns ─────────────────────────────────────────────────────────
            // The peer's three "what is it doing" readbacks, all -1 when no body row was published
            // so a run with no peer cannot read as a peer that is facing right, still and armed.
            _netFacingPeer[_frame] = rb.HasPeer ? rb.PeerFacing : -1;
            _netAnimFrames[_frame] = rb.HasPeer ? rb.PeerAnimFrames : -1;
            _netWeaponOffPx[_frame] = rb.HasPeer ? rb.PeerWeaponOffPx : -1f;

            // The LOCAL facing, by the same rule the session uses on both body shapes: the sign of
            // the root's localScale.x. `_player.transform` is the unit root - it is the transform
            // whose position is written to posX/posY above and compared against peerX/peerY - so a
            // facing read from it is in the same frame as the peer's, which is what makes a
            // "both bodies face the direction they walked" assertion a comparison rather than a
            // guess. -1 means "no player", not "facing left".
            _netFacingLocal[_frame] = _player == null
                ? -1
                : (_player.transform.localScale.x < 0f ? -1 : 1);

            // The reconciler's own numbers. Already -1 on a host, which publishes no reconcile row.
            _netReconcileErrPx[_frame] = rb.ReconcileErrPx;
            _netReconcileSnaps[_frame] = rb.ReconcileSnaps;
            _netSnapJitterMs[_frame] = rb.SnapJitterMs;

            SampleCamera();
            SampleScriptGate();

            float nowUnscaled = UnityEngine.Time.unscaledTime;
            _netBytesOutBps[_frame] = _rateOut.Sample(rb.BytesOut, nowUnscaled);
            _netBytesInBps[_frame] = _rateIn.Sample(rb.BytesIn, nowUnscaled);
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
                // The two operands of ControlActive, so a closed gate names itself. Written from the
                // player rather than from the harness's own decision, so they report the game's
                // state even on a frame where nothing was pressed.
                _netScriptLock[_frame] = _player.ScriptControlEnabled ? 0 : 1;
                _netModalBlocked[_frame] = _player.ModalInputBlocked ? 1 : 0;
            }
            // Read from the device, not from the last press the harness made: the point of the column
            // is "was it on screen", and a press that the device refused must not read as closed.
            _netPipOpen[_frame] = PipOpenNow() ? 1 : 0;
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
            // A new frame starts with no mouse state queued. The walk/skip/release writers below all
            // contribute to ONE MouseState; without this reset a late skip would inherit the previous
            // frame's "attack queued" flag and silently drop its own press.
            _netAttackQueued = false;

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
                        // Open the perf series' steady-state window here, not at boot. This is the
                        // first frame on which the world is populated, the handshake is over and the
                        // session is doing the thing being measured; the perf scenario opens its
                        // window at exactly the same boundary (see PfePerfScenario's warmup phase),
                        // so a netcheck window and a perfcheck window mean the same thing. Without
                        // it the recorder's window never opens on a netcheck run at all, and every
                        // per-frame number in frames_*.csv is startup noise.
                        NotifyNetSteadyState();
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

                        // ── The peer must be ABLE to walk before this side starts ──────────────
                        //
                        // `HasPeer` is true from the connect handshake: the body is built as soon as
                        // the peer's spawn arrives, which on the HOST is ~10 s before the peer's own
                        // player exists. A walk started then is a walk taken alone, and every "the
                        // peer's body followed me" / "the peer's body moved smoothly" assertion is
                        // then about a body standing still.
                        //
                        // Measured 2026-12-09, on a run where the replication link was working: the
                        // host walked on rows 2972..3235 and the client's body did not move until
                        // row 3299. Nothing was broken; the two walks simply never overlapped, and
                        // three assertions went red about it. The fix belongs here, at the only
                        // place that decides WHEN to walk.
                        //
                        // The client needs no equivalent: its own body does not attach until the
                        // host's spawn reaches it, so arming on `SimulationAttached` already waits.
                        if (rb.IsHost && !(rb.PeerHasUnit && rb.PeerCommands > 0))
                        {
                            if (waited > _netMoveSeconds + _netEnemySeconds)
                            {
                                Fail("move", $"the peer's body never became live after {waited:0.0}s " +
                                             $"(unit={rb.PeerHasUnit} cmd={rb.PeerCommands}), so a " +
                                             "walk now would be taken alone");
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

                    // The keys themselves are written by InjectNetKeyboard, once per frame, at the end
                    // of AdvanceNetCheck - see there for why the injection is not phase-local. What
                    // stays here is the ARRIVAL test: the walk is only worth measuring if both
                    // bodies moved.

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
                        // Aim before pulling the trigger, once. A click with an interactable under
                        // the cursor is an INTERACT, not a shot - see NetFireAimPoint - so the step
                        // would otherwise measure whatever happens to be standing next to the
                        // player this run.
                        _netAimScreen = NetFireAimPoint();
                        _netAimSet = true;
                        EnsureNetFireWeapon();
                        Debug.Log($"[Scenario] netcheck fire: aiming at ({_netAimScreen.x:0},{_netAimScreen.y:0}) " +
                                  $"of {Screen.width}x{Screen.height}, clear of the action reach");
                        _netMouseHeld = true;
                    }

                    // Re-queued every tick for the same reason the walk key is: a state event is
                    // overwritten by the device's own source on the next update, so a single press
                    // is a press the game never sees. Automatic weapons hold the button continuously;
                    // semi-auto weapons (such as Littlepip's starter `r32`, rapid=16) need a brief
                    // release so RangedWeaponController's 3-tick `t_auto` debounce clears between
                    // rounds, ensuring multiple rounds cross the wire even under WAN loss.
                    // Attack's binding is <Mouse>/leftButton - see InjectAttack for why the previous
                    // Key.Enter press could never fire anything.
                    bool triggerDown = _netFireWeaponIsAuto || (waited % 0.60f) < 0.35f;
                    if (triggerDown) InjectAttack(true);
                    else InjectAttack(false);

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
                        // The gate is printed here for the same reason the move step prints it: a
                        // shot that never happened has more than one cause, and "the peer never saw
                        // it" cannot tell an unfired round from an undelivered one. Measured
                        // 2026-12-09: the attack click was turned into an INTERACT with a vendor
                        // under the cursor, which opened the PipBuck's trade page - so the gate line
                        // is what shows `PipOpen=1` instead of a wire fault.
                        Fail("fire", $"role={(rb.IsHost ? "host" : "client")} the peer never saw the shot: " +
                                     $"shots={Fmt(rb.PeerShots)} (from {_netPeerShots0}) " +
                                     $"fire={Fmt(rb.PeerFire)} (from {_netPeerFire0}) " +
                                     $"projView={Fmt(rb.PeerProjectiles)} (from {_netPeerProjectiles0}) " +
                                     $"after {waited:0.0}s (input gate {GateText()})");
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

            // ── The frame's ONE keyboard state ──────────────────────────────────────────────
            // Written here, at the end, rather than inside a phase. A device has one state and
            // QueueStateEvent does not merge: two calls in a frame mean the second replaces the
            // first. While the injection lived inside `case PhaseNetMove` and the release lived in
            // Enter(), a dismissal press made on the frame a step ended was thrown away by the
            // release that followed it - and nothing said so, because the run simply recorded one
            // more frame of a shut gate.
            //
            // It is also the only place that can see all three things that want a key at once: the
            // walk (this phase), the cutscene lock (the player), and the PipBuck (a container
            // singleton, not a phase).
            InjectNetKeyboard();
        }

        /// <summary>
        /// Queues this frame's keyboard state: the walk, plus whatever press is needed to get the
        /// player back in control, plus the one press that closes the PipBuck.
        ///
        /// <para><b>Why the harness presses anything at all.</b> A netcheck run is the only player
        /// with no hands, and the game has three different ways to stop a player that has none:
        /// the important-message popup (<c>ModalInputBlocked</c>), a blocking script dialogue (the
        /// cutscene control lock), and the PipBuck (the pause gate, which freezes the world instead
        /// of the input). The first dismisses on any key, the second on the advance key only, and
        /// the third on its own toggle. A single "nudge" key cannot serve all three, and the run of
        /// 2026-12-09 22:51 is the measurement: F7 was pressed every other frame for the whole move
        /// window and <c>control</c> stayed 0, because what held it was a dialogue.</para>
        ///
        /// <para><b>Every press is an edge.</b> The popup and the dialogue both latch on a press
        /// EDGE and clear it after consuming it, so a held key is one press and then silence. The
        /// pulses are on even frames while the walk keys stay in every event, so a press never
        /// interrupts a walk already in progress.</para>
        /// </summary>
        /// <summary>
        /// Re-assert the background-input behaviour every frame, and say so the first time it has to.
        ///
        /// <para><b>Why per frame, when <c>Configure</c> already sets it.</b> Measured 2026-12-11
        /// across four runs of the SAME build: two had the host walk 495 px, and two had the host's
        /// <c>inputX</c> read 0.000 on every one of 21,642 move rows while the client read 1.000 on
        /// 20,369 of 20,371. A single assignment in <c>Configure</c> is therefore not reliable — it
        /// lands before the Input System has necessarily installed the settings object the player
        /// ends up using, and a later replacement discards it silently. The comparison is what keeps
        /// this cheap: it writes only when the value has actually drifted.</para>
        ///
        /// <para><b>Why it matters.</b> A netcheck run launches the host first and the client five
        /// seconds later; the client's window takes the foreground, and under the default
        /// <c>ResetAndDisableNonBackgroundDevices</c> Unity disables the host's devices. Every
        /// <c>QueueStateEvent</c> then goes to a live-but-DISABLED keyboard and is discarded without
        /// a word — <c>Keyboard.current</c> is not null, so <c>InjectKeys</c>' own warning never
        /// fires, and the run reports "the walk itself never happened" about a key it did send.</para>
        /// </summary>
        void KeepDevicesAlive()
        {
            if (!Application.runInBackground) Application.runInBackground = true;

            InputSettings settings = InputSystem.settings;
            if (settings != null && settings.backgroundBehavior != InputSettings.BackgroundBehavior.IgnoreFocus)
            {
                // Once per run, and only when it was needed: this is the evidence that the Configure-time
                // assignment did not stick, which no other readback can show.
                if (!_backgroundBehaviourReasserted)
                {
                    _backgroundBehaviourReasserted = true;
                    Debug.LogWarning(
                        "[Scenario] input backgroundBehaviour was '" + settings.backgroundBehavior +
                        "' at frame " + _frame + " despite Configure setting IgnoreFocus - re-asserting. " +
                        "Without this an unfocused peer's injected keys are silently dropped.");
                }

                settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }

            // Setting IgnoreFocus stops FUTURE focus losses from disabling devices, but Unity's
            // InputManager.ApplySettings() does NOT re-enable devices that were ALREADY disabled
            // before AfterSceneLoad (when the player launched unfocused under the default
            // ResetAndDisableNonBackgroundDevices — InputManager.cs:1287-1294, 3018). Worse, once
            // IgnoreFocus is set, OnFocusChanged(true) returns early (InputManager.cs:2989), so even
            // regaining focus later never re-enables them and every QueueStateEvent is dropped at
            // InputManager.cs:3355. Explicitly re-enable any disabled Keyboard/Mouse here.
            EnsureDeviceEnabled(Keyboard.current, ref _keyboardReenabled, "Keyboard");
            EnsureDeviceEnabled(Mouse.current, ref _mouseReenabled, "Mouse");
        }

        void EnsureDeviceEnabled(InputDevice device, ref bool logged, string name)
        {
            if (device == null || device.enabled) return;
            if (!logged)
            {
                logged = true;
                Debug.LogWarning(
                    "[Scenario] " + name + " was disabled at frame " + _frame +
                    " (isFocused=" + Application.isFocused + ", backgroundBehavior=" +
                    (InputSystem.settings != null ? InputSystem.settings.backgroundBehavior.ToString() : "null") +
                    ") - calling InputSystem.EnableDevice so queued input is not dropped.");
            }
            InputSystem.EnableDevice(device);
        }

        void InjectNetKeyboard()
        {
            KeepDevicesAlive();

            bool gateClosed = _player != null && !_player.ControlActive;
            bool pipOpen = PipOpenNow();
            bool pulse = (_frame & 1) == 0;

            int mask = 0;
            // The walk, once it has been armed. `_netKeysHeld` and not the phase alone: a step that
            // is still waiting for the peer's body to exist must not walk, or it walks alone and
            // move/overlaps has nothing to compare.
            if (_netPhase == PhaseNetMove && _netKeysHeld) mask |= 1;

            // The dismiss chord is gated on the gate being SHUT. Sent unconditionally it would fire
            // F7 and E into every healthy run, and a key pressed for no reason is a second variable
            // in the one phase that measures movement.
            if (gateClosed && pulse) mask |= 2;

            // The same closed gate gets a right-click EDGE once every other frame. `ScriptInputProbe`
            // latches both the line-advance and the skip flag on RMB; E (in the chord above) only
            // sets the first. A script that has run past its authored dialogue — or one that simply
            // has more lines than the run has patience for — is released by the skip, not by E.
            InjectScriptSkip(gateClosed && pulse);

            // The PipBuck is a TOGGLE. A press made "to be sure" opens it, freezes the world and
            // covers the view, so the only safe gate is the device's own open flag.
            bool pressPip = pipOpen && pulse && _pipCloseCooldown <= 0;
            if (pressPip)
            {
                mask |= 4;
                _pipCloseCooldown = PipCloseCooldownFrames;
                _pipClosePresses++;
                Debug.Log($"[Scenario] netcheck closed the PipBuck at frame {_frame} in phase " +
                          $"{_netPhase}: it was covering the view and holding the world paused " +
                          $"({_pipClosePresses} press(es) so far)");
            }
            else if (_pipCloseCooldown > 0)
            {
                _pipCloseCooldown--;
            }

            // Re-queued EVERY frame while walking, and that is not the same event a thousand times.
            // A queued state event survives only until the device's own source reports again: a
            // physical keyboard submits "all keys up" on the next update and the held key
            // disappears. Measured 2026-12-06 on this build and scene - queued once, inputX stayed
            // 0.000 for all 2013 move frames; queued per tick, max |x| was 1.000 for 119/120. The
            // cost is one event per frame, which is what a real keyboard sends anyway. Outside the
            // walk the event is only queued when the state CHANGES, so a hold phase that presses
            // nothing costs nothing.
            bool walking = (mask & 1) != 0;
            if (walking || mask != _netKeyMask) InjectKeys(_chords[mask]);
            _netKeyMask = mask;
        }

        /// <summary>
        /// Whether the PipBuck is on screen. False until the HUD has been built, which is the
        /// honest answer before it exists.
        ///
        /// <para>Resolved from the container rather than found in the scene: <c>PipBuckManager</c>
        /// is a plain class registered as a singleton (<c>UiAndHudInstaller</c>), and it is the
        /// object that knows, because it is the object that acquires the pause gate.</para>
        /// </summary>
        bool PipOpenNow() => _pipBuck != null && _pipBuck.IsOpen;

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

            // The walk ends with the phase, and the RELEASE is written by InjectNetKeyboard on this
            // same frame - it runs after this method returns, sees a phase that is no longer
            // PhaseNetMove, and queues the state without the movement keys. Injecting here as well
            // would put two keyboard states in one frame, and the device keeps the LAST one: a
            // dismissal press made on the transition frame would be thrown away by the release that
            // followed it, silently.
            //
            // Unconditional, and that is the point. Leaving it set through Enter(PhaseNetMove) let a
            // second move step start walking before its arming wait had confirmed the peer's body
            // existed - the walk was then taken alone and move/overlaps had nothing to compare.
            _netKeysHeld = false;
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

        /// <summary>
        /// Open the frame-series recorder's steady-state window, once, on the frame the enemy phase
        /// completes.
        ///
        /// <para><b>Why the recorder needs telling.</b> Its window is normally opened by
        /// <see cref="PfePerfScenario"/> when its own warmup phase ends; a netcheck run has no such
        /// phase, so without this call the window never opens and every number the recorder
        /// publishes describes boot. The recorder may not be attached at all (a plain netcheck run
        /// has no <c>-pfe-frameseries</c> on its command line), which is why this is a call that
        /// no-ops rather than a reference that must exist.</para>
        ///
        /// <para><b>Why once.</b> Every step's success path reaches the enemy phase's exit through
        /// <see cref="NextStep"/>, so a second call would slide the window forward to wherever the
        /// run happened to be and drop the frames it had already measured.</para>
        /// </summary>
        void NotifyNetSteadyState()
        {
            if (_netSteadyNotified) return;
            _netSteadyNotified = true;
            PfeFrameSeriesRecorder.NotifySteadyStateStart();
            Debug.Log($"[Scenario] netcheck steady-state window opened at frame {_frame}");
        }

        static string Fmt(int value) => value < 0 ? "(absent)" : value.ToString(CultureInfo.InvariantCulture);

        /// <summary>A camera measurement, or <c>-1</c> kept verbatim as the "never sampled" sentinel
        /// so a checker can see the difference between "0 units of drift" and "no camera at all".
        /// Invariant culture because these are parsed by the Python checker, not by a human.</summary>
        static string Fmt2(float value) => value.ToString("F2", CultureInfo.InvariantCulture);

        static string Fmt3(float value) => value.ToString("F3", CultureInfo.InvariantCulture);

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
                // The Phase 2 readbacks, all defaulted to "absent" rather than to zero. A host has
                // no reconciler and a run with no body row has no facing, and 0 is a legitimate
                // value for every one of these - so zero would be indistinguishable from silence.
                PeerFacing = -1, PeerAnimFrames = -1, PeerWeaponOffPx = -1f,
                BytesOut = -1L, BytesIn = -1L, SnapJitterMs = -1f,
                ReconcileErrPx = -1f, ReconcileSnaps = -1,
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
                else if (row.StartsWith("wire ", System.StringComparison.Ordinal))
                {
                    // Cumulative payload bytes and the arrival-jitter EMA. Scoped to `wire ` because
                    // the neighbouring `wireFault` row publishes `jitter=` and `dropped=`, and a
                    // bare scan would have read the INJECTED jitter (an input, echo of -JitterMs) as
                    // the MEASURED one - a number that then always agreed with whatever was asked for.
                    rb.BytesOut = PickLong(row, "bytesOut", rb.BytesOut);
                    rb.BytesIn = PickLong(row, "bytesIn", rb.BytesIn);
                    rb.SnapJitterMs = PickFloat(row, "jitterMs", rb.SnapJitterMs);
                }
                else if (row.StartsWith("reconcile ", System.StringComparison.Ordinal))
                {
                    // The client's own correction, which only a client publishes - so on a host these
                    // stay at their sentinels and "no reconcile error" is never a claim a host made.
                    rb.ReconcileSnaps = Pick(row, "snaps", rb.ReconcileSnaps);
                    rb.ReconcileErrPx = PickFloat(row, "errPx", rb.ReconcileErrPx);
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
                        // The `face=` token is a PAIR - `<drawn>/<recorded>` - and only the left half
                        // is a fact about the picture. `Pick` stops at the '/' because it only accepts
                        // digits and '-', so it returns the drawn facing and never the record's; that
                        // is the half a "does this machine draw the peer facing the way it is walking"
                        // assertion needs. The right half exists to tell "the rule is wrong" (both
                        // equal, both wrong) from "the mirror never ran" (drawn 1, recorded -1).
                        rb.PeerFacing = Pick(row, "face", -1);
                        rb.PeerAnimFrames = Pick(row, "frames", -1);
                        rb.PeerWeaponOffPx = PickFloat(row, "wpnOff", -1f);
                        // Re-read on every call, from the same first body row: `HasPeer` latches per
                        // call, so this block runs once per tick rather than once per run - which is
                        // what a COUNTER needs. `cmd` grows as the peer's commands arrive, and the
                        // move step waits for it to leave zero.
                        rb.PeerCommands = Pick(row, "cmd", -1);
                        // `(no unit)` is the panel's own marker for "this body has no unit record to
                        // read a facing from". A body built from the connect-time spawn has none yet;
                        // the peer's player only gets one when its own spawn arrives.
                        rb.PeerHasUnit = row.IndexOf("(no unit)", System.StringComparison.Ordinal) < 0;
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

            // Whether the peer's body is backed by a real unit record, and how many of the peer's
            // commands this machine has applied to it. Together they are the only host-side evidence
            // that the peer's PLAYER exists: the body is built from the connect-time spawn, so
            // `HasPeer` is true many seconds before the peer can move at all, and a move step gated
            // on `HasPeer` alone starts a walk nobody else is taking part in.
            public bool PeerHasUnit;
            public int PeerCommands;

            // Phase 2: what the peer's body is DOING, not just where it is. `PeerFacing` is the
            // facing this machine DRAWS (the `face=` token's left half), `PeerAnimFrames` is the
            // animation's own proof of life, and `PeerWeaponOffPx` is how far the drawn gun sits
            // from the body root. All three are -1 when no body row was published.
            public int PeerFacing;
            public int PeerAnimFrames;
            public float PeerWeaponOffPx;

            // Wire cadence. Cumulative bytes as published, and the arrival-jitter EMA in ms.
            public long BytesOut;
            public long BytesIn;
            public float SnapJitterMs;

            // The client's own correction. Absent (-1) on a host, which has no reconciler.
            public float ReconcileErrPx;
            public int ReconcileSnaps;
        }

        /// <summary>
        /// A bytes-per-second rate derived from a CUMULATIVE total that the panel republishes at
        /// 4 Hz.
        ///
        /// <para><b>Why a rate and not a per-frame delta.</b> The cumulative total only moves when
        /// the panel rebuilds, so a per-frame delta is zero on 3 frames out of 4 and the whole
        /// window's bytes on the fourth. Averaged over a window that is still correct, but its MAX
        /// is four times the truth - and the max is the number a "runaway bandwidth" gate looks at,
        /// so the gate would have fired at a quarter of its intended threshold.</para>
        ///
        /// <para><b>Why sample-and-hold.</b> Holding the measured rate until the next publish makes
        /// the window average an exact time-weighted mean (each value is held for the interval it
        /// was measured over), and makes the max the true peak of one 250 ms publish window. The
        /// hold is bounded at half a second: "unchanged across two rebuilds" is a quiet wire, and
        /// holding the previous number past that would report a dead link as a busy one.</para>
        /// </summary>
        struct ByteRate
        {
            public long LastTotal;
            public float LastTime;
            public float Held;

            public float Sample(long total, float now)
            {
                if (total < 0) return -1f;                 // the session never published this total
                if (LastTotal < 0 || total < LastTotal)
                {
                    // First publish, or a total that went BACKWARDS - a new session, or a reconnect
                    // that reset the counters. Seed and report nothing rather than a delta against
                    // another session's bytes, which would read as a multi-megabyte spike.
                    LastTotal = total;
                    LastTime = now;
                    Held = 0f;
                    return -1f;
                }
                if (total == LastTotal) return now - LastTime > 0.5f ? 0f : Held;
                float dt = now - LastTime;
                if (dt <= 0f) return Held;
                Held = (total - LastTotal) / dt;
                LastTotal = total;
                LastTime = now;
                return Held;
            }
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
        /// The 64-bit integer after <paramref name="key"/>= in a published row, or
        /// <paramref name="fallback"/> when the row does not carry it.
        ///
        /// <para>A separate helper from <see cref="Pick"/> because the byte totals are
        /// <c>long</c>: they are cumulative over the whole session and a wide WAN run is exactly the
        /// run that would push them past <c>int.MaxValue</c>, where <c>int.TryParse</c> fails and the
        /// readback silently keeps its previous value - so bandwidth would freeze at a healthy
        /// number in the one run that mattered.</para>
        /// </summary>
        static long PickLong(string row, string key, long fallback)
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
                        long.TryParse(row.Substring(start, end - start), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out long value))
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
            EnsureDeviceEnabled(keyboard, ref _keyboardReenabled, "Keyboard");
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
            _netAttackQueued = true;
            var mouse = Mouse.current;
            if (mouse == null) mouse = InputSystem.AddDevice<Mouse>();
            if (mouse == null)
            {
                Debug.LogWarning("[Scenario] Mouse.current is null and AddDevice failed - cannot inject Attack.");
                return;
            }
            EnsureDeviceEnabled(mouse, ref _mouseReenabled, "Mouse");
            var state = new MouseState();
            // WHERE the click lands is not decoration: `PlayerCommandExecutor.HandleAttackStart`
            // turns a left-click into an INTERACT when the cursor is over an interactable within
            // reach, and a click that becomes an interact is not a shot. Measured 2026-12-09: the
            // device position was never set, so the cursor sat wherever the virtual mouse was
            // created, a vendor happened to be within reach of it, and BOTH sides' fire steps
            // clicked the vendor instead of firing - the host opened its trade page and the client
            // threw HostWriteGuard on the turn-to-face.
            if (_netAimSet) state.position = _netAimScreen;
            state.WithButton(MouseButton.Left, pressed);
            state.WithButton(MouseButton.Right, _netSkipHeld);
            InputSystem.QueueStateEvent(mouse, state);
        }

        /// <summary>
        /// Press or release the SAME latch the oracle's right click sets — both `keyPressed` and
        /// `keyPressed2` (`Ctr.as:586-587`). E alone advances one dialogue line and never takes the
        /// skip branch, so a script with enough lines (or one whose dialogue id never resolves) can
        /// hold the cutscene lock for the whole run while the harness keeps pressing E. A right-click
        /// edge is the one input that is guaranteed to walk past the last line in a single press.
        ///
        /// <para>The attack and skip halves share one MouseState per frame: if the fire step already
        /// queued a state, the right button is carried there instead of queued again, because the
        /// device keeps the LAST event in a frame.</para>
        /// </summary>
        void InjectScriptSkip(bool pressed)
        {
            _netSkipHeld = pressed;
            if (_netAttackQueued) return;

            var mouse = Mouse.current;
            if (mouse == null) mouse = InputSystem.AddDevice<Mouse>();
            if (mouse == null)
            {
                Debug.LogWarning("[Scenario] Mouse.current is null and AddDevice failed - cannot inject the script skip.");
                return;
            }
            EnsureDeviceEnabled(mouse, ref _mouseReenabled, "Mouse");
            var state = new MouseState();
            if (_netAimSet) state.position = _netAimScreen;
            state.WithButton(MouseButton.Right, pressed);
            InputSystem.QueueStateEvent(mouse, state);
        }

        /// <summary>
        /// Where the fire step points the cursor, in screen pixels: the top of the window.
        ///
        /// <para><b>Why the top, and why that is provably out of reach.</b>
        /// <c>PlayerController.FindCursorTarget</c> rejects any hit whose closest point is further
        /// than <c>WorldConstants.ACTION_REACH</c> from the player, and the camera follows the player,
        /// so the top of the window is at least half the visible height away from them - several
        /// tiles, against a reach measured in one. Nothing a player could walk up to is under it.
        /// That is the difference between "the click means fire" and "the click means whatever
        /// happens to be next to the player this run".</para>
        ///
        /// <para><b>Not the screen centre.</b> The player is at the centre, and so is everything
        /// standing next to them, which is exactly the vendor that swallowed the click.</para>
        /// </summary>
        Vector2 NetFireAimPoint() => new Vector2(Screen.width * 0.5f, Screen.height - 2f);

        /// <summary>
        /// Ensure the local player holds a weapon that <see cref="HitAvoidance.CanFire"/> actually
        /// permits at its current skill tier before <see cref="PhaseNetFire"/> pulls the trigger.
        ///
        /// <para><b>Why this exists.</b> Measured 2026-12-11 on a fresh build: <c>SampleScene</c>'s
        /// Player prefab ships with <c>_startingWeaponDef = minigun</c> (<c>weaponLevel = 4</c>,
        /// <c>ammoType = p5</c>), while a fresh Level 1 Littlepip starts at skill tier 0 with
        /// <c>StartingLoadout</c> weapon <c>r32</c> (<c>weaponLevel = 0</c>, <c>ammoType = p32</c>
        /// × 16). <c>RangedWeaponController.CheckAvail()</c> legitimately refuses <c>minigun</c>
        /// (<c>gap = 4 &gt; 2</c>) on both the local player and the host's simulated peer body, so
        /// <c>fire/peer-saw-shot</c> stayed red with 0 rounds fired despite <c>FireHeld = true</c>
        /// arriving 306 times.</para>
        /// </summary>
        void EnsureNetFireWeapon()
        {
            _netFireWeaponIsAuto = true;
            if (_player == null) return;

            PlayerWeaponLoadout loadout = _player.GetComponent<PlayerWeaponLoadout>()
                ?? _player.GetComponentInChildren<PlayerWeaponLoadout>();
            if (loadout == null) return;

            IWeaponStats def = loadout.Current?.State?.Def;
            int ownerTier = loadout.WeaponStatSource != null && def != null
                ? loadout.WeaponStatSource.OwnerWeaponSkillLevel(def.skillLevel)
                : HitAvoidance.UnknownOwnerSkillLevel;

            if (def == null || def.IsUnarmed || !HitAvoidance.CanFire(def.weaponLevel, ownerTier))
            {
                WeaponDefinition starter = Resources.Load<WeaponDefinition>("Weapons/r32");
                if (starter != null)
                {
                    string prev = def != null ? $"{def.weaponId} (lvl {def.weaponLevel}, tier {ownerTier})" : "none";
                    loadout.Equip(starter);
                    def = loadout.Current?.State?.Def;
                    Debug.Log($"[Scenario] netcheck fire: swapped {prev} -> '{starter.weaponId}' " +
                              $"(lvl {starter.weaponLevel}) so CheckAvail permits firing");
                }
            }

            if (def != null) _netFireWeaponIsAuto = def.IsAuto;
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
            Key[] keys = phase == PhaseHold ? _holdKeys : NoKeys;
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
                              "snapOther,snapSelf,peerX,peerY,peerShots,peerFire,peerProjectiles," +
                              // Schema 3. The smoothness / sync-accuracy / visual-invariant
                              // columns, appended rather than replacing anything so one reader
                              // handles every netcheck CSV ever written - the header is the
                              // contract, and `net_csv_schema` says which columns a file has.
                              "reconcileErrPx,reconcileSnaps,facingLocal,facingPeer," +
                              "animFrames,wpnOffPx,bytesOutBps,bytesInBps,snapJitterMs," +
                              // Schema 4. WHY the gate was shut, one column per cause, plus the one
                              // blocker that never closes it. See NetCsvSchema for the measurement
                              // that made a single `control` bit insufficient.
                              "scriptLock,modalBlocked,pipOpen");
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
                      .Append(_netPeerProjectiles[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      // Two decimals, unlike peerX/peerY's round-trip "R". These are measurements
                      // of sub-pixel error and of rates, not coordinates a walk is derived from:
                      // "R" on a reconcile error prints 15 meaningless digits of float noise, and
                      // a fixed format here cannot hide a walk because no assertion measures
                      // displacement from these columns.
                      .Append(_netReconcileErrPx[i].ToString("F2", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netReconcileSnaps[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netFacingLocal[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netFacingPeer[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netAnimFrames[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netWeaponOffPx[i].ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netBytesOutBps[i].ToString("F0", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netBytesInBps[i].ToString("F0", CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netSnapJitterMs[i].ToString("F2", CultureInfo.InvariantCulture)).Append(',')
                      // 0/1 like control/paused above, and for the same reason: these are read from
                      // the local player and the local device, which either exist or do not, so a row
                      // with no player reads as "nothing was blocking" rather than "unknown".
                      .Append(_netScriptLock[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netModalBlocked[i].ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(_netPipOpen[i].ToString(CultureInfo.InvariantCulture)).AppendLine();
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
                int keys = 0, control = 0, paused = 0, scriptLock = 0, modal = 0, pipOpen = 0;
                for (int i = 0; i < _frame; i++)
                {
                    if (Mathf.Abs(_inputX[i]) > 0.01f) keys++;
                    if (_netControl[i] > 0) control++;
                    if (_netPaused[i] > 0) paused++;
                    if (_netScriptLock[i] > 0) scriptLock++;
                    if (_netModalBlocked[i] > 0) modal++;
                    if (_netPipOpen[i] > 0) pipOpen++;
                }
                lines.Add($"input rows         : {keys}/{_frame} with a key, " +
                          $"{control} in control, {paused} world-paused");
                // The split, and the count of presses the harness made to clear it. "338 rows shut"
                // and "338 rows shut, 0 dismissed" are different runs: the first says the game held
                // the player, the second says the harness never found the key that releases it.
                lines.Add($"blocked by         : {scriptLock} row(s) cutscene lock, " +
                          $"{modal} row(s) modal popup, {pipOpen} row(s) PipBuck on screen " +
                          $"({_pipClosePresses} Tab press(es) to close it)");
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
        /// <summary>
        /// Read where the camera is and how big its view is, once per netcheck frame.
        ///
        /// <para><b>Why this exists at all.</b> Play-test #13 lost the client's entire game view for
        /// 250 frames — the room became a strip along the top of the screen — while every counter in
        /// the artifact stayed healthy. Nothing published the camera, so the only evidence was the
        /// video, and a pixel shift measured in a 640x360 capture cannot separate "the camera left the
        /// player" from "the camera zoomed out": one is a follow defect, the other a mode defect, and
        /// they live in different branches of <see cref="CameraFollow"/>.</para>
        ///
        /// <para>Two numbers separate them. The distance from the camera to the player says whether it
        /// is still following; the orthographic range says whether the framing changed at all. Both are
        /// maxima over the MEASURED window (phase 13 and later), not over boot: the player spawns after
        /// the camera exists, so phases 10-12 can legitimately report 8 units while the world is being
        /// assembled. The run of 2026-12-11 07:39 was red only because its maximum was at frame 320
        /// (phase 11) on the host and frame 23 (phase 10) on the client — both before the first steady
        /// row. Scoping the readback to the same phases the checker judges removes that false red
        /// without weakening the gate on the Phase-15 drop this readback was added to catch.</para>
        /// </summary>
        void SampleCamera()
        {
            if (_camera == null || _player == null) return;
            if (_netPhase < PhaseNetEnemies) return;

            Vector3 camPos = _camera.transform.position;
            Vector3 playerPos = _player.transform.position;

            // Teleport detection, before the distance is charged to the follow. The boot spawn and a
            // room change move the body further in one frame than any walk can, and `CameraFollow`
            // needs ~5/s to close that gap — so the catch-up is excluded from the maximum by opening
            // a settle window, and the camera is judged on how it follows a body it can actually
            // track. See the field comment for the measured false red this removes.
            bool teleported = !_camHasLastPos ||
                              (playerPos - _camLastPlayerPos).sqrMagnitude >
                              CamTeleportUnits * CamTeleportUnits;
            _camLastPlayerPos = playerPos;
            _camHasLastPos = true;
            if (teleported)
            {
                _camSettleUntil = UnityEngine.Time.unscaledTime + CamSettleSeconds;
            }

            float dx = camPos.x - playerPos.x;
            float dy = camPos.y - playerPos.y;
            float dist = Mathf.Sqrt(dx * dx + dy * dy);

            // The maximum is the run's worst STEADY distance. A camera that never catches up still
            // reports its distance once the window closes, so the gate keeps its teeth.
            if (UnityEngine.Time.unscaledTime >= _camSettleUntil && dist > _camMaxDist)
            {
                _camMaxDist = dist;
                _camMaxDistFrame = _frame;
            }

            // Orthographic on purpose: this is a 2D game and every camera in it is ortho. On a
            // perspective camera this property would still return a number, and it would mean
            // nothing — so the value is only ever read beside `static=`, which says which branch of
            // the driver produced the framing.
            float ortho = _camera.orthographicSize;
            if (_camMinOrtho < 0f || ortho < _camMinOrtho) _camMinOrtho = ortho;
            if (ortho > _camMaxOrtho) _camMaxOrtho = ortho;

            if (CameraFollow.StaticRoomCamera) _camStaticSeen = true;

            // Which transform the driver is ACTUALLY following — the one datum a pixel shift cannot
            // recover. Read once: a target that changes mid-run is its own event, and this name is
            // meant to say what it was for the bulk of the run.
            if (_camTargetName == null)
            {
                CameraFollow follow = _camera.GetComponent<CameraFollow>();
                if (follow == null)
                {
                    _camTargetName = "(no CameraFollow on the camera)";
                    _camFollowsPlayer = 0;
                }
                else if (follow.target == null)
                {
                    _camTargetName = "(no target)";
                    _camFollowsPlayer = 0;
                }
                else
                {
                    _camFollowsPlayer = follow.target == _player.transform ? 1 : 0;
                    _camTargetName = _camFollowsPlayer == 1
                        ? follow.target.name + " [the player]"
                        : follow.target.name + " [NOT the player]";
                }
            }

            // Published to the status sidecar's writer. Static for the same reason `NetCsvSchema` is:
            // the sidecar is dumped at teardown, from a component that may outlive this harness
            // instance, so an instance field would be unreachable at the moment it is needed. Written
            // on every sample rather than once at the end, so the value the dump sees is the last one
            // the run actually measured and not a number remembered from an earlier phase.
            CameraMaxDistance = _camMaxDist;
            CameraMaxDistanceFrame = _camMaxDistFrame;
            CameraOrthoMin = _camMinOrtho;
            CameraOrthoMax = _camMaxOrtho;
            CameraStaticSeen = _camStaticSeen;
            CameraFollowsPlayer = _camFollowsPlayer;
        }

        /// <summary>
        /// Names the owner of a closed input gate. The CSV already carries `scriptLock` per frame, but
        /// it cannot say whether a runner is still waiting for a key, whether the harness's key ever
        /// reached the probe, or whether the lock is stale after its runner went away. Those are three
        /// different fixes, and the run of 2026-12-11 07:39 had all three hidden behind one `control=0`.
        /// Called from the netcheck tick only, so a perf run pays no polling cost.
        /// </summary>
        void SampleScriptGate()
        {
            ScriptSystem scripts = ScriptSystem.Current;
            if (scripts != null)
            {
                _scriptLockHolders = scripts.ControlLockHolders;
                _scriptActionLatched = scripts.InputActionLatched ? 1 : 0;
                _scriptAdvanceLatched = scripts.InputAdvanceLatched ? 1 : 0;
            }

            if (_player != null && !_player.ScriptControlEnabled)
            {
                _scriptLockFrames = _scriptLockFrames < 0 ? 1 : _scriptLockFrames + 1;
            }

            ScriptLockHolders = _scriptLockHolders;
            ScriptLockFrames = _scriptLockFrames;
            ScriptActionLatched = _scriptActionLatched;
            ScriptAdvanceLatched = _scriptAdvanceLatched;
        }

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
            // The three flags that decide whether the numbers above are comparable to another run's.
            // Greppable `key = value` for the same reason as `record_frames`: a reader looking for
            // "was this a perf run" must not have to parse a sentence. `net_csv_schema` is here so a
            // stale artifact identifies itself rather than being read as a newer one.
            lines.Add($"net_csv_schema = {NetCsvSchema}");
            lines.Add($"perf_mode = {(PerfModeRequested ? 1 : 0)}" +
                      $"   (targetFrameRate={Application.targetFrameRate} " +
                      $"vSync={QualitySettings.vSyncCount})");
            lines.Add($"visual_debug = {(VisualDebugRequested ? 1 : 0)}");
            // Where the fire step pointed the cursor. A shot that never happened is either "the
            // click was refused" or "the click meant something else", and an aim point over an
            // interactable within reach is the second one - `HandleAttackStart` interacts instead.
            lines.Add("fire_aim = " + (_netAimSet
                ? $"{_netAimScreen.x:0},{_netAimScreen.y:0}   (screen {Screen.width}x{Screen.height})"
                : "(not aimed — the fire step never armed)"));
            lines.Add($"steady_state_frame = {(_netSteadyNotified ? _netEnemiesFrame : -1)}");
            // The camera, in prose for a human. The machine-readable half of these six numbers is in
            // the status sidecar (`camera.*`), written by PfeNetCheck from the same statics - one
            // writer per key, so the two artifacts cannot disagree about what the camera did.
            lines.Add($"camera                     : target={_camTargetName ?? "(never sampled — no camera or no player)"}" +
                      $"  maxDist={Fmt2(_camMaxDist)}  ortho={Fmt3(_camMinOrtho)}..{Fmt3(_camMaxOrtho)}" +
                      $"  static={(_camStaticSeen ? 1 : 0)}");
            // One line, four answers. `holders=0` with `lockFrames>0` is a stale lock; `action=0`
            // with `holders>0` is a key that never reached the probe; both are actionable from the
            // verdict alone. Numeric keys are in the sidecar for the checker.
            lines.Add($"script gate                : holders={_scriptLockHolders}" +
                      $"  lockFrames={_scriptLockFrames}" +
                      $"  actionLatched={_scriptActionLatched}" +
                      $"  advanceLatched={_scriptAdvanceLatched}");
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
                   // The third blocker, and the one no other operand can show: the PipBuck leaves
                   // ControlActive open and only freezes the world, so "paused=1" alone cannot say
                   // whether a device is on screen or S.A.T.S. has the world.
                   $"PipOpen={(PipOpenNow() ? 1 : 0)} " +
                   $"Sim={_player.SimulationAttached} " +
                   // The device itself, and the one operand no player flag can report: a disabled
                   // keyboard accepts QueueStateEvent and discards it, so every gate above reads
                   // open while the key never arrives. Measured 2026-12-11: two runs of one build
                   // failed exactly this way and the verdict could only say "the walk itself never
                   // happened" about a key that had been sent 21,642 times.
                   $"Keyboard={KeyboardToken()}";
        }

        /// <summary>
        /// The injected device's state, for <see cref="GateText"/>: <c>null</c> when there is no
        /// keyboard at all, <c>off</c> when it exists but is disabled (the focus-loss case), and
        /// <c>on</c> when it can actually receive a queued state.
        /// </summary>
        static string KeyboardToken()
        {
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null) return "null";
            return keyboard.enabled ? "on" : "off";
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
            // The PipBuck, for the one thing only its own state can decide: whether pressing Tab
            // closes the device or opens it. Resolved from the container because it is a plain class
            // registered as a singleton, not a MonoBehaviour that could be found in the scene - and
            // only in a netcheck run, because that is the only mode that presses keys at all.
            if (_pipBuck == null && _netCheck)
            {
                if (_scope == null) _scope = Object.FindFirstObjectByType<GameLifetimeScope>();
                if (_scope != null && _scope.Container != null)
                {
                    if (_scope.Container.TryResolve(out PipBuckManager pip))
                    {
                        _pipBuck = pip;
                        // Once, and it is the only evidence that the dismissal has anything to
                        // dismiss: a device that was never resolved never logs a close, and the run
                        // would read exactly like one where it was never opened.
                        Debug.Log("[Scenario] netcheck resolved the PipBuck at frame " + _frame +
                                  ", so an interface left on screen can be closed");
                    }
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
