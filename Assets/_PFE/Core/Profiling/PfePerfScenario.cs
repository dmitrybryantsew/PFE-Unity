// Performance scenario driver: deterministic gameplay workload for PfeFrameSeriesRecorder.
//
// WHY THIS EXISTS
// PfeFrameSeriesRecorder captures per-frame CPU/GPU timings, GC allocations, render counters, view
// markers, and per-tickable sim costs — but on its own it only sits in whatever state the game boots
// into. Meanwhile PfeScenarioTest owns the 2,400-line LAN netcheck phase machine and its 70 wiring
// lints. Keeping the single-player gameplay perf driver here gives performance testing a clean,
// condition-gated phase machine without coupling it to multiplayer replication logic.
//
// HOW IT WORKS (condition-gated, never blind frame sleeps)
//   20 wait-world  : waits until GameManager.IsInitialized(), LandMap.currentRoom != null,
//                    SimLoop.TickableCount > 0, and PlayerController is spawned.
//   21 enter-room  : optional `room X Y` console teleport into a target room before warmup.
//   22 warmup      : settles N frames, then calls PfeFrameSeriesRecorder.NotifySteadyStateStart()
//                    so TickableCostTable and summary percentiles exclude boot/load spikes.
//   23 idle        : standing still — measures steady-state render + sim baseline.
//   24 move        : holds movement key via virtual Keyboard — measures locomotion, fog reveal,
//                    camera follow, and visibility culling; records displacement in game pixels.
//   25 fire        : holds Attack via virtual Mouse (<Mouse>/leftButton) — measures combat/weapon
//                    and projectile paths.
//   26 transition  : optional second `room X2 Y2` teleport — isolates room-load hitches
//                    (`room.init.visuals`) in their own phase window.
//   27 done        : verdict recorded, PfeFrameSeriesRecorder flushed, process quits cleanly.
//   28 failed      : precondition failed, recorded with `fail_reason` (never thrown away).
//
// WINDOWED VS HEADLESS
// FrameTimingManager reports gpuFrameTime = 0 in -batchmode (measured twice in this repo), and
// -nographics skips rendering altogether. Run-PerfCheck.ps1 therefore launches windowed by default
// for real gameplay profiling, and reserves -Headless for pure sim-CPU measurements.
//
// OUTPUT (into -pfe-perf-dir, or persistentDataPath/ProfilerCaptures/perf)
//   perf_status_<tag>_<stamp>.txt   machine-readable key = value sidecar read by perfcheck.py
//   frames_<tag>_<stamp>.csv/.txt   written by companion PfeFrameSeriesRecorder

using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PFE.Core.Scripting;
using PFE.Entities.Player;
using PFE.Systems.Map;
using PFE.Systems.Map.Streaming;
// `using System;` is deliberately omitted: bare `Object` refers to UnityEngine.Object throughout
// this folder, and importing System triggers CS0104 ambiguity.
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;
using VContainer;

namespace PFE.Core.Profiling
{
    public sealed class PfePerfScenario : MonoBehaviour
    {
        // ── Command line ─────────────────────────────────────────────────────────────

        const string EnableArg = "-pfe-perf";
        const string TagArg = "-pfe-perf-tag";
        const string DirArg = "-pfe-perf-dir";
        const string EnterCmdArg = "-pfe-perf-cmd";
        const string RoomXArg = "-pfe-perf-room-x";
        const string RoomYArg = "-pfe-perf-room-y";
        const string Room2XArg = "-pfe-perf-room2-x";
        const string Room2YArg = "-pfe-perf-room2-y";
        const string MoveDirArg = "-pfe-perf-move";
        const string BootSecondsArg = "-pfe-perf-boot-seconds";
        const string WarmupFramesArg = "-pfe-perf-warmup-frames";
        const string IdleFramesArg = "-pfe-perf-idle-frames";
        const string MoveFramesArg = "-pfe-perf-move-frames";
        const string FireFramesArg = "-pfe-perf-fire-frames";
        const string TransitionFramesArg = "-pfe-perf-transition-frames";
        // Tick budgets. A negative value means "not specified" and the matching -frames arg governs,
        // which is what keeps `-pfe-perf-warmup-ticks 0` meaningful: zero ticks is a real request (a
        // run that captures the room-entry burst from tick 0), while "absent" must not collapse into
        // it. See PhaseElapsed.
        const string WarmupTicksArg = "-pfe-perf-warmup-ticks";
        const string IdleTicksArg = "-pfe-perf-idle-ticks";
        const string MoveTicksArg = "-pfe-perf-move-ticks";
        const string FireTicksArg = "-pfe-perf-fire-ticks";
        const string TransitionTicksArg = "-pfe-perf-transition-ticks";
        // Quiet-population switch: freeze enemy AI for the whole run. See ApplyEnemyFreeze.
        const string FreezeAiArg = "-pfe-perf-freeze-ai";
        const string TotalSecondsArg = "-pfe-perf-total-seconds";
        // Opt-in review recording (0 fps = off; coroutine never starts, zero overhead when off).
        const string RecordFpsArg = "-pfe-perf-record-fps";
        const string RecordWidthArg = "-pfe-perf-record-width";
        const string RecordHeightArg = "-pfe-perf-record-height";
        // Opt-in vsync. Default is OFF: see ApplyPacing().
        const string VSyncArg = "-pfe-perf-vsync";
        // Provenance. The orchestrator knows the tree state; a player cannot run git, and a build
        // directory has no .git next to it. Passing it in is the only honest source.
        const string GitRevArg = "-pfe-perf-git-rev";
        const string GitDirtyArg = "-pfe-perf-git-dirty";

        const float DefaultBootSeconds = 90f;
        const float DefaultTotalSeconds = 180f;
        const int DefaultWarmupFrames = 120;
        const int DefaultIdleFrames = 300;
        const int DefaultMoveFrames = 300;
        const int DefaultFireFrames = 180;
        const int DefaultTransitionFrames = 120;
        const int MaxStepFrames = 10000;
        const int MaxStepTicks = 100000;
        const int RoomSettleMinFrames = 5;

        /// <summary>Sentinel for "no tick budget given": the matching <c>-frames</c> arg governs.</summary>
        const int NoTickBudget = -1;

        /// <summary>
        /// Frames-per-tick ceiling used to bound a tick-paced phase. The canonical sim rate is 30 Hz
        /// (<c>SimClock</c>), so a 300 fps build renders 10 frames per tick and a 600 fps build 20;
        /// past that a phase is frame-capped and marked truncated rather than allowed to run past the
        /// recorder's preallocated arrays.
        /// </summary>
        const int FramesPerTickCeiling = 20;
        const int DefaultRecordWidth = 640;
        const int DefaultRecordHeight = 360;
        const int MaxRecordFrames = 900;
        const float RecordStrideBase = 60f;

        // ── Phase numbering (schema 1) ───────────────────────────────────────────────
        // Numbered 20..28 so perf CSVs are unambiguously distinguishable from PfeScenarioTest's
        // move/shots phases (0..2) and netcheck phases (10..18) by the phase column alone.
        public const int PhaseSchema = 1;
        public const int PhasePerfWaitWorld = 20;
        public const int PhasePerfEnterRoom = 21;
        public const int PhasePerfWarmup = 22;
        public const int PhasePerfIdle = 23;
        public const int PhasePerfMove = 24;
        public const int PhasePerfFire = 25;
        public const int PhasePerfTransition = 26;
        public const int PhasePerfDone = 27;
        public const int PhasePerfFailed = 28;

        // Step ids — deliberately distinct from phase numbers so inserting a phase never shifts ids.
        const int PerfStepIdle = 1;
        const int PerfStepMove = 2;
        const int PerfStepFire = 3;
        const int PerfStepTransition = 4;

