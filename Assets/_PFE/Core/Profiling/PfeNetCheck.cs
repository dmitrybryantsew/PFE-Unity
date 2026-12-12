// Machine arming for the net recorder, and a machine-readable status sidecar for the checker.
//
// WHY THIS EXISTS
// NetForensics is a good recorder with one usability fault: the only way to start it and the only way
// to dump it are two buttons in the F2 overlay's Net tab. That is right for a person diagnosing a
// session by hand, and useless for a test - an automated run cannot click, and a run that starts
// recording "after connect" has already thrown away the handshake it wanted to assert on.
//
// So this file does the two things a harness needs and nothing else:
//
//   1. ARM AT PROCESS START. -pfe-forensics <tag> calls NetForensics.Enable() from
//      AfterSceneLoad, which runs BEFORE SampleScene loads and therefore before the session's first
//      snapshot, room delta or unit record. NetForensics.Enable() also calls Reset(), so this single
//      call is the whole of "start from a clean slate, before anything interesting happens".
//
//   2. DUMP ON A FRAME BUDGET. -pfe-forensics-frames N writes the report N frames later, plus one
//      last dump at OnDestroy. No button, no human, and the file lands in a directory the caller names
//      so host and client dumps cannot collide.
//
// WHY THE STATUS SIDECAR
// The report is built by NetForensics and knows only what the recorder saw. Half of what makes a
// netcheck pass or fail lives in the session's readbacks (projTick, localProj, roomTx, world=) and in
// the runtime (scene loaded, player present, frames elapsed). Those are not the recorder's business,
// so they are written BESIDE the report as a tiny key=value file, from one place, on one clock.
// netcheck.py reads the sidecar and the report; it parses no prose from this file.
//
// WHY IT DOES NOT DEPEND ON PfeScenarioTest
// The phase machine lives in PfeScenarioTest because that class already owns injection, the watchdog
// and the CSV. This class must keep working when no scenario ran at all (`-pfe-forensics` alone is a
// legitimate diagnostic), so it owns its own clock, its own quit and its own output directory.
//
// WHY THE FLAGS ARE NOT -pfe-net-*
// PfeNetCommandLine claims that whole prefix: it returns false for any -pfe-net-* argument it does not
// recognise, and Bootstrap() then disables the network session entirely. Naming these flags
// -pfe-net-forensics therefore made every harness run refuse to start, with the only evidence a
// "[PfeNet] invalid -pfe-net-* arguments" line in the player log. The parser's strictness is worth
// keeping - it is what catches a mistyped -pfe-net-adress - so the harness keeps out of its namespace
// instead. -pfe-forensics* for this recorder, -pfe-scenario-* for the phase machine.
//
//   PFE_Unity.exe -batchmode -logFile <abs> -pfe-autostart \
//     -pfe-net-host | -pfe-net-client -pfe-net-address 127.0.0.1 -pfe-net-port 7770 \
//     -pfe-forensics host -pfe-forensics-frames 900 -pfe-forensics-dir <abs>
//
// tools/netcheck/Run-NetCheck.ps1 writes exactly that line for both sides and runs the checker.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PFE.Core.Scripting;
using PFE.Entities.Player;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PFE.Core.Profiling
{
    public sealed class PfeNetCheck : MonoBehaviour
    {
        // ── Command line ─────────────────────────────────────────────────────────────

        // NOT -pfe-net-*: see the header. That prefix belongs to PfeNetCommandLine, which rejects
        // anything in it that it does not recognise and disables the session.
        const string EnableArg = "-pfe-forensics";
        const string FramesArg = "-pfe-forensics-frames";
        const string DirArg = "-pfe-forensics-dir";
        const string QuitArg = "-pfe-forensics-quit";

        // Provenance. The orchestrator knows the tree state; a player cannot run git, and a build
        // directory has no .git beside it. Passing it in is the only honest source, and it is the
        // same pair the perf harness takes under its own prefix - a netcheck A/B that ignored the
        // tree state would compare two builds and call the difference a regression.
        const string GitRevArg = "-pfe-forensics-git-rev";
        const string GitDirtyArg = "-pfe-forensics-git-dirty";

        const int DefaultFrames = 900;
        const int MaxFrames = 200000;

        // A dump at the frame budget needs the recorder to have run long enough to hold a session.
        // Below this the run is more likely a mis-typed port than a short test.
        const int MinFrames = 30;

        /// <summary>
        /// The frame rate a harness run is pinned to.
        ///
        /// <para>Fast enough that the per-frame work is negligible, slow enough that a frame is a
        /// predictable slice of wall time. The phase timeouts are expressed in seconds and do not
        /// depend on this, but the CSV row count and the frame budget do, and an uncapped headless
        /// player produces a 30k-row CSV for a 20-second run.</para>
        /// </summary>
        public const int HarnessFrameRate = 60;

        // ── State ───────────────────────────────────────────────────────────────────

        string _tag;
        string _dir;
        int _dumpFrame;
        int _frame;
        bool _quitAfterDump;
        bool _dumpedAtBudget;
        bool _armed;
        string _armError;
        int _dumps;
        string _lastDumpPath;
        int _sceneLoads;

        // Provenance, as passed in by the orchestrator. Empty/0 when a run did not supply it, which
        // the checker reports as missing provenance rather than as "clean tree".
        string _gitRev = "";
        int _gitDirty;

        /// <summary>
        /// The panel rows as last seen while a session was publishing them.
        ///
        /// <para><b>Why a copy.</b> <c>PfeReplicationSession.OnDestroy</c> calls
        /// <c>NetReplicationDebugPanel.Release()</c>, which clears the list. Unity gives no order to
        /// <c>OnDestroy</c> across objects, so when the session tears down first, this component's
        /// final dump reads an empty panel and reports "no session published anything" about a run
        /// that was healthy for its whole duration. Caching the last non-empty snapshot makes the
        /// dump independent of that ordering.</para>
        /// </summary>
        readonly List<string> _rowCache = new List<string>();

        /// <summary>
        /// The highest publisher count ever seen.
        ///
        /// <para><b>Why a peak and not the live value.</b> <c>Release()</c> resets
        /// <c>PublisherCount</c> to 0, and the scenario quits long before this component's frame
        /// budget, so the dump that actually lands is the <c>OnDestroy</c> one. Reading the live
        /// static there wrote <c>panel_publishers = 0</c> on every healthy run, and the checker
        /// reads that as "the session never initialised". The peak is the only value that survives
        /// teardown.</para>
        /// </summary>
        int _peakPublishers;

        static PfeNetCheck _instance;

        // ── Entry hook ───────────────────────────────────────────────────────────────

        /// <summary>
        /// AfterSceneLoad, like PfeScenarioTest and PfeReplicationSession, and deliberately in that
        /// order of precedence: this hook arms the recorder and the session's own initialisation then
        /// stamps its role and its SessionStart into an already-live recording. If arming ran later
        /// (Awake of a scene object, say) the recorder would miss the entire bootstrap.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Hook()
        {
            string[] args = Environment.GetCommandLineArgs();
            if (!HasArg(args, EnableArg)) return;

            string tag = StringArg(args, EnableArg, "netcheck");
            var go = new GameObject("[PfeNetCheck]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            var check = go.AddComponent<PfeNetCheck>();
            check.Configure(args, tag);
        }

        void Configure(string[] args, string tag)
        {
            _instance = this;
            _tag = Sanitize(tag);
            _dir = StringArg(args, DirArg, null);
            if (string.IsNullOrEmpty(_dir)) _dir = Application.persistentDataPath;
            _dumpFrame = Mathf.Clamp(IntArg(args, FramesArg, DefaultFrames), MinFrames, MaxFrames);
            _quitAfterDump = HasArg(args, QuitArg);
            _gitRev = StringArg(args, GitRevArg, "");
            _gitDirty = IntArg(args, GitDirtyArg, 0);

            AudioListener.volume = 0f;
            AudioListener.pause = true;

            EnforceFrameRate();

            SceneManager.sceneLoaded += OnSceneLoaded;

            // Armed here rather than in Start: a component added from AfterSceneLoad has its Awake and
            // OnEnable run synchronously inside AddComponent, but Start is deferred to the next frame,
            // and "next frame" is after the session may already have bootstrapped from the same hook.
            Arm();

            Debug.Log($"[NetCheck] armed tag={_tag} dir={_dir} dumpFrame={_dumpFrame} " +
                      $"quit={_quitAfterDump} batchmode={Application.isBatchMode}");
        }

        /// <summary>
        /// Pin the frame rate so that a frame count is a duration.
        /// <para>This has to be re-asserted every frame, not once at boot. <c>NetworkManager</c> writes
        /// <c>Application.targetFrameRate</c> from its own <c>FrameRate</c> field every time a
        /// connection state changes (<c>UpdateFramerate</c>), and that field defaults to
        /// <c>MAXIMUM_FRAMERATE</c> (500); the <c>UNITY_SERVER &amp;&amp; !UNITY_EDITOR</c> clamp that
        /// would lower it is compiled out of a Development player. So a pin applied at
        /// <c>AfterSceneLoad</c> survives right up until the session connects and then silently
        /// reverts, which is exactly when the frame budgets start mattering: at 500 FPS the 12,900
        /// frame dump budget is 25 seconds, not the 215 it was sized for.</para>
        /// <para>A comparison guard rather than a plain assignment, because this runs once a frame and
        /// the setter is not free. Only called from harness paths, so a normal play session is never
        /// affected.</para>
        ///
        /// <para><b>Perf mode does not pin.</b> A 60 Hz pin makes the frame budget a duration, which
        /// is what the phase timeouts want, and it also makes every frame 16.67 ms of idle so that a
        /// 4 ms regression is invisible: the frame cannot finish faster than the pin. A
        /// <c>-pfe-scenario-perf</c> run therefore leaves both knobs at "uncapped" and the whole
        /// point of it is that the numbers it produces are comparable to nothing that was pinned.
        /// The flag is read through <see cref="PfeNetHarnessFlags"/> because it is parsed by the
        /// scenario machine, which runs in this assembly but not in this component's call path.</para>
        /// </summary>
        public static void EnforceFrameRate()
        {
            // -1 is Unity's "no cap from me" (the platform decides), and it is what a Development
            // player boots with. Paired with vSyncCount 0 it is the only honest "unthrottled".
            int wanted = PfeNetHarnessFlags.PerfMode ? -1 : HarnessFrameRate;
            if (QualitySettings.vSyncCount != 0) QualitySettings.vSyncCount = 0;
            if (Application.targetFrameRate != wanted)
            {
                Application.targetFrameRate = wanted;
            }
        }

        void Arm()
        {
            try
            {
                NetForensics.Enable(UnityEngine.Time.unscaledTime);
                _armed = true;
            }
            catch (Exception e)
            {
                _armed = false;
                _armError = e.GetType().Name + ": " + e.Message;
                Debug.LogError("[NetCheck] could not arm NetForensics: " + _armError);
            }
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode) => _sceneLoads++;

        void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;

            // The final dump runs while _instance is still set: RoleLine() reads the row cache through
            // it, so nulling first made the forensics header of a destroy-time dump say "no net session
            // in this process" even though the session had published rows a frame earlier.
            if (_armed && !_dumpedAtBudget) Dump("destroy");

            if (_instance == this) _instance = null;
        }

        // ── Per-frame ────────────────────────────────────────────────────────────────

        void Update()
        {
            // Re-pinned every frame: FishNet overwrites it on connect. See EnforceFrameRate.
            EnforceFrameRate();

            _frame++;

            // Every frame, so the cache is already warm if teardown happens without a budget dump.
            // Only the list of references is copied; the strings themselves are the session's.
            RefreshRows();

            if (!_armed || _dumpedAtBudget || _frame < _dumpFrame) return;

            _dumpedAtBudget = true;
            Dump("budget");

            if (_quitAfterDump) Quit();
        }

        /// <summary>Copy the live rows into the cache whenever they are at least as large as what it holds.</summary>
        void RefreshRows()
        {
            int publishers = NetReplicationDebugPanel.PublisherCount;
            if (publishers > _peakPublishers) _peakPublishers = publishers;

            IReadOnlyList<string> live = NetReplicationDebugPanel.Lines;
            if (live.Count == 0) return;

            // LARGEST wins, and LATEST among equal sizes. `Publish` clears and replaces, so a pump
            // that runs after the session has begun tearing itself down publishes a strictly SHORTER
            // list - and copying it would overwrite a complete set with a partial one. Measured
            // 2026-12-09 on a `-Record -VisualDebug` run: the client's final pump published no client
            // section and no unit-mirror section at all, and three assertions reported "the session
            // never published these" about a run that had published them on every earlier frame.
            //
            // Strictly `<` and NEVER `<=`. Measured 2026-12-11 on a `-Perf` run: `<=` froze `_rowCache`
            // on the very first 34-row publish at tick 17 (before `UnitMirror` mirrored any units and
            // before the world contract resolved), so a 25,000-frame run dumped `ticks=17`,
            // `mirroring=0`, `world=unknown` and failed `units/no-motor-fight`. Equal size MUST
            // refresh so the sidecar carries the end-of-run counters.
            if (live.Count < _rowCache.Count) return;

            _rowCache.Clear();
            for (int i = 0; i < live.Count; i++) _rowCache.Add(live[i]);
        }

        /// <summary>
        /// The rows to read: the cache when a session ever published, otherwise whatever the panel
        /// holds now. An empty live panel is treated as "torn down", never as "published nothing",
        /// because <c>Release()</c> produces exactly that shape on a healthy shutdown.
        /// </summary>
        IReadOnlyList<string> Rows()
        {
            if (_rowCache.Count > 0) return _rowCache;
            return NetReplicationDebugPanel.Lines;
        }

        /// <summary>
        /// Out through two doors. <c>Application.Quit</c> is the clean one; a player that is wedged
        /// (deadlocked container, a scene load that never finished) never reaches it, and a harness
        /// that waits for it would hang. The hard exit runs one second later only if Quit did not take,
        /// so the normal path stays a normal shutdown and the abnormal one is bounded.
        /// </summary>
        void Quit()
        {
            try
            {
                File.WriteAllText(Path.Combine(_dir, "pfe_netcheck_" + _tag + "_quit.txt"), BuildStatus("quit"));
            }
            catch (Exception e)
            {
                Debug.LogError("[NetCheck] status write failed: " + e.Message);
            }

            Debug.Log("[NetCheck] quitting after dump.");
            Application.Quit();

            var guard = new GameObject("[PfeNetCheckQuitGuard]");
            UnityEngine.Object.DontDestroyOnLoad(guard);
            var watchdog = guard.AddComponent<HardExitWatchdog>();
            watchdog.Arm(1.0f, 0);
        }

        // ── Output ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Write the recorder's report and the sidecar next to it, then publish the paths.
        ///
        /// <para><b>The report is written by <see cref="NetForensics.BuildReport"/>, not re-rendered
        /// here.</b> The F2 tab's dump does the same, and a second renderer would be a second thing to
        /// keep in step with the recorder's format. The header and the facts are the two inputs the
        /// recorder deliberately does not own, and both come from the same places the tab reads.</para>
        /// </summary>
        void Dump(string reason)
        {
            if (!_armed) return;

            try
            {
                Directory.CreateDirectory(_dir);
            }
            catch (Exception e)
            {
                Debug.LogError($"[NetCheck] cannot create {_dir}: {e.Message}");
                return;
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string stem = _tag + "_" + stamp + "_" + _frame;

            string reportPath = Path.Combine(_dir, "pfe_net_forensics_" + stem + ".txt");
            string statusPath = Path.Combine(_dir, "pfe_netcheck_" + stem + ".txt");

            try
            {
                string header = RoleLine() + "  ·  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",
                                    CultureInfo.InvariantCulture) + "  ·  " + Environment.MachineName +
                                "  ·  " + BuildStamp();
                File.WriteAllText(reportPath,
                    NetForensics.BuildReport(header, Rows(), UnityEngine.Time.unscaledTime));
                _lastDumpPath = reportPath;
                _dumps++;
                Debug.Log("[NetCheck] dump (" + reason + "): " + reportPath);
            }
            catch (Exception e)
            {
                Debug.LogError("[NetCheck] report write failed: " + e.Message);
            }

            try
            {
                File.WriteAllText(statusPath, BuildStatus(reason));
            }
            catch (Exception e)
            {
                Debug.LogError("[NetCheck] status write failed: " + e.Message);
            }
        }

        /// <summary>
        /// The sidecar. <b>Every key here is one the checker requires</b>: a missing key is a failure
        /// in netcheck.py rather than a tolerable default, because a sidecar that quietly omitted
        /// <c>proj_units</c> would let a projection assertion pass against a process that never
        /// projected.
        ///
        /// <para><b>Read back through the published panel rows, not through the session object.</b>
        /// The session is a MonoBehaviour that a test must not need to find; its rows are already
        /// assembled once per quarter second from live state and are the same strings a human reads in
        /// the F2 tab. Scraping them here means the machine sees exactly what the person sees — if a
        /// row stops being published, both lose it at the same moment instead of the machine reading
        /// health from a channel nobody looks at.</para>
        /// </summary>
        string BuildStatus(string reason)
        {
            var text = new StringBuilder(1024);
            text.AppendLine("# PFE netcheck status — written by PfeNetCheck. key = value, no prose.");
            text.AppendLine("schema = 1");
            // The PHASE NUMBERING this player writes, which is not the artifact schema above. Bumped
            // when the suite phases were inserted before `hold`: 14 and 15 used to mean hold and done
            // and now mean move and fire, so an older player's CSV is not misread as a newer one's.
            // A checker cannot tell "phase 15" from "phase 15" - only the writer can say which
            // numbering it used, and guessing produced a confident "the run ended in the fire phase"
            // about a run that finished perfectly.
            text.AppendLine("phase_schema = 2");
            text.AppendLine("tag = " + _tag);
            text.AppendLine("reason = " + reason);
            text.AppendLine("role = " + RoleName(NetForensics.Role));
            text.AppendLine("armed = " + (_armed ? "1" : "0"));
            if (!string.IsNullOrEmpty(_armError)) text.AppendLine("arm_error = " + _armError);
            text.AppendLine("frame = " + I(_frame));
            text.AppendLine("dump_frame = " + I(_dumpFrame));
            text.AppendLine("dumps = " + I(_dumps));
            text.AppendLine("scene_loads = " + I(_sceneLoads));
            text.AppendLine("batchmode = " + (Application.isBatchMode ? "1" : "0"));
            text.AppendLine("debug_build = " + (Debug.isDebugBuild ? "1" : "0"));
            text.AppendLine("scene = " + SceneManager.GetActiveScene().name);
            text.AppendLine("player_present = " + (UnityEngine.Object.FindFirstObjectByType<PlayerController>() != null ? "1" : "0"));
            text.AppendLine("unscaled_time = " + UnityEngine.Time.unscaledTime.ToString("F2", CultureInfo.InvariantCulture));
            text.AppendLine("machine = " + Environment.MachineName);
            text.AppendLine("build = " + BuildStamp());

            // ── Pacing & provenance ─────────────────────────────────────────────────────
            // The block that decides whether a perf comparison between two netcheck runs means
            // anything. `unthrottled = 0` says every timing column in this run describes the
            // display rather than the build, and a checker that compared two such runs would be
            // reporting the difference between two idle waits.
            //
            // `vsync_count` and `target_frame_rate` are the OBSERVED state at dump time, not the
            // requested one: the frame limiter is re-asserted every frame precisely because FishNet
            // writes 500 back on connect, so the requested value is not evidence that it stuck.
            text.AppendLine("vsync_count = " + QualitySettings.vSyncCount.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("target_frame_rate = " + Application.targetFrameRate.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("unthrottled = " +
                            (QualitySettings.vSyncCount == 0 && Application.targetFrameRate <= 0 ? "1" : "0"));
            // What the run was ASKED for, beside what it got. A perf run whose request was honoured
            // shows perf_mode=1 unthrottled=1; one whose pin came back shows the mismatch instead of
            // silently producing a pinned baseline.
            text.AppendLine("perf_mode = " + (PfeNetHarnessFlags.PerfMode ? "1" : "0"));
            text.AppendLine("visual_debug = " + (PfeNetHarnessFlags.VisualDebug ? "1" : "0"));
            // 0 = not requested. A recorder that was asked for and produced nothing publishes its own
            // `record_frames` line in the scenario summary; this is only the request.
            text.AppendLine("record_fps = " + PfeScenarioTest.RecordFpsRequested.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("net_csv_schema = " + PfeScenarioTest.NetCsvSchema.ToString(CultureInfo.InvariantCulture));

            // ── The camera ───────────────────────────────────────────────────────────────
            // Where this machine's view was pointed, which no other artifact published. Play-test #13
            // lost the client's entire game view for 250 frames — the room became a strip along the
            // top of the screen — and the only evidence was the video, because a pixel shift in a
            // 640x360 capture cannot separate "the camera left the player" from "the view zoomed
            // out". `max_dist` answers the first, `ortho_min/max` the second, `follows_player` names
            // the cause when the target itself is wrong. -1 = never sampled (a non-netcheck run).
            text.AppendLine("camera.max_dist = " +
                            PfeScenarioTest.CameraMaxDistance.ToString("F2", CultureInfo.InvariantCulture));
            text.AppendLine("camera.max_dist_frame = " +
                            PfeScenarioTest.CameraMaxDistanceFrame.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("camera.ortho_min = " +
                            PfeScenarioTest.CameraOrthoMin.ToString("F3", CultureInfo.InvariantCulture));
            text.AppendLine("camera.ortho_max = " +
                            PfeScenarioTest.CameraOrthoMax.ToString("F3", CultureInfo.InvariantCulture));
            text.AppendLine("camera.static = " + (PfeScenarioTest.CameraStaticSeen ? "1" : "0"));
            text.AppendLine("camera.follows_player = " +
                            PfeScenarioTest.CameraFollowsPlayer.ToString(CultureInfo.InvariantCulture));

            // ── The cutscene gate ────────────────────────────────────────────────────────
            // `scriptLock` in the CSV says only that the player's control flag is off. These four say
            // who owns it: a live runner still holding it, how long it has been held, and whether the
            // frame-boundary probe ever latched a key. The 07:39 run pressed E for 18,708 frames and
            // never cleared the gate; without these keys the next run would repeat the same measurement.
            text.AppendLine("script.lock_holders = " +
                            PfeScenarioTest.ScriptLockHolders.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("script.lock_frames = " +
                            PfeScenarioTest.ScriptLockFrames.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("script.action_latched = " +
                            PfeScenarioTest.ScriptActionLatched.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("script.advance_latched = " +
                            PfeScenarioTest.ScriptAdvanceLatched.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("git_rev = " + _gitRev);
            text.AppendLine("git_dirty = " + _gitDirty.ToString(CultureInfo.InvariantCulture));

            // The panel's own readiness, so "no session in this process" is distinguishable from "a
            // session that published nothing". Both come from the cache/peak rather than the live
            // statics: Release() zeroes those during teardown, and this dump usually IS the teardown.
            text.AppendLine("panel_lines = " + I(Rows().Count));
            text.AppendLine("panel_publishers = " + I(_peakPublishers));

            // The session's readbacks, flattened. A row that has not been published yet contributes
            // nothing — the checker treats the missing key as a precondition failure, which is the
            // honest reading of "the session never got far enough to say".
            IReadOnlyList<string> rows = Rows();
            var seen = new HashSet<string>();
            for (int i = 0; i < rows.Count; i++)
            {
                string row = rows[i];
                if (string.IsNullOrEmpty(row)) continue;

                string clean = StripTags(row);

                // The reason rows use `name: text`, not `name=value`, because they are prose: "the
                // door was refused because the room is unknown" is not a number, and flattening it
                // into key=value would throw the sentence away. Republished as `reason.<name>` so a
                // red verdict can say WHY it is red without a human opening two sidecars - the
                // checker's triage footer has nothing else to go on.
                AppendReason(text, clean);

                if (row.IndexOf('=') < 0) continue;

                // Row 1 and 2 are the title and the role line; everything from row 4 on is key=value
                // readbacks. Skipping by shape rather than by index is deliberate: the session has
                // added rows before, and a harness pinned to an index breaks on a row nobody meant to
                // break it.
                AppendRowKeys(text, clean, seen);
            }

            return text.ToString();
        }

        /// <summary>
        /// The prose reasons the session publishes, in the order a reader wants them: what broke, why
        /// the body did not mount, why the room move was refused, why the worlds disagree, and why an
        /// interaction was turned away. All five are printed unconditionally by the panel, with
        /// <c>none</c> as the healthy value, which is what makes them readable here at all.
        /// </summary>
        static readonly string[] ReasonRowNames =
        {
            "error", "bodyError", "transitionError", "worldReason", "interactRefusal",
        };

        /// <summary>
        /// One row → <c>reason.&lt;name&gt; = &lt;text&gt;</c> when the row is one of the prose reasons.
        ///
        /// <para>The match is anchored to a word boundary because <c>bodyError: …</c> contains
        /// <c>error: …</c>: a plain substring search publishes every body failure under <c>error</c>
        /// as well, and the triage footer then prints the same sentence twice under two names.</para>
        /// </summary>
        static void AppendReason(StringBuilder text, string row)
        {
            foreach (string name in ReasonRowNames)
            {
                string head = name + ": ";
                int at = row.IndexOf(head, System.StringComparison.Ordinal);
                if (at < 0) continue;
                if (at > 0 && row[at - 1] != ' ' && row[at - 1] != '|') continue;

                string value = row.Substring(at + head.Length).Trim();
                if (value.Length == 0) continue;

                text.AppendLine("reason." + name + " = " + value);
                return;
            }
        }

        /// <summary>
        /// One published row → <c>row.&lt;key&gt; = &lt;value&gt;</c> per <c>key=value</c> token, plus the
        /// whole row under <c>rowtext.&lt;name&gt;</c> for anything a checker wants to read as text
        /// (the <c>world=</c> verdict, which is a phrase rather than a number, and the
        /// <c>projView</c> row, which a checker addresses by name).
        ///
        /// <para><b>Public and static so the naming rule can be tested.</b> The rule below is the
        /// only thing standing between a checker and the wrong row, and it is a pure function of its
        /// arguments — there is no reason to prove it by reading the source when it can be executed
        /// offline.</para>
        /// </summary>
        public static void AppendRowKeys(StringBuilder text, string row, HashSet<string> seen)
        {
            string prefix = null;

            int at = 0;
            while (at < row.Length)
            {
                while (at < row.Length && (row[at] == ' ' || row[at] == '|')) at++;
                int start = at;
                while (at < row.Length && row[at] != ' ' && row[at] != '|') at++;
                if (at <= start) break;

                string token = row.Substring(start, at - start);
                int eq = token.IndexOf('=');

                // A row may open with a bare LABEL rather than a key: `projView spawned=11 …`,
                // `drops spawned=0 …`. The label is the row's name, and it is the name a checker
                // addresses it by (`rowtext.projView`), so it claims the prefix slot.
                //
                // Without this the label was skipped and the FIRST REAL KEY named the row, which is
                // not merely cosmetic — it collides. Measured 2026-12-11, client side: the `drops`
                // row and the `projView` row both published as `rowtext.spawned`, the second silently
                // overwrote the first, and `visual/projectile-origin` could not find its row at all
                // ("published no projView row") while the data it wanted sat right there in the file.
                if (eq < 0)
                {
                    if (prefix == null && IsKey(token)) prefix = token;
                    continue;
                }
                if (eq == 0) continue;

                string key = token.Substring(0, eq);
                string value = token.Substring(eq + 1);
                if (!IsKey(key)) continue;

                if (prefix == null) prefix = key;

                // FIRST occurrence wins, and that is a correctness fix rather than a preference.
                // `live=` is published on three different rows (units, bodies, projectiles) and
                // `applied=` on five. A last-wins reader therefore reported the projectile count
                // under the name of the unit count, and a checker reading `row.live` was reading a
                // number from a row it never meant to ask about. A sidecar line has to mean one thing.
                if (seen.Add(key))
                {
                    text.Append("row.").Append(key).Append(" = ").AppendLine(value);
                }
            }

            // FIRST occurrence wins here too, for exactly the reason the per-key lines above do: two
            // rows can resolve to the same name. Measured 2026-12-11 on the client side —
            // `world=match …` and `world contract rx=1 …` both name themselves `rowtext.world`, and
            // last-wins handed the checker the SECOND one, which contains no `world=` at all. Its
            // `split("world=", 1)[1]` then raised IndexError and the verdict read "checker raised
            // IndexError" instead of the `match` the first row had already published.
            //
            // `IsKey` refuses '.', so a `rowtext.` name can never collide with a per-key entry in the
            // same set.
            if (prefix != null && seen.Add("rowtext." + prefix))
            {
                text.Append("rowtext.").Append(prefix).Append(" = ").AppendLine(row);
            }
        }

        static bool IsKey(string key)
        {
            if (key.Length == 0 || key.Length > 40) return false;
            foreach (char c in key)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' ||
                      (c >= '0' && c <= '9')))
                {
                    return false;
                }
            }
            // Row 1 is rich text ("<b>PFE replication</b>"); anything that survived tag stripping
            // with a ':' is prose, not a key.
            return key.IndexOf(':') < 0;
        }

        /// <summary>
        /// Strip the overlay rows' small rich-text vocabulary. Same rule as the F2 tab's stripper, and
        /// for the same reason: a sidecar line that began <c>row.&lt;b&gt;…</c> would be noise in every
        /// downstream grep.
        /// </summary>
        static string StripTags(string line)
        {
            if (line.IndexOf('<') < 0) return line;

            var text = new StringBuilder(line.Length);
            int depth = 0;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '<') depth++;
                else if (c == '>')
                {
                    if (depth > 0) depth--;
                    else text.Append(c);
                }
                else if (depth == 0) text.Append(c);
            }
            return text.ToString();
        }

        /// <summary>
        /// The same role line the F2 tab's header uses, taken from the same source: row 1 of the
        /// published rows, which the session writes as <c>HOST port …</c> / <c>CLIENT addr:port …</c>.
        /// A dump whose header disagrees with its role would be read as the wrong side.
        /// </summary>
        static string RoleLine()
        {
            IReadOnlyList<string> rows = _instance != null ? _instance.Rows() : NetReplicationDebugPanel.Lines;
            return rows.Count > 1 ? StripTags(rows[1]) : "no net session in this process";
        }

        /// <summary>
        /// The role as the checker names it. <b>Unknown is its own word, not "client".</b> The old
        /// ternary mapped a process that never got a role onto "client", so a host whose session
        /// failed to initialise produced a sidecar claiming to be the client — and the checker's
        /// "files on the wrong side?" diagnosis pointed at the run directory instead of at the
        /// session that never started.
        /// </summary>
        static string RoleName(NetForensicsRole role)
        {
            switch (role)
            {
                case NetForensicsRole.Host: return "host";
                case NetForensicsRole.Client: return "client";
                default: return "unknown";
            }
        }

        /// <summary>
        /// Which build wrote this file. Identical rule to the F2 tab's stamp, and for the reason
        /// documented there: a dump with no build identity was once read as evidence against a tree
        /// that had already fixed the fault it showed.
        /// </summary>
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

        // ── Arg parsing ─────────────────────────────────────────────────────────────

        static bool HasArg(string[] args, string name)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static int IntArg(string[] args, string name, int fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    return v;
            }
            return fallback;
        }

        static string StringArg(string[] args, string name, string fallback)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return fallback;
        }

        static string I(int value) => value.ToString(CultureInfo.InvariantCulture);

        static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "netcheck";
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// The last-resort exit for a harness run.
    ///
    /// <para><b>Why a component and not a thread or a coroutine.</b> A coroutine stops running the
    /// moment the player stops ticking frames, which is precisely the wedge this guards against. An
    /// Update-driven component has the same problem. A plain timer is the one thing that survives a
    /// stalled main loop, and it must not depend on the runtime it is trying to abandon.</para>
    /// </summary>
    public sealed class HardExitWatchdog : MonoBehaviour
    {
        float _exitAt;
        int _code;
        bool _armed;

        public void Arm(float seconds, int code)
        {
            _exitAt = UnityEngine.Time.realtimeSinceStartup + seconds;
            _code = code;
            _armed = true;

            var timer = new System.Timers.Timer(seconds * 1000.0) { AutoReset = false };
            timer.Elapsed += (_, __) =>
            {
                if (!_armed) return;
                try
                {
                    Debug.LogError("[NetCheck] Application.Quit did not take; hard exit " + _code + ".");
                }
                catch { /* the logging system may already be torn down */ }
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            };
            timer.Start();
        }

        void Update()
        {
            if (!_armed || UnityEngine.Time.realtimeSinceStartup < _exitAt) return;
            _armed = false;
            Application.Quit(_code);
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }
    }
}