        /// <summary>One perf suite step: CLI name, id, and phase number.</summary>
        readonly struct PerfStepDef
        {
            public readonly string Name;
            public readonly int Id;
            public readonly int Phase;
            public PerfStepDef(string name, int id, int phase) { Name = name; Id = id; Phase = phase; }
        }

        /// <summary>
        /// Single source of truth for the perf suite vocabulary. Cross-checked against
        /// <c>tools/perfcheck/Run-PerfCheck.ps1</c> and <c>tools/perfcheck/perfcheck.py</c> by
        /// <c>PfePerfCheckHarnessLintTests</c>.
        /// </summary>
        static readonly PerfStepDef[] PerfStepTable =
        {
            new PerfStepDef("idle", PerfStepIdle, PhasePerfIdle),
            new PerfStepDef("move", PerfStepMove, PhasePerfMove),
            new PerfStepDef("fire", PerfStepFire, PhasePerfFire),
            new PerfStepDef("transition", PerfStepTransition, PhasePerfTransition),
        };

        // ── Live state published to PfeFrameSeriesRecorder ───────────────────────────

        static PfePerfScenario _instance;

        public static bool IsActive => _instance != null && !_instance._finished;
        public static int CurrentPhase => _instance != null ? _instance._phase : 0;
        public static string CurrentPhaseName => _instance != null ? PhaseName(_instance._phase) : "";
        public static string CurrentRoomId => _instance != null ? _instance._currentRoomId : "";
        public static Vector2 CurrentPlayerPos => _instance != null ? _instance._currentPlayerPos : Vector2.zero;

        // ── Instance state ───────────────────────────────────────────────────────────

        string _tag;
        string _dir;
        string _enterCmd;
        string _suiteRaw;
        string _suiteError;
        string _moveName;
        Key[] _holdKeys;

        int _roomX, _roomY;
        int _room2X, _room2Y;
        float _bootSeconds;
        float _totalSeconds;
        int _warmupFrames;
        int _idleFrames;
        int _moveFrames;
        int _fireFrames;
        int _transitionFrames;
        // Per-phase tick budgets; NoTickBudget means "frame-counted". See PhaseElapsed.
        int _warmupTicks = NoTickBudget;
        int _idleTicks = NoTickBudget;
        int _moveTicks = NoTickBudget;
        int _fireTicks = NoTickBudget;
        int _transitionTicks = NoTickBudget;
        bool _freezeAi;
        int _maxWatchdogUpdates;

        // Indexed by phase number (20..28); sized to the highest phase + 1.
        readonly int[] _phaseTicksSeen = new int[PhasePerfFailed + 1];
        readonly int[] _phaseFramesSeen = new int[PhasePerfFailed + 1];
        readonly int[] _phaseTickBudget = new int[PhasePerfFailed + 1];
        readonly int[] _phaseFrameBudget = new int[PhasePerfFailed + 1];
        readonly List<int> _truncatedPhases = new List<int>();
        int _phaseStartTick;

        readonly List<int> _steps = new List<int>();
        int _stepIndex = -1;

        int _phase = PhasePerfWaitWorld;
        int _phaseFrames;
        int _totalFrames;
        int _updates;
        int _exceptions;
        string _lastException = "(none)";
        string _failReason = "none";
        bool _finished;

        bool _clockStarted;
        float _startTime;
        float _phaseStartTime;
        float _bootMeasuredSeconds = -1f;
        readonly System.Diagnostics.Stopwatch _wall = new System.Diagnostics.Stopwatch();

        GameLifetimeScope _scope;
        GameManager _gameManager;
        LandMap _landMap;
        SimLoop _simLoop;
        PlayerController _player;

        bool _roomTeleportRequested;
        string _roomBeforeEnter = "";
        int _enterSettledFrames;
        bool _transitionTeleportRequested;
        bool _keysHeld;
        bool _mouseHeld;
        Keyboard _virtualKeyboard;
        Mouse _virtualMouse;
        bool _moveSampled;
        Vector3 _moveStartPos;
        float _movePeakPx;
        float _moveEndPx;

        // ── Review recording (opt-in; 0 fps = off) ──────────────────────────────────
        int _recordFps;
        int _recordStride = 1;
        int _recordW = DefaultRecordWidth;
        int _recordH = DefaultRecordHeight;
        int _recordCount;
        int _recordErrors;
        bool _recordPending;
        int _recordPendingFrame;
        int _recordPendingPhase;
        RenderTexture _recordRt;
        Texture2D _recordTex;
        string _recordDir;
        readonly List<string> _recordManifest = new List<string>();

        string _roomStart = "(none)";
        string _roomAfterEnter = "(none)";
        string _roomEnd = "(none)";
        string _roomSize = "(unknown)";
        string _currentRoomId = "";
        Vector2 _currentPlayerPos;
        string _gitRev = "";
        int _gitDirty;

        static readonly Key[] NoKeys = new Key[0];
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ── Entry hook ───────────────────────────────────────────────────────────────

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Hook()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            if (!HasArg(args, EnableArg)) return;

            var go = new GameObject("[PfePerfScenario]");
            Object.DontDestroyOnLoad(go);
            var scenario = go.AddComponent<PfePerfScenario>();
            scenario.Configure(args);
        }

        /// <summary>
        /// Upper bound on frames this perf run can record, used by
        /// <see cref="PfeFrameSeriesRecorder"/> to preallocate its per-frame arrays without
        /// ever reallocating mid-run or truncating the final phases.
        /// </summary>
        public static int EstimateMaxFrames(string[] args)
        {
            int warmup = Mathf.Clamp(IntArg(args, WarmupFramesArg, DefaultWarmupFrames), 0, MaxStepFrames);
            int idle = Mathf.Clamp(IntArg(args, IdleFramesArg, DefaultIdleFrames), 1, MaxStepFrames);
            int move = Mathf.Clamp(IntArg(args, MoveFramesArg, DefaultMoveFrames), 1, MaxStepFrames);
            int fire = Mathf.Clamp(IntArg(args, FireFramesArg, DefaultFireFrames), 1, MaxStepFrames);
            int transition = Mathf.Clamp(IntArg(args, TransitionFramesArg, DefaultTransitionFrames), 1, MaxStepFrames);
            float totalSec = Mathf.Clamp(FloatArg(args, TotalSecondsArg, DefaultTotalSeconds), 10f, 1800f);

            // A tick-paced phase consumes an unbounded number of FRAMES — the same 540 ticks is 18 s
            // at 30 fps and 5.4 s at 100 fps, i.e. 5400 frames at 300 fps. The recorder preallocates
            // from this number and never grows, so the tick path has to contribute its own bound or
            // the last phase would be silently truncated. FramesPerTickCeiling is the same ceiling
            // PhaseElapsed enforces per phase.
            int tickTotal = 0;
            int tick;
            if ((tick = IntArg(args, WarmupTicksArg, NoTickBudget)) >= 0) tickTotal += Mathf.Clamp(tick, 0, MaxStepTicks);
            if ((tick = IntArg(args, IdleTicksArg, NoTickBudget)) >= 0) tickTotal += Mathf.Clamp(tick, 0, MaxStepTicks);
            if ((tick = IntArg(args, MoveTicksArg, NoTickBudget)) >= 0) tickTotal += Mathf.Clamp(tick, 0, MaxStepTicks);
            if ((tick = IntArg(args, FireTicksArg, NoTickBudget)) >= 0) tickTotal += Mathf.Clamp(tick, 0, MaxStepTicks);
            if ((tick = IntArg(args, TransitionTicksArg, NoTickBudget)) >= 0) tickTotal += Mathf.Clamp(tick, 0, MaxStepTicks);
            int tickBound = tickTotal > 0 ? tickTotal * FramesPerTickCeiling + 2400 : 0;

            int scripted = warmup + idle + move + fire + transition + 2400;
            int timeBound = Mathf.CeilToInt(totalSec * 120f) + 600;
            return Mathf.Clamp(Mathf.Max(Mathf.Max(scripted, tickBound), timeBound), 1000, 30000);
        }

        void Configure(string[] args)
        {
            _instance = this;
            _suiteRaw = StringArg(args, EnableArg, "idle,move,fire");
            _tag = Sanitize(StringArg(args, TagArg, "perf"));
            _dir = StringArg(args, DirArg, null);
            _enterCmd = StringArg(args, EnterCmdArg, null);
            _gitRev = StringArg(args, GitRevArg, "");
            _gitDirty = IntArg(args, GitDirtyArg, 0);

            _roomX = IntArg(args, RoomXArg, int.MinValue);
            _roomY = IntArg(args, RoomYArg, int.MinValue);
            _room2X = IntArg(args, Room2XArg, int.MinValue);
            _room2Y = IntArg(args, Room2YArg, int.MinValue);

            _moveName = StringArg(args, MoveDirArg, "right").ToLowerInvariant();
            _holdKeys = KeysFor(_moveName);

            _bootSeconds = Mathf.Clamp(FloatArg(args, BootSecondsArg, DefaultBootSeconds), 5f, 600f);
            _totalSeconds = Mathf.Clamp(FloatArg(args, TotalSecondsArg, DefaultTotalSeconds), 10f, 1800f);
            _warmupFrames = Mathf.Clamp(IntArg(args, WarmupFramesArg, DefaultWarmupFrames), 0, MaxStepFrames);
            _idleFrames = Mathf.Clamp(IntArg(args, IdleFramesArg, DefaultIdleFrames), 1, MaxStepFrames);
            _moveFrames = Mathf.Clamp(IntArg(args, MoveFramesArg, DefaultMoveFrames), 1, MaxStepFrames);
            _fireFrames = Mathf.Clamp(IntArg(args, FireFramesArg, DefaultFireFrames), 1, MaxStepFrames);
            _transitionFrames = Mathf.Clamp(IntArg(args, TransitionFramesArg, DefaultTransitionFrames), 1, MaxStepFrames);

            // NoTickBudget (-1) when absent, so an explicit 0 survives as "zero ticks".
            _warmupTicks = ClampTickBudget(IntArg(args, WarmupTicksArg, NoTickBudget));
            _idleTicks = ClampTickBudget(IntArg(args, IdleTicksArg, NoTickBudget));
            _moveTicks = ClampTickBudget(IntArg(args, MoveTicksArg, NoTickBudget));
            _fireTicks = ClampTickBudget(IntArg(args, FireTicksArg, NoTickBudget));
            _transitionTicks = ClampTickBudget(IntArg(args, TransitionTicksArg, NoTickBudget));

            _freezeAi = HasArg(args, FreezeAiArg);

            _recordFps = Mathf.Clamp(IntArg(args, RecordFpsArg, 0), 0, 60);
            _recordW = Mathf.Clamp(IntArg(args, RecordWidthArg, DefaultRecordWidth), 160, 1920);
            _recordH = Mathf.Clamp(IntArg(args, RecordHeightArg, DefaultRecordHeight), 90, 1080);
            if (_recordFps > 0)
            {
                _recordStride = Mathf.Max(1, Mathf.RoundToInt(RecordStrideBase / _recordFps));
            }

            ParseSuite(_suiteRaw);

            // Hard upper bound on updates so a broken clock or repeated throw cannot wedge the process.
            _maxWatchdogUpdates = EstimateMaxFrames(args) + 300;

            // Keep injected keyboard/mouse events alive even if the windowed player launches unfocused.
            if (InputSystem.settings != null)
            {
                InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }

            AudioListener.volume = 0f;
            AudioListener.pause = true;

            ApplyPacing(HasArg(args, VSyncArg));
            ApplyEnemyFreeze();

            if (_recordFps > 0 && !Application.isBatchMode)
            {
                StartCoroutine(RecordLoop());
            }

            _wall.Start();
            Debug.Log($"[PerfScenario] start tag={_tag} suite={_suiteRaw} cmd={(_enterCmd ?? "(none)")} " +
                      $"room=({_roomX},{_roomY}) room2=({_room2X},{_room2Y}) warmup={_warmupFrames} " +
                      $"idle={_idleFrames} move={_moveFrames}({_moveName}) fire={_fireFrames} " +
                      $"transition={_transitionFrames} recordFps={_recordFps}({_recordW}x{_recordH}) " +
                      $"isDebugBuild={Debug.isDebugBuild} batchmode={Application.isBatchMode} " +
                      $"screen={Screen.width}x{Screen.height}");
            Debug.Log($"[PerfScenario] pacing_mode={PacingMode()} " +
                      $"tick_budgets warmup={TickBudgetText(_warmupTicks)} idle={TickBudgetText(_idleTicks)} " +
                      $"move={TickBudgetText(_moveTicks)} fire={TickBudgetText(_fireTicks)} " +
                      $"transition={TickBudgetText(_transitionTicks)} freezeAI={_freezeAi}");
            Debug.Log($"[PerfScenario] pacing quality={QualitySettings.names[QualitySettings.GetQualityLevel()]} " +
                      $"vsync={QualitySettings.vSyncCount} targetFrameRate={Application.targetFrameRate} " +
                      $"refresh={Screen.currentResolution.refreshRateRatio.value:F0}Hz " +
                      $"gpu={SystemInfo.graphicsDeviceName} api={SystemInfo.graphicsDeviceType}");
        }

        /// <summary>
        /// Puts the player in an unthrottled state so the frame columns describe the build rather than
        /// the display.
        ///
        /// <para><b>Why this is the default.</b> A standalone player does not use the Editor's quality
        /// level: <c>m_PerPlatformDefaultQuality.Standalone = 5</c> selects the last level, which in
        /// this project has <c>vSyncCount: 1</c>. Both 2026-12-08 perfcheck runs therefore ran
        /// vsync-capped at 60 Hz while the harness reported "wallFrame_ms p50 17.56, fps 59" as if it
        /// were a measurement. Worse, the present wait for the vblank is charged to
        /// <c>ftGpu_ms</c>, so moving 4 ms of work off the main thread made the GPU column appear to
        /// regress by the same amount. Nothing in the artifacts said "throttled" — hence the scalar.</para>
        ///
        /// <para><c>Application.targetFrameRate = -1</c> is set in both modes: the perf driver must
        /// never inherit FishNet's <c>FrameRate</c> (default 500) or any other cap, because a frame
        /// budget is exactly what is being measured.</para>
        /// </summary>
        static void ApplyPacing(bool keepVSync)
        {
            if (!keepVSync) QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
        }

        /// <summary>
        /// Freezes enemy AI for the whole run when <c>-pfe-perf-freeze-ai</c> is given, so a
        /// steady-state A/B measures traversal and rendering instead of a faction shootout.
        ///
        /// <para><b>Why this is the oracle's own switch and not an invention.</b> <c>EnemyActivity</c>
        /// is AS3's <c>World.w.enemyAct</c>, flipped by the console verb <c>enemy</c>
        /// (<c>Consol.as:478-486</c>). The freeze sits inside <c>control()</c>, so a frozen enemy still
        /// falls, slides, animates and draws — only the decision half stops: no target acquisition, no
        /// state branch, no shots. That is exactly the "quiet population" workload, and using it keeps
        /// parity because the shipped game can reach the same state from the console.</para>
        ///
        /// <para><b>Re-asserted every frame.</b> <c>EnemyActivity.Reset()</c> runs from the world build
        /// and a room teleport rebuilds the world, so a one-shot write at configure time is undone by
        /// the very <c>rr profile</c> command this harness runs. One static int write per frame is
        /// free against a multi-millisecond frame, and it makes the freeze survive the teleport without
        /// the scenario having to know when the world is rebuilt.</para>
        /// </summary>
        void ApplyEnemyFreeze()
        {
            if (!_freezeAi) return;
            if (PFE.Systems.Campaign.EnemyActivity.Value == PFE.Systems.Campaign.EnemyActivity.Frozen) return;
            PFE.Systems.Campaign.EnemyActivity.Set(PFE.Systems.Campaign.EnemyActivity.Frozen);
        }

        // ── Phase pacing ─────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>ticks</c>, <c>frames</c>, or <c>mixed</c> — published so <c>perfcheck.py</c> can refuse an
        /// A/B whose two runs paced their phases differently. A tick-paced window and a frame-counted
        /// one cover different amounts of game time at any frame rate but 30 fps, so diffing them is
        /// two measurements of different workloads.
        /// </summary>
        string PacingMode()
        {
            int tickPaced = 0, framePaced = 0;
            CountPacing(_warmupTicks, ref tickPaced, ref framePaced);
            CountPacing(_idleTicks, ref tickPaced, ref framePaced);
            CountPacing(_moveTicks, ref tickPaced, ref framePaced);
            CountPacing(_fireTicks, ref tickPaced, ref framePaced);
            CountPacing(_transitionTicks, ref tickPaced, ref framePaced);
            if (tickPaced > 0 && framePaced > 0) return "mixed";
            return tickPaced > 0 ? "ticks" : "frames";
        }

        static void CountPacing(int budget, ref int tickPaced, ref int framePaced)
        {
            if (budget >= 0) tickPaced++;
            else framePaced++;
        }

        static string TickBudgetText(int budget)
        {
            return budget >= 0 ? budget.ToString(Inv) : "off";
        }

        /// <summary>
        /// Current sim tick, or 0 before the loop resolves. Only ever compared against a tick captured
        /// from the same source, so a transient 0 at boot cannot fabricate elapsed ticks.
        /// </summary>
        int CurrentTick => _simLoop != null ? _simLoop.TickIndex : 0;

        int TickBudgetFor(int phase)
        {
            switch (phase)
            {
                case PhasePerfWarmup: return _warmupTicks;
                case PhasePerfIdle: return _idleTicks;
                case PhasePerfMove: return _moveTicks;
                case PhasePerfFire: return _fireTicks;
                case PhasePerfTransition: return _transitionTicks;
                default: return NoTickBudget;
            }
        }

        int FrameBudgetFor(int phase)
        {
            switch (phase)
            {
                case PhasePerfWarmup: return _warmupFrames;
                case PhasePerfIdle: return _idleFrames;
                case PhasePerfMove: return _moveFrames;
                case PhasePerfFire: return _fireFrames;
                case PhasePerfTransition: return _transitionFrames;
                default: return 0;
            }
        }

        /// <summary>
        /// Has this phase covered its budget? A phase with a tick budget advances on
        /// <b>simulation ticks</b>, which is the whole point: 540 ticks is 18 s of game time whether
        /// the build renders 30 fps or 500 fps, so the same slice of the same firefight lands in the
        /// same phase on both runs. Frame counting cannot do that — at 290 fps the old 780-frame
        /// window was 3.2 s, and a small FPS change moved which second of the turret-vs-merc shootout
        /// each phase saw, which is what produced false <c>batches</c>/<c>setPassCalls</c> deltas on an
        /// identical 2402-renderer room.
        ///
        /// <para><b>The frame ceiling is not optional.</b> A tick-paced phase's frame count is
        /// unbounded in principle, and <see cref="PfeFrameSeriesRecorder"/> preallocates its per-frame
        /// arrays and never grows them. <see cref="FramesPerTickCeiling"/> bounds it at 20 frames per
        /// budgeted tick (a 600 fps build at the canonical 30 Hz); a phase that reaches the ceiling is
        /// recorded in <c>phase_truncated</c> rather than silently accepted, because a truncated window
        /// is not the window the run claims.</para>
        /// </summary>
        bool PhaseElapsed(int phase)
        {
            int tickBudget = TickBudgetFor(phase);
            if (tickBudget < 0) return _phaseFrames >= FrameBudgetFor(phase);

            int frameCeiling = FrameCeilingFor(phase, tickBudget);
            if (CurrentTick - _phaseStartTick >= tickBudget) return true;
            if (_phaseFrames >= frameCeiling)
            {
                if (!_truncatedPhases.Contains(phase)) _truncatedPhases.Add(phase);
                return true;
            }
            return false;
        }

        static int FrameCeilingFor(int phase, int tickBudget)
        {
            if (tickBudget <= 0) return RoomSettleMinFrames;
            return Mathf.Clamp(tickBudget * FramesPerTickCeiling, RoomSettleMinFrames, MaxStepFrames);
        }

        // ── Per-frame ────────────────────────────────────────────────────────────────

        void Update()
        {
            if (_finished) return;

            // HARD WATCHDOG: incremented OUTSIDE every try block so repeated exceptions cannot
            // prevent Finish() and process exit.
            _updates++;
            if (_updates > _maxWatchdogUpdates)
            {
                Fail("watchdog", $"exceeded {_maxWatchdogUpdates} updates in phase {PhaseName(_phase)}");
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
                    Debug.LogError($"[PerfScenario] tick threw (frame {_totalFrames}): {_lastException}");
                }
            }
        }

        void OnDestroy()
        {
            ReleaseInputs();
            if (!_finished) Finish();
            ReleaseRecordResources();
            RemoveVirtualDevices();
            if (_instance == this) _instance = null;
        }

        void Tick()
        {
            if (!_clockStarted)
            {
                _clockStarted = true;
                _startTime = UnityEngine.Time.unscaledTime;
                _phaseStartTime = _startTime;

                if (_suiteError != null)
                {
                    Fail("suite", _suiteError);
                    Finish();
                    return;
                }
            }

            ResolveWorldObjects();
            SamplePlayerAndRoom();
            ApplyEnemyFreeze();

            float elapsed = UnityEngine.Time.unscaledTime - _startTime;
            if (_phase != PhasePerfDone && _phase != PhasePerfFailed && elapsed > _totalSeconds)
            {
                Fail("budget", $"run exceeded {_totalSeconds:0.#}s in phase {PhaseName(_phase)}");
            }
            else if (_phase != PhasePerfDone && _phase != PhasePerfFailed)
            {
                AdvancePhase();
            }

            _totalFrames++;
            _phaseFrames++;

            if (_phase == PhasePerfDone || _phase == PhasePerfFailed)
            {
                Finish();
            }
        }

        void AdvancePhase()
        {
            float waited = UnityEngine.Time.unscaledTime - _phaseStartTime;

            switch (_phase)
            {
                case PhasePerfWaitWorld:
                    // Same three-part readiness predicate as GameLoopPerfTests plus
                    // RoomTransitionManager.Instance so MapBridge.WaitForInitialization has
                    // finished InitializeRoom, SpawnPlayer, and console LandMap wiring.
                    bool worldReady = _gameManager != null
                        && _gameManager.IsInitialized()
                        && _landMap != null
                        && _landMap.currentRoom != null
                        && _simLoop != null
                        && _simLoop.TickableCount > 0
                        && _player != null
                        && RoomTransitionManager.Instance != null;

                    if (worldReady)
                    {
                        _bootMeasuredSeconds = waited;
                        _roomStart = FormatRoom(_landMap.currentRoom);
                        _roomSize = FormatRoomSize(_landMap.currentRoom);
                        Enter(HasEnterCommand() || HasTargetRoom() ? PhasePerfEnterRoom : PhasePerfWarmup);
                    }
                    else if (waited > _bootSeconds)
                    {
                        Fail("boot", $"world not ready after {waited:0.0}s " +
                                     $"(gm={_gameManager != null} init={(_gameManager != null && _gameManager.IsInitialized())} " +
                                     $"room={(_landMap != null && _landMap.currentRoom != null)} " +
                                     $"tickables={(_simLoop != null ? _simLoop.TickableCount : -1)} " +
                                     $"player={_player != null} rtm={RoomTransitionManager.Instance != null})");
                    }
                    break;

                case PhasePerfEnterRoom:
                    if (HasEnterCommand())
                    {
                        if (!_roomTeleportRequested)
                        {
                            _roomBeforeEnter = _landMap != null && _landMap.currentRoom != null
                                ? _landMap.currentRoom.id
                                : "";
                            _enterSettledFrames = 0;
                            string reply = ExecuteConsole(_enterCmd);
                            _roomTeleportRequested = true;
                            Debug.Log($"[PerfScenario] enter cmd '{_enterCmd}': {reply}");
                            if (string.IsNullOrEmpty(reply) ||
                                reply.StartsWith("Error:", System.StringComparison.OrdinalIgnoreCase) ||
                                reply.StartsWith("Unknown", System.StringComparison.OrdinalIgnoreCase) ||
                                reply.StartsWith("(no console", System.StringComparison.OrdinalIgnoreCase) ||
                                reply.StartsWith("(command threw", System.StringComparison.OrdinalIgnoreCase))
                            {
                                Fail("enter-room", $"command '{_enterCmd}' failed: {reply}");
                                break;
                            }
                        }

                        RoomInstance liveRoom = _landMap != null ? _landMap.currentRoom : null;
                        bool roomChanged = liveRoom != null &&
                            !string.Equals(liveRoom.id, _roomBeforeEnter, System.StringComparison.Ordinal);
                        if (roomChanged) _enterSettledFrames++;

                        if (_enterSettledFrames >= RoomSettleMinFrames)
                        {
                            _roomAfterEnter = FormatRoom(liveRoom);
                            _roomSize = FormatRoomSize(liveRoom);
                            Enter(PhasePerfWarmup);
                        }
                        else if (waited > 60f)
                        {
                            Fail("enter-room", $"command '{_enterCmd}' did not enter a new room after {waited:0.0}s " +
                                               $"(before={_roomBeforeEnter}, now={(liveRoom != null ? liveRoom.id : "null")})");
                        }
                    }
                    else
                    {
                        if (!_roomTeleportRequested)
                        {
                            string reply = ExecuteConsole($"room {_roomX} {_roomY}");
                            _roomTeleportRequested = true;
                            Debug.Log("[PerfScenario] room teleport: " + reply);
                            if (reply == null ||
                                reply.IndexOf("Teleported to room", System.StringComparison.Ordinal) < 0)
                            {
                                Fail("enter-room", "room command did not teleport: " + reply);
                                break;
                            }
                        }

                        if (_phaseFrames >= RoomSettleMinFrames && _landMap != null && _landMap.currentRoom != null)
                        {
                            _roomAfterEnter = FormatRoom(_landMap.currentRoom);
                            _roomSize = FormatRoomSize(_landMap.currentRoom);
                            Enter(PhasePerfWarmup);
                        }
                        else if (waited > 30f)
                        {
                            Fail("enter-room", $"room ({_roomX},{_roomY}) did not settle after {waited:0.0}s");
                        }
                    }
                    break;

                case PhasePerfWarmup:
                    if (PhaseElapsed(PhasePerfWarmup))
                    {
                        // Reset per-tickable totals and mark the steady-state boundary AFTER boot,
                        // room teleport, and warmup settle so percentiles and tickable rankings
                        // measure steady-state gameplay rather than startup noise.
                        PfeFrameSeriesRecorder.NotifySteadyStateStart();
                        NextStep();
                    }
                    break;

                case PhasePerfIdle:
                    if (PhaseElapsed(PhasePerfIdle))
                    {
                        NextStep();
                    }
                    break;

                case PhasePerfMove:
                    if (!_moveSampled)
                    {
                        if (_player == null)
                        {
                            Fail("move", "player missing at move phase entry");
                            break;
                        }
                        _moveSampled = true;
                        _moveStartPos = _player.transform.position;
                        _movePeakPx = 0f;
                        _moveEndPx = 0f;
                        InjectKeys(_holdKeys);
                        _keysHeld = true;
                    }
                    else if (_keysHeld)
                    {
                        // Re-assert on our dedicated virtual Keyboard so OS HID polling never
                        // drops the held movement state in windowed mode.
                        InjectKeys(_holdKeys);
                    }

                    if (_player != null)
                    {
                        float px = Vector2.Distance(
                            WorldCoordinates.UnityToPixel(_player.transform.position),
                            WorldCoordinates.UnityToPixel(_moveStartPos));
                        _moveEndPx = px;
                        if (px > _movePeakPx) _movePeakPx = px;

                        if (_phaseFrames == 5)
                        {
                            Camera cam = Camera.main;
                            Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
                            Vector2 moveIn = _player.InputService != null ? _player.InputService.CurrentMoveInput : Vector2.zero;
                            Debug.Log($"[PerfScenario] move diag: playerPos={_player.transform.position} camPos={camPos} " +
                                      $"control={_player.ControlActive} moveInput={moveIn} " +
                                      $"vkAdded={(_virtualKeyboard != null && _virtualKeyboard.added)}");
                        }
                    }

                    if (PhaseElapsed(PhasePerfMove))
                    {
                        NextStep();
                    }
                    break;

                case PhasePerfFire:
                    if (!_mouseHeld)
                    {
                        // Attack is bound to <Mouse>/leftButton in InputReader — never Key.Enter.
                        InjectAttack(true);
                        _mouseHeld = true;
                    }

                    if (PhaseElapsed(PhasePerfFire))
                    {
                        NextStep();
                    }
                    break;

                case PhasePerfTransition:
                    if (!_transitionTeleportRequested)
                    {
                        string reply = ExecuteConsole($"room {_room2X} {_room2Y}");
                        _transitionTeleportRequested = true;
                        Debug.Log("[PerfScenario] transition teleport: " + reply);
                        if (reply == null ||
                            reply.IndexOf("Teleported to room", System.StringComparison.Ordinal) < 0)
                        {
                            Fail("transition", "transition room command did not teleport: " + reply);
                            break;
                        }
                    }

                    if (PhaseElapsed(PhasePerfTransition))
                    {
                        NextStep();
                    }
                    break;
            }
        }

        void Enter(int nextPhase)
        {
            // Close the outgoing phase's window BEFORE moving. Recorded rather than recomputed at
            // write time because the status sidecar has to say what each phase actually covered, and
            // that is the one thing a reader cannot recover from the CSV afterwards: a phase that hit
            // its frame ceiling instead of its tick budget looks identical in the rows.
            ClosePhaseWindow();

            Debug.Log($"[PerfScenario] phase {PhaseName(_phase)} ({_phase}) -> " +
                      $"{PhaseName(nextPhase)} ({nextPhase}) at frame {_totalFrames} tick {CurrentTick}" +
                      (_phase >= PhasePerfWaitWorld && _phase <= PhasePerfFailed
                          ? $" (ran {_phaseTicksSeen[_phase]} tick(s), {_phaseFramesSeen[_phase]} frame(s))"
                          : ""));
            _phase = nextPhase;
            _phaseFrames = 0;
            _phaseStartTime = UnityEngine.Time.unscaledTime;
            _phaseStartTick = CurrentTick;

            if (nextPhase != PhasePerfMove)
            {
                _moveSampled = false;
                if (_keysHeld)
                {
                    InjectKeys(NoKeys);
                    _keysHeld = false;
                }
            }

            if (nextPhase != PhasePerfFire && _mouseHeld)
            {
                InjectAttack(false);
                _mouseHeld = false;
            }
        }

        /// <summary>
        /// Freeze the current phase's window: how many ticks and frames it actually covered, and what
        /// budget it was given. Idempotent enough to call from both <see cref="Enter"/> and
        /// <see cref="Fail"/> — the failed phase's window matters as much as a completed one, because
        /// "how far did it get" is the only diagnostic a budget failure carries.
        /// </summary>
        void ClosePhaseWindow()
        {
            if (_phase < PhasePerfWaitWorld || _phase > PhasePerfFailed) return;
            _phaseTicksSeen[_phase] = CurrentTick - _phaseStartTick;
            _phaseFramesSeen[_phase] = _phaseFrames;
            _phaseTickBudget[_phase] = TickBudgetFor(_phase);
            _phaseFrameBudget[_phase] = FrameBudgetFor(_phase);
        }

        void NextStep()
        {
            _stepIndex++;
            if (_stepIndex >= _steps.Count)
            {
                Enter(PhasePerfDone);
                return;
            }

            int phase = StepPhase(_steps[_stepIndex]);
            if (phase < 0)
            {
                Fail("suite", "unknown step id " + _steps[_stepIndex].ToString(Inv));
                return;
            }
            Enter(phase);
        }

        void Fail(string step, string detail)
        {
            _failReason = step + ": " + detail;
            Debug.LogError("[PerfScenario] FAILED at " + _failReason);
            ReleaseInputs();
            ClosePhaseWindow();
            _phase = PhasePerfFailed;
            _phaseFrames = 0;
            _phaseStartTime = UnityEngine.Time.unscaledTime;
            _phaseStartTick = CurrentTick;
        }

        // ── Suite parsing ────────────────────────────────────────────────────────────

        void ParseSuite(string suite)
        {
            _steps.Clear();
            if (string.IsNullOrWhiteSpace(suite))
            {
                _suiteError = "empty suite (known: " + StepVocabulary() + ", all)";
                return;
            }

            string[] tokens = suite.Split(',');
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i].Trim().ToLowerInvariant();
                if (token.Length == 0) continue;

                if (token == "all")
                {
                    for (int s = 0; s < PerfStepTable.Length; s++) AddStep(PerfStepTable[s].Id);
                }
                else if (TryStepId(token, out int id))
                {
                    AddStep(id);
                }
                else if (_suiteError == null)
                {
                    _suiteError = "unknown suite step '" + token + "' (known: " + StepVocabulary() + ", all)";
                }
            }

            if (_suiteError == null && _steps.Count == 0)
            {
                _suiteError = "no steps resolved from '" + suite + "'";
            }

            if (_suiteError == null && _steps.Contains(PerfStepTransition) && !HasSecondRoom())
            {
                _suiteError = "step 'transition' requires -pfe-perf-room2-x and -pfe-perf-room2-y";
            }
        }

        void AddStep(int id)
        {
            if (!_steps.Contains(id)) _steps.Add(id);
        }

        static bool TryStepId(string name, out int id)
        {
            for (int i = 0; i < PerfStepTable.Length; i++)
            {
                if (PerfStepTable[i].Name == name) { id = PerfStepTable[i].Id; return true; }
            }
            id = 0;
            return false;
        }

        static int StepPhase(int id)
        {
            for (int i = 0; i < PerfStepTable.Length; i++)
            {
                if (PerfStepTable[i].Id == id) return PerfStepTable[i].Phase;
            }
            return -1;
        }

        static string StepVocabulary()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < PerfStepTable.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(PerfStepTable[i].Name);
            }
            return sb.ToString();
        }

        public static string PhaseName(int phase)
        {
            switch (phase)
            {
                case PhasePerfWaitWorld: return "wait-world";
                case PhasePerfEnterRoom: return "enter-room";
                case PhasePerfWarmup: return "warmup";
                case PhasePerfIdle: return "idle";
                case PhasePerfMove: return "move";
                case PhasePerfFire: return "fire";
                case PhasePerfTransition: return "transition";
                case PhasePerfDone: return "done";
                case PhasePerfFailed: return "failed";
                default: return "phase-" + phase.ToString(Inv);
            }
        }

        bool HasEnterCommand() => !string.IsNullOrWhiteSpace(_enterCmd);
        bool HasTargetRoom() => _roomX != int.MinValue && _roomY != int.MinValue;
        bool HasSecondRoom() => _room2X != int.MinValue && _room2Y != int.MinValue;

        // ── Scene, console, and device input helpers ─────────────────────────────────

        void ResolveWorldObjects()
        {
            if (_player == null) _player = Object.FindFirstObjectByType<PlayerController>();

            if (_scope == null) _scope = Object.FindFirstObjectByType<GameLifetimeScope>();
            if (_scope != null && _scope.Container != null)
            {
                // Type-inferred TryResolve(out T): VContainer's generic TryResolve is an extension
                // method and explicit TryResolve<T>(...) fails CS0308 against the non-generic member.
                if (_gameManager == null && _scope.Container.TryResolve(out GameManager gm)) _gameManager = gm;
                if (_landMap == null && _scope.Container.TryResolve(out LandMap lm)) _landMap = lm;
                if (_simLoop == null && _scope.Container.TryResolve(out SimLoop sl)) _simLoop = sl;
            }

            // Refresh LandMap live every frame: land transitions (e.g. `rr profile mane`) replace
            // the active LandMap instance, so a cached reference would point at the old land.
            if (_gameManager != null)
            {
                LandMap liveMap = _gameManager.GetLandMap();
                if (liveMap != null) _landMap = liveMap;
            }
        }

        void SamplePlayerAndRoom()
        {
            if (_player != null)
            {
                Vector3 p = _player.transform.position;
                _currentPlayerPos = new Vector2(p.x, p.y);
            }
            if (_landMap != null && _landMap.currentRoom != null)
            {
                _currentRoomId = FormatRoom(_landMap.currentRoom);
                _roomSize = FormatRoomSize(_landMap.currentRoom);
            }
        }

        static string FormatRoom(RoomInstance room)
        {
            if (room == null) return "(none)";
            return string.IsNullOrEmpty(room.templateId) ? room.id : room.id + ":" + room.templateId;
        }

        static string FormatRoomSize(RoomInstance room)
        {
            if (room == null) return "(unknown)";
            return room.width.ToString(Inv) + "x" + room.height.ToString(Inv);
        }

        string ExecuteConsole(string command)
        {
            var console = DeveloperConsoleController.Instance;
            if (console == null) console = Object.FindFirstObjectByType<DeveloperConsoleController>();
            if (console == null) return "(no console in this process)";

            // When booting from MainMenu (-pfe-autostart), DeveloperConsoleController.EnsureRuntimeInstance
            // creates a DontDestroyOnLoad console before SampleScene's GameLifetimeScope exists, leaving
            // its VContainer resolver null (so ModLoader/rr commands and LandMap never bind). Re-bind it
            // against the live scene scope before executing.
            if (_scope != null && _scope.Container != null)
            {
                if (_scope.Container.TryResolve(out DeveloperConsoleService svc) && svc != null)
                {
                    console.Construct(svc, _scope.Container);
                }
                else if (console.Service != null)
                {
                    console.Construct(console.Service, _scope.Container);
                }
            }

            try
            {
                return console.ExecuteInput(command) ?? string.Empty;
            }
            catch (System.Exception e)
            {
                return "(command threw: " + e.GetType().Name + ": " + e.Message + ")";
            }
        }

        void InjectKeys(Key[] keys)
        {
            // Dedicated virtual Keyboard prevents real Windows HID polling from wiping queued
            // state events on the next frame in windowed mode.
            if (_virtualKeyboard == null || !_virtualKeyboard.added)
            {
                _virtualKeyboard = InputSystem.AddDevice<Keyboard>("PfePerfVirtualKeyboard");
            }
            if (_virtualKeyboard == null)
            {
                Debug.LogWarning("[PerfScenario] AddDevice<Keyboard> failed.");
                return;
            }
            InputSystem.QueueStateEvent(_virtualKeyboard, new KeyboardState(keys));
        }

        void InjectAttack(bool pressed)
        {
            if (_virtualMouse == null || !_virtualMouse.added)
            {
                _virtualMouse = InputSystem.AddDevice<Mouse>("PfePerfVirtualMouse");
            }
            if (_virtualMouse == null)
            {
                Debug.LogWarning("[PerfScenario] AddDevice<Mouse> failed.");
                return;
            }
            var state = new MouseState().WithButton(MouseButton.Left, pressed);
            InputSystem.QueueStateEvent(_virtualMouse, state);
        }

        void ReleaseInputs()
        {
            if (_keysHeld)
            {
                InjectKeys(NoKeys);
                _keysHeld = false;
            }
            if (_mouseHeld)
            {
                InjectAttack(false);
                _mouseHeld = false;
            }
        }

        void RemoveVirtualDevices()
        {
            if (_virtualKeyboard != null)
            {
                if (_virtualKeyboard.added) InputSystem.RemoveDevice(_virtualKeyboard);
                _virtualKeyboard = null;
            }
            if (_virtualMouse != null)
            {
                if (_virtualMouse.added) InputSystem.RemoveDevice(_virtualMouse);
                _virtualMouse = null;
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
                default: return new[] { Key.D };
            }
        }

        // ── Review recording (opt-in; coroutine only started when _recordFps > 0) ────

        IEnumerator RecordLoop()
        {
            var eof = new WaitForEndOfFrame();
            while (!_finished)
            {
                yield return eof;
                if (_finished) yield break;

                // Read one frame AFTER capture so the GPU has finished populating _recordRt.
                if (_recordPending) WriteRecordFrame();

                // Record from enter-room / warmup onward through the gameplay phases; skip
                // wait-world boot screens and done/failed teardown.
                if (_phase < PhasePerfEnterRoom || _phase >= PhasePerfDone) continue;
                if (_totalFrames % _recordStride != 0) continue;
                if (_recordCount >= MaxRecordFrames) yield break;

                CaptureRecordFrame();
            }
        }

        void CaptureRecordFrame()
        {
            try
            {
                if (_recordRt == null)
                {
                    _recordRt = new RenderTexture(_recordW, _recordH, 24, RenderTextureFormat.ARGB32);
                    _recordRt.name = "PfePerfRecord";
                    _recordTex = new Texture2D(_recordW, _recordH, TextureFormat.RGBA32, false);
                    _recordDir = Path.Combine(OutputDirectory(), "frames");
                    Directory.CreateDirectory(_recordDir);
                    Debug.Log($"[PerfScenario] recording {_recordW}x{_recordH} at {_recordFps} fps " +
                              $"(stride {_recordStride}) into {_recordDir}");
                }

                ScreenCapture.CaptureScreenshotIntoRenderTexture(_recordRt);
                _recordPending = true;
                _recordPendingFrame = _totalFrames;
                _recordPendingPhase = _phase;
            }
            catch (System.Exception e)
            {
                if (_recordErrors++ < 3)
                {
                    Debug.LogError($"[PerfScenario] record capture failed ({_recordErrors}): {e.Message}");
                }
            }
        }

        void WriteRecordFrame()
        {
            _recordPending = false;
            if (_recordRt == null || _recordTex == null || string.IsNullOrEmpty(_recordDir)) return;
            try
            {
                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = _recordRt;
                _recordTex.ReadPixels(new Rect(0, 0, _recordW, _recordH), 0, 0);
                RenderTexture.active = previous;

                // ScreenCapture.CaptureScreenshotIntoRenderTexture writes the backbuffer top-down
                // into the RenderTexture on D3D11/D3D12/Vulkan/Metal (graphicsUVStartsAtTop), so
                // ReadPixels returns an upside-down image unless flipped.
                if (SystemInfo.graphicsUVStartsAtTop)
                {
                    FlipTextureVertically(_recordTex);
                }

                string name = $"frame_{_recordCount:D6}.png";
                File.WriteAllBytes(Path.Combine(_recordDir, name), _recordTex.EncodeToPNG());
                _recordManifest.Add($"{name},{_recordPendingFrame},{_recordPendingPhase},{PhaseName(_recordPendingPhase)}");
                _recordCount++;
            }
            catch (System.Exception e)
            {
                if (_recordErrors++ < 3)
                {
                    Debug.LogError($"[PerfScenario] record write failed ({_recordErrors}): {e.Message}");
                }
            }
        }

        static void FlipTextureVertically(Texture2D tex)
        {
            int w = tex.width;
            int h = tex.height;
            Color32[] pixels = tex.GetPixels32();
            int half = h / 2;
            for (int y = 0; y < half; y++)
            {
                int topRow = y * w;
                int botRow = (h - 1 - y) * w;
                for (int x = 0; x < w; x++)
                {
                    Color32 tmp = pixels[topRow + x];
                    pixels[topRow + x] = pixels[botRow + x];
                    pixels[botRow + x] = tmp;
                }
            }
            tex.SetPixels32(pixels);
        }

        void WriteRecordManifest()
        {
            if (string.IsNullOrEmpty(_recordDir)) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("file,frame,phase,phaseName");
                for (int i = 0; i < _recordManifest.Count; i++) sb.AppendLine(_recordManifest[i]);
                File.WriteAllText(Path.Combine(_recordDir, "frames.txt"), sb.ToString());
            }
            catch (System.Exception e)
            {
                Debug.LogError("[PerfScenario] record manifest failed: " + e.Message);
            }
        }

        void ReleaseRecordResources()
        {
            if (_recordRt != null)
            {
                _recordRt.Release();
                Object.Destroy(_recordRt);
                _recordRt = null;
            }
            if (_recordTex != null)
            {
                Object.Destroy(_recordTex);
                _recordTex = null;
            }
        }

        // ── Finish & sidecar ─────────────────────────────────────────────────────────

        void Finish()
        {
            if (_finished) return;
            _finished = true;
            _wall.Stop();
            ReleaseInputs();
            if (_recordPending) WriteRecordFrame();
            WriteRecordManifest();
            ReleaseRecordResources();
            RemoveVirtualDevices();

            _roomEnd = _landMap != null && _landMap.currentRoom != null
                ? FormatRoom(_landMap.currentRoom)
                : _currentRoomId;

            // Flush the companion frame-series recorder FIRST so both artifacts are guaranteed on
            // disk before Application.Quit() tears down the runtime.
            PfeFrameSeriesRecorder.FlushNow();

            string dir = OutputDirectory();
            string stamp = System.DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", Inv);
            string statusPath = Path.Combine(dir, "perf_status_" + _tag + "_" + stamp + ".txt");

            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(statusPath, BuildStatus());
                Debug.Log("[PerfScenario] status written: " + statusPath);
            }
            catch (System.Exception e)
            {
                Debug.LogError("[PerfScenario] status write failed: " + e.Message);
            }

            Application.Quit();

            var guard = new GameObject("[PfePerfQuitGuard]");
            Object.DontDestroyOnLoad(guard);
            var watchdog = guard.AddComponent<HardExitWatchdog>();
            watchdog.Arm(1.5f, 0);
        }

        string BuildStatus()
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine("# PFE perfcheck status — written by PfePerfScenario. key = value, no prose.");
            sb.AppendLine("schema = 1");
            sb.AppendLine("phase_schema = " + PhaseSchema.ToString(Inv));
            sb.AppendLine("tag = " + _tag);
            sb.AppendLine("suite = " + ResolvedSuiteCsv());
            sb.AppendLine("enter_cmd = " + (string.IsNullOrWhiteSpace(_enterCmd) ? "(none)" : _enterCmd));
            sb.AppendLine("final_phase = " + _phase.ToString(Inv));
            sb.AppendLine("final_phase_name = " + PhaseName(_phase));
            sb.AppendLine("fail_reason = " + _failReason);
            sb.AppendLine("debug_build = " + (Debug.isDebugBuild ? "1" : "0"));
            sb.AppendLine("batchmode = " + (Application.isBatchMode ? "1" : "0"));
            sb.AppendLine("screen_width = " + Screen.width.ToString(Inv));
            sb.AppendLine("screen_height = " + Screen.height.ToString(Inv));
            // Pacing block. `unthrottled` is the one bit a reader needs: 0 means every timing column in
            // this run describes the display, not the build.
            int qualityLevel = QualitySettings.GetQualityLevel();
            sb.AppendLine("quality_level = " + qualityLevel.ToString(Inv));
            sb.AppendLine("quality_name = " + QualitySettings.names[qualityLevel]);
            sb.AppendLine("vsync_count = " + QualitySettings.vSyncCount.ToString(Inv));
            sb.AppendLine("target_frame_rate = " + Application.targetFrameRate.ToString(Inv));
            sb.AppendLine("refresh_rate_hz = " + Screen.currentResolution.refreshRateRatio.value.ToString("F2", Inv));
            sb.AppendLine("graphics_device = " + SystemInfo.graphicsDeviceName);
            sb.AppendLine("graphics_api = " + SystemInfo.graphicsDeviceType);
            sb.AppendLine("unthrottled = " +
                          (QualitySettings.vSyncCount == 0 && Application.targetFrameRate <= 0 ? "1" : "0"));

            // Pacing of the PHASE WINDOWS, which is a different question from the frame limiter above.
            // `frames` means each phase counted render frames, so the same phase covered less game time
            // the faster the build ran; `ticks` means it counted sim ticks, so every run covers the
            // same slice of game time. perfcheck.py refuses an A/B that mixes the two.
            sb.AppendLine("pacing_mode = " + PacingMode());
            sb.AppendLine("tick_rate_hz = " +
                          (_simLoop != null ? _simLoop.Metrics.TicksPerSecond.ToString(Inv) : "0"));
            AppendPhaseWindow(sb, PhasePerfWarmup, "warmup");
            AppendPhaseWindow(sb, PhasePerfIdle, "idle");
            AppendPhaseWindow(sb, PhasePerfMove, "move");
            AppendPhaseWindow(sb, PhasePerfFire, "fire");
            AppendPhaseWindow(sb, PhasePerfTransition, "transition");
            // A phase that advanced on its frame ceiling rather than its tick budget did NOT cover the
            // window the run claims. Named, never silent.
            sb.AppendLine("phase_truncated = " + TruncatedCsv());
            sb.AppendLine("freeze_ai = " + (_freezeAi ? "1" : "0"));
            sb.AppendLine("enemy_activity = " + PFE.Systems.Campaign.EnemyActivity.Value.ToString(Inv));
            sb.AppendLine("scene = " + SceneManager.GetActiveScene().name);
            sb.AppendLine("room_start = " + _roomStart);
            sb.AppendLine("room_after_enter = " + _roomAfterEnter);
            sb.AppendLine("room_end = " + _roomEnd);
            sb.AppendLine("room_size = " + _roomSize);
            sb.AppendLine("boot_seconds = " + _bootMeasuredSeconds.ToString("F3", Inv));
            sb.AppendLine("wall_seconds = " + _wall.Elapsed.TotalSeconds.ToString("F3", Inv));
            sb.AppendLine("total_frames = " + _totalFrames.ToString(Inv));
            sb.AppendLine("updates = " + _updates.ToString(Inv));
            sb.AppendLine("exceptions = " + _exceptions.ToString(Inv));
            sb.AppendLine("last_exception = " + _lastException);
            sb.AppendLine("move_dir = " + _moveName);
            sb.AppendLine("move_peak_px = " + _movePeakPx.ToString("F2", Inv));
            sb.AppendLine("move_end_px = " + _moveEndPx.ToString("F2", Inv));
            sb.AppendLine("record_fps = " + _recordFps.ToString(Inv));
            sb.AppendLine("record_frames = " + _recordCount.ToString(Inv));
            sb.AppendLine("record_errors = " + _recordErrors.ToString(Inv));
            sb.AppendLine("unity_version = " + Application.unityVersion);
            sb.AppendLine("machine = " + System.Environment.MachineName);
            sb.AppendLine("build = " + BuildStamp());
            // Provenance, supplied by Run-PerfCheck.ps1. Empty means the run was launched by hand, and
            // the checker says so rather than assuming the tree matched.
            sb.AppendLine("git_rev = " + _gitRev);
            sb.AppendLine("git_dirty = " + _gitDirty.ToString(Inv));
            return sb.ToString();
        }

        /// <summary>
        /// One phase's window: what it was budgeted, and what it actually covered.
        /// </summary>
        /// <remarks>
        /// Both halves are needed and neither is derivable from the other. <c>phase_ticks_*</c> is the
        /// comparable quantity across builds — a tick-paced idle phase is 180 ticks whether the build
        /// renders 30 fps or 500 — while <c>phase_frames_*</c> is what the recorder rows contain. A run
        /// whose two numbers disagree with its budget is a truncated or a frame-paced phase, and
        /// <c>phase_truncated</c> says which.
        /// </remarks>
        void AppendPhaseWindow(StringBuilder sb, int phase, string name)
        {
            sb.AppendLine("phase_ticks_" + name + " = " + _phaseTicksSeen[phase].ToString(Inv));
            sb.AppendLine("phase_frames_" + name + " = " + _phaseFramesSeen[phase].ToString(Inv));
            sb.AppendLine("tick_budget_" + name + " = " + TickBudgetText(_phaseTickBudget[phase]));
            sb.AppendLine("frame_budget_" + name + " = " + _phaseFrameBudget[phase].ToString(Inv));
        }

        string TruncatedCsv()
        {
            if (_truncatedPhases.Count == 0) return "none";
            var sb = new StringBuilder();
            for (int i = 0; i < _truncatedPhases.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(PhaseName(_truncatedPhases[i]));
            }
            return sb.ToString();
        }

        string ResolvedSuiteCsv()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _steps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                int id = _steps[i];
                for (int j = 0; j < PerfStepTable.Length; j++)
                {
                    if (PerfStepTable[j].Id == id) { sb.Append(PerfStepTable[j].Name); break; }
                }
            }
            return sb.ToString();
        }

        string OutputDirectory()
        {
            if (!string.IsNullOrEmpty(_dir)) return _dir;
#if UNITY_EDITOR
            return Path.Combine(Application.dataPath, "..", "ProfilerCaptures", "perf");
#else
            return Path.Combine(Application.persistentDataPath, "ProfilerCaptures", "perf");
#endif
        }

        static string BuildStamp()
        {
            string guid = Application.buildGUID;
            if (string.IsNullOrEmpty(guid))
            {
                return string.IsNullOrEmpty(Application.version) ? "editor" : "editor v" + Application.version;
            }
            string shortGuid = guid.Length > 8 ? guid.Substring(0, 8) : guid;
            return "build " + shortGuid + (string.IsNullOrEmpty(Application.version) ? "" : " v" + Application.version);
        }

        // ── Arg parsing ──────────────────────────────────────────────────────────────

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
                if (int.TryParse(args[i + 1], NumberStyles.Integer, Inv, out int v)) return v;
            }
            return fallback;
        }

        static float FloatArg(string[] args, string name, float fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (float.TryParse(args[i + 1], NumberStyles.Float, Inv, out float v)) return v;
            }
            return fallback;
        }

        static string StringArg(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, System.StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return fallback;
        }

        /// <summary>
        /// Clamp a tick budget, preserving <see cref="NoTickBudget"/> as "not specified". A plain
        /// <c>Mathf.Clamp(v, 0, Max)</c> would turn the sentinel into 0 and silently convert every
        /// frame-paced run into a zero-tick one.
        /// </summary>
        static int ClampTickBudget(int value)
        {
            if (value < 0) return NoTickBudget;
            return Mathf.Clamp(value, 0, MaxStepTicks);
        }

        static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "perf";
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            return sb.ToString();
        }
    }
}
