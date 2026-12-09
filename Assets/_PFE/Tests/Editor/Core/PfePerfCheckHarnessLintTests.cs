using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Wiring lints for the gameplay performance harness — <c>PfePerfScenario</c>,
    /// <c>PfeFrameSeriesRecorder</c>, and <c>tools/perfcheck</c>.
    ///
    /// <para>Guards the cross-language contracts (C# player, PowerShell orchestrator, Python checker)
    /// and the measurement invariants that silently produce bogus numbers when broken (Unity 6 render
    /// counter names, double ns-to-ms scaling, missing OnDestroy flush, wrong Attack binding, or
    /// headless-by-default killing GPU timing).</para>
    /// </summary>
    [TestFixture]
    public class PfePerfCheckHarnessLintTests
    {
        private const string PerfScenarioRel = "Core/Profiling/PfePerfScenario.cs";
        private const string FrameSeriesRel = "Core/Profiling/PfeFrameSeriesRecorder.cs";

        private static string Root => SourceLint.ProjectRoot();
        private static string ToolsDir => Path.Combine(Root, "tools", "perfcheck");

        private static string Read(string relative)
        {
            string full = Path.Combine(Root, "Assets", "_PFE", relative);
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "Comment stripper did not strip; prose comments could satisfy assertions.");
            return stripped;
        }

        private static string ReadTool(string file)
        {
            string full = Path.Combine(ToolsDir, file);
            Assert.IsTrue(File.Exists(full), "Harness tool missing: " + full);
            return File.ReadAllText(full);
        }

        [Test]
        public void SuiteVocabulary_MatchesAcrossCSharpPowerShellAndPython()
        {
            string cs = Read(PerfScenarioRel);
            string ps1 = ReadTool("Run-PerfCheck.ps1");
            string py = ReadTool("perfcheck.py");

            var csSteps = Regex.Matches(cs, @"new\s+PerfStepDef\(\s*""([a-z0-9_-]+)""")
                .Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            Assert.That(csSteps, Is.Not.Empty, "Could not parse PerfStepTable in PfePerfScenario.cs");

            Match psMatch = Regex.Match(ps1, @"\$knownSteps\s*=\s*@\(([^)]+)\)");
            Assert.IsTrue(psMatch.Success, "Could not find $knownSteps in Run-PerfCheck.ps1");
            var psSteps = Regex.Matches(psMatch.Groups[1].Value, @"'([a-z0-9_-]+)'")
                .Cast<Match>().Select(m => m.Groups[1].Value).ToList();

            Match pyMatch = Regex.Match(py, @"KNOWN_SUITE_STEPS\s*=\s*\(([^)]+)\)");
            Assert.IsTrue(pyMatch.Success, "Could not find KNOWN_SUITE_STEPS in perfcheck.py");
            var pySteps = Regex.Matches(pyMatch.Groups[1].Value, @"""([a-z0-9_-]+)""")
                .Cast<Match>().Select(m => m.Groups[1].Value).ToList();

            Assert.That(psSteps, Is.EqualTo(csSteps),
                "Run-PerfCheck.ps1 $knownSteps drifted from PfePerfScenario.PerfStepTable.");
            Assert.That(pySteps, Is.EqualTo(csSteps),
                "perfcheck.py KNOWN_SUITE_STEPS drifted from PfePerfScenario.PerfStepTable.");
        }

        [Test]
        public void PhaseNumbers_MatchBetweenCSharpAndPython()
        {
            string cs = Read(PerfScenarioRel);
            string py = ReadTool("perfcheck.py");

            Match csSchema = Regex.Match(cs, @"public\s+const\s+int\s+PhaseSchema\s*=\s*(\d+)\s*;");
            Match pySchema = Regex.Match(py, @"PHASE_SCHEMA\s*=\s*(\d+)");
            Assert.IsTrue(csSchema.Success && pySchema.Success, "PhaseSchema missing in C# or Python.");
            Assert.That(pySchema.Groups[1].Value, Is.EqualTo(csSchema.Groups[1].Value),
                "PHASE_SCHEMA mismatch between PfePerfScenario.cs and perfcheck.py.");

            var csPhases = Regex.Matches(cs, @"public\s+const\s+int\s+PhasePerf\w+\s*=\s*(\d+)\s*;")
                .Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).OrderBy(x => x).ToList();

            Match pyDict = Regex.Match(py, @"PHASES\s*=\s*\{([^}]+)\}", RegexOptions.Singleline);
            Assert.IsTrue(pyDict.Success, "PHASES dict missing in perfcheck.py");
            var pyPhases = Regex.Matches(pyDict.Groups[1].Value, @"(\d+)\s*:\s*""[^""]+""")
                .Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).OrderBy(x => x).ToList();

            Assert.That(pyPhases, Is.EqualTo(csPhases),
                "Phase numbering drifted between PfePerfScenario.cs and perfcheck.py.");
        }

        [Test]
        public void FrameSeriesCsv_HeaderColumnCountMatchesRowAndPythonSchema()
        {
            string cs = Read(FrameSeriesRel);
            string py = ReadTool("perfcheck.py");

            // Extract BuildCsv() body
            int start = cs.IndexOf("string BuildCsv()");
            Assert.That(start, Is.GreaterThan(0), "BuildCsv() not found.");
            int end = cs.IndexOf("string BuildSummary(", start);
            Assert.That(end, Is.GreaterThan(start), "BuildSummary() not found after BuildCsv().");
            string body = cs.Substring(start, end - start);

            // Extract header string literals inside sb.AppendLine(...)
            Match headerCall = Regex.Match(body, @"sb\.AppendLine\(([^;]+)\);", RegexOptions.Singleline);
            Assert.IsTrue(headerCall.Success, "CSV header AppendLine not found.");
            string headerConcat = string.Concat(
                Regex.Matches(headerCall.Groups[1].Value, @"""([^""]*)""")
                    .Cast<Match>().Select(m => m.Groups[1].Value));
            string[] headerCols = headerConcat.Split(',');

            // Count comma appends in the row loop: N columns => N - 1 comma appends + 1 newline.
            int loopStart = body.IndexOf("for (int i = 0; i < _frame; i++)");
            Assert.That(loopStart, Is.GreaterThan(0), "CSV row loop not found.");
            string loopBody = body.Substring(loopStart);
            int commaCount = Regex.Matches(loopBody, @"\.Append\(','\)").Count;
            Assert.That(commaCount + 1, Is.EqualTo(headerCols.Length),
                $"CSV header has {headerCols.Length} columns but row emits {commaCount + 1} fields.");

            // Cross-check exact column list against perfcheck.py REQUIRED_CSV_COLUMNS
            Match pyColsMatch = Regex.Match(py, @"REQUIRED_CSV_COLUMNS\s*=\s*\(([^)]+)\)", RegexOptions.Singleline);
            Assert.IsTrue(pyColsMatch.Success, "REQUIRED_CSV_COLUMNS missing in perfcheck.py.");
            var pyCols = Regex.Matches(pyColsMatch.Groups[1].Value, @"""([^""]+)""")
                .Cast<Match>().Select(m => m.Groups[1].Value).ToArray();

            Assert.That(pyCols, Is.EqualTo(headerCols),
                "perfcheck.py REQUIRED_CSV_COLUMNS drifted from PfeFrameSeriesRecorder.BuildCsv() header.");
        }

        [Test]
        public void FrameSeriesRecorder_UsesUnity6RenderCounterNamesAndLastValue()
        {
            string cs = Read(FrameSeriesRel);

            Assert.That(cs, Does.Contain("ProfilerRecorder.StartNew(ProfilerCategory.Render, \"Batches Count\")"));
            Assert.That(cs, Does.Contain("ProfilerRecorder.StartNew(ProfilerCategory.Render, \"SetPass Calls Count\")"));
            Assert.That(cs, Does.Contain("ProfilerRecorder.StartNew(ProfilerCategory.Render, \"Draw Calls Count\")"));
            Assert.That(cs, Does.Contain("_batchesRec.LastValue"));
            Assert.That(cs, Does.Contain("_setPassRec.LastValue"));
            Assert.That(cs, Does.Contain("_drawCallsRec.LastValue"));

            // Absent controls: the old broken Unity 6 names and SumAllSamplesInFrame on render counters
            Assert.That(cs, Does.Not.Contain("ProfilerCategory.Render, \"Batches\""));
            Assert.That(cs, Does.Not.Contain("ProfilerCategory.Render, \"SetPass Calls\""));
            Assert.That(cs, Does.Not.Contain("_batchesRec.CurrentValue"));
            Assert.That(cs, Does.Not.Contain("_setPassRec.CurrentValue"));
        }

        [Test]
        public void FrameSeriesRecorder_SupportsDirOverrideEarlyFlushAndNoDoubleMsScaling()
        {
            string cs = Read(FrameSeriesRel);

            Assert.That(cs, Does.Contain("\"-pfe-frameseries-dir\""));
            Assert.That(cs, Does.Contain("if (!string.IsNullOrEmpty(_dirOverride)) return _dirOverride;"));
            Assert.That(cs, Does.Contain("void OnDestroy()"));
            Assert.That(cs, Does.Contain("public static void FlushNow()"));
            Assert.That(cs, Does.Contain("public static void NotifySteadyStateStart()"));

            // Guard against the old double-1e-6 bug that zeroed out cpuMainThread_ms
            Assert.That(cs, Does.Contain("Deltas(_cpuMainMs)"));
            Assert.That(cs, Does.Not.Contain("DeltasMs("));
        }

        [Test]
        public void PerfScenario_WaitsForFullWorldAndResetsSteadyStateAfterWarmup()
        {
            string cs = Read(PerfScenarioRel);

            Assert.That(cs, Does.Contain("_gameManager.IsInitialized()"));
            Assert.That(cs, Does.Contain("_landMap.currentRoom != null"));
            Assert.That(cs, Does.Contain("_simLoop.TickableCount > 0"));
            Assert.That(cs, Does.Contain("PfeFrameSeriesRecorder.NotifySteadyStateStart()"));
        }

        [Test]
        public void PerfScenario_FireUsesMouseLeftButtonAndReleasesInputs()
        {
            string cs = Read(PerfScenarioRel);

            Assert.That(cs, Does.Contain("MouseButton.Left"));
            Assert.That(cs, Does.Not.Contain("Key.Enter"));
            Assert.That(cs, Does.Contain("ReleaseInputs()"));
            Assert.That(cs, Does.Contain("InjectAttack(false)"));
            Assert.That(cs, Does.Contain("InjectKeys(NoKeys)"));
        }

        [Test]
        public void PerfScenario_FlushesRecorderBeforeQuitAndHasHardWatchdog()
        {
            string cs = Read(PerfScenarioRel);

            // Watchdog increments outside try in Update()
            int updStart = cs.IndexOf("void Update()");
            int tryAt = cs.IndexOf("try", updStart);
            int incAt = cs.IndexOf("_updates++;", updStart);
            Assert.That(incAt, Is.GreaterThan(updStart).And.LessThan(tryAt),
                "_updates++ must execute BEFORE try in Update() so exceptions cannot defeat the watchdog.");

            // Finish() flushes PfeFrameSeriesRecorder BEFORE Application.Quit()
            int finStart = cs.IndexOf("void Finish()");
            int flushAt = cs.IndexOf("PfeFrameSeriesRecorder.FlushNow();", finStart);
            int quitAt = cs.IndexOf("Application.Quit();", finStart);
            Assert.That(flushAt, Is.GreaterThan(finStart).And.LessThan(quitAt),
                "Finish() must flush PfeFrameSeriesRecorder BEFORE calling Application.Quit().");
            Assert.That(cs, Does.Contain("AddComponent<HardExitWatchdog>()"));
        }

        [Test]
        public void RunPerfCheckPs1_DefaultsToWindowedAndRunsSelfTest()
        {
            string ps1 = ReadTool("Run-PerfCheck.ps1");

            // Windowed by default: never pass -nographics, only pass -batchmode when -Headless is set
            Assert.That(ps1, Does.Not.Contain("'-nographics'"));
            Assert.That(ps1, Does.Contain("if ($Headless)"));
            Assert.That(ps1, Does.Contain("'--self-test'"));
            Assert.That(ps1, Does.Contain("'-pfe-perf'"));
            Assert.That(ps1, Does.Contain("'-pfe-frameseries-dir'"));
        }

        [Test]
        public void RunPerfCheckPs1_WarnsWhenThePlayerPredatesTheGameSource()
        {
            string ps1 = ReadTool("Run-PerfCheck.ps1");

            // The hard staleness gate above watches only the harness's OWN four files. That is the
            // right rule for "is the harness measuring itself wrong", and the wrong rule for "is this
            // the binary I think it is": on 2026-12-06 a player built at 17:07 passed the gate while
            // the tree carried a 17:47 scripting fix, so a perf run reported the OLD control gate
            // (move_peak_px=0, control=False) and the obvious conclusion — "the fix did not work" —
            // was wrong by forty minutes. The guard has to cover the GAME source, and it has to say
            // so out loud, because a silent stale run reads exactly like a green one.
            Assert.That(ps1, Does.Contain("source file(s) are newer than the player"),
                "The runner must count how far behind the player is, not just name one file: a "
                + "single name understates a build that trails dozens of edits.");
            Assert.That(ps1, Does.Contain("measures the OLD code"),
                "A stale run must state that it is measuring different code — that is the whole "
                + "reason the warning exists rather than a bare timestamp.");
            Assert.That(ps1, Does.Contain("-Recurse -Filter '*.cs'"),
                "The scan must walk the tree. A curated list of 'files the harness depends on' is "
                + "exactly the list that silently stops covering a file added later.");
            Assert.That(ps1, Does.Contain("Assets/_PFE"),
                "The scan must cover the game source, not the harness's own directory.");
        }

        [Test]
        public void ReviewRecording_IsOptInAndWiredAcrossCSharpAndPowerShellForWebmAndGif()
        {
            string cs = Read(PerfScenarioRel);
            string ps1 = ReadTool("Run-PerfCheck.ps1");

            Assert.That(cs, Does.Contain("\"-pfe-perf-record-fps\""));
            Assert.That(cs, Does.Contain("\"-pfe-perf-record-width\""));
            Assert.That(cs, Does.Contain("\"-pfe-perf-record-height\""));
            Assert.That(cs, Does.Contain("if (_recordFps > 0 && !Application.isBatchMode)"));
            Assert.That(cs, Does.Contain("ScreenCapture.CaptureScreenshotIntoRenderTexture"));
            Assert.That(cs, Does.Contain("record_frames = "));

            Assert.That(ps1, Does.Contain("[switch]$Record"));
            Assert.That(ps1, Does.Contain("'-pfe-perf-record-fps'"));
            Assert.That(ps1, Does.Contain("review.webm"));
            Assert.That(ps1, Does.Contain("review.gif"));
            Assert.That(ps1, Does.Contain("palettegen"));
        }

        /// <summary>
        /// The pacing lint. A standalone player does not use the Editor's quality level: this project
        /// sets <c>m_PerPlatformDefaultQuality.Standalone = 5</c>, and level 5 has
        /// <c>vSyncCount: 1</c>. Both 2026-12-08 perfcheck runs were therefore vsync-capped at 60 Hz
        /// while reporting "wallFrame_ms p50 17.56, fps 59" as a measurement of the build — and the
        /// vblank wait they accumulated in the present path was charged to <c>ftGpu_ms</c>, so moving
        /// 4 ms of work off the main thread looked like a 4 ms GPU regression.
        ///
        /// <para>Nothing in the artifacts said "throttled". The scalar and this lint are the fix.</para>
        /// </summary>
        [Test]
        public void PerfScenario_ForcesUnthrottledPacingAndPublishesIt()
        {
            string cs = Read(PerfScenarioRel);
            string fs = Read(FrameSeriesRel);
            string ps1 = ReadTool("Run-PerfCheck.ps1");
            string py = ReadTool("perfcheck.py");

            // Default is unthrottled; -pfe-perf-vsync is the only way back to a capped run.
            Assert.That(cs, Does.Contain("\"-pfe-perf-vsync\""));
            Assert.That(cs, Does.Contain("ApplyPacing(HasArg(args, VSyncArg))"));
            Assert.That(cs, Does.Contain("if (!keepVSync) QualitySettings.vSyncCount = 0;"));
            Assert.That(cs, Does.Contain("Application.targetFrameRate = -1;"));

            // Both artifacts must carry the pacing facts, or a reader cannot tell the two apart.
            Assert.That(cs, Does.Contain("vsync_count = "));
            Assert.That(cs, Does.Contain("unthrottled = "));
            Assert.That(fs, Does.Contain("scalar.vsync_count = "));
            Assert.That(fs, Does.Contain("scalar.target_frame_rate = "));

            // ... and the checker must refuse a throttled run rather than quietly diffing it.
            Assert.That(py, Does.Contain("instrument/unthrottled"));
            Assert.That(ps1, Does.Contain("[switch]$VSync"));
            Assert.That(ps1, Does.Contain("'-pfe-perf-vsync'"));
        }

        [Test]
        public void FrameSeriesRecorder_SplitsPresentWaitFromRenderAndGpuTime()
        {
            string fs = Read(FrameSeriesRel);

            // Without these two, ftGpu_ms cannot be told apart from "the main thread is parked
            // waiting for the vblank" — which is exactly the confusion the pacing lint above exists
            // to prevent, one layer down.
            Assert.That(fs, Does.Contain("cpuRenderThreadFrameTime"));
            Assert.That(fs, Does.Contain("cpuMainThreadPresentWaitTime"));
            Assert.That(fs, Does.Contain("ftCpuRender_ms"));
            Assert.That(fs, Does.Contain("ftPresentWait_ms"));
        }

        /// <summary>
        /// The per-frame `renderers` column says how many exist, not where they came from — so
        /// "+22 renderers in the patched build" could not be attributed. The census is taken once
        /// (a per-frame scene walk is exactly the cost the 60th-frame sampling exists to avoid), and
        /// it is taken <b>after</b> the window opens rather than on its first frame.
        /// </summary>
        /// <remarks>
        /// Two separate defects are pinned here, and they were both present on 2026-12-08:
        /// <list type="bullet">
        ///   <item><description><b>Timing.</b> The census used to run inside
        ///     <c>NotifySteadyStateStart</c>, i.e. on the frame the room teleport and the warmup had
        ///     just ended on. Objects the room had parented but not yet activated are invisible to
        ///     <c>FindObjectsByType</c>, so it measured the transition and then reported it as the
        ///     window's population.</description></item>
        ///   <item><description><b>Depth.</b> Grouping by root only cannot attribute anything on a
        ///     procedural land, which parents the whole room under one root — the root gained 22 and
        ///     the report said nothing more. The depth-3 owner-path table is what names the
        ///     container.</description></item>
        /// </list>
        /// </remarks>
        [Test]
        public void FrameSeriesRecorder_CensusesRenderersOnceSettledIntoTheWindowAndByOwnerPath()
        {
            string fs = Read(FrameSeriesRel);

            Assert.That(fs, Does.Contain("_instance._censusDueFrame = _instance._frame + CensusSettleFrames;"),
                "the census must be SCHEDULED by NotifySteadyStateStart, not taken there");
            Assert.That(fs, Does.Not.Contain("_instance.CaptureRendererCensus();"),
                "taking the census on the window's first frame measures the teleport, not the window");
            Assert.That(fs, Does.Contain("if (_censusDueFrame >= 0 && _frame >= _censusDueFrame)"),
                "Tick must consume the scheduled capture");
            Assert.That(fs, Does.Contain("if (_census.Count == 0 && _steadyStateFrame >= 0)"),
                "Finish must force a census so a short run does not read as a broken instrument");

            Assert.That(fs, Does.Contain("distinct sharedMaterials"),
                "the census must report material count as well as renderer count");
            Assert.That(fs, Does.Contain("OwnerPath(t.parent, CensusOwnerDepth)"),
                "the census must group by the renderer's OWNER path (leaf excluded), not just by root");
            Assert.That(fs, Does.Contain("by owner path (depth <="),
                "the depth-3 table must be printed, or the grouping is computed and thrown away");
        }

        /// <summary>
        /// A reindex must not cost the sample. <c>Rebuild</c> has to zero the per-row counters (they
        /// are index-aligned with a dispatch order that just moved), but the per-TYPE totals must be
        /// folded out first — otherwise one projectile spawning mid-window wipes the table, and
        /// <c>perfcheck.py</c>'s <c>calls &gt;= 10</c> gate reads the missing rows as "all steady".
        /// The 2026-12-08 run reported 2 calls out of ~400 ticks.
        /// </summary>
        [Test]
        public void TickableCostTable_FoldsTotalsAcrossAReindexInsteadOfDroppingThem()
        {
            string table = Read("Core/Profiling/TickableCostTable.cs");

            Assert.That(table, Does.Contain("FoldRows()"));
            Assert.That(table, Does.Contain("_accum"), "the per-type accumulator must exist");

            // The defect in one line: Rebuild used to reset the call count, so every reindex started
            // the sample again from zero.
            int rebuildStart = table.IndexOf("public void Rebuild(string[] names)");
            Assert.That(rebuildStart, Is.GreaterThan(0), "Rebuild() not found.");
            int rebuildEnd = table.IndexOf("private void FoldRows()", rebuildStart);
            Assert.That(rebuildEnd, Is.GreaterThan(rebuildStart), "FoldRows() not found after Rebuild().");
            string rebuildBody = table.Substring(rebuildStart, rebuildEnd - rebuildStart);

            Assert.That(rebuildBody, Does.Contain("FoldRows();"),
                "Rebuild must fold the sample out before replacing the index order.");
            Assert.That(rebuildBody, Does.Not.Contain("_calls = 0;"),
                "Rebuild must not zero the call count — that is what made a steady window read as "
                + "2 calls, and what let the A/B tickable gate pass on no data.");
            Assert.That(rebuildBody, Does.Not.Contain("_totalMs = 0.0;"),
                "Rebuild must not zero the total either: it reconciles against the caller's "
                + "dispatch total, which spans the same period.");
        }

        /// <summary>
        /// Both one-time costs belong at boot, not on the first frame of combat.
        ///
        /// <para><b>Loot.</b> <c>LootRuntime.TryEnsureLoaded</c> is a ~43 ms / 1.75 MiB build
        /// (<c>Resources.Load</c>, full XML parse, pool set + catalog) and it used to run on the first
        /// kill, inside the sim tick: measured <c>DamageSystem max=42.635 ms</c>, <c>gc=1,740.6 KiB</c>
        /// on the frame a beast died, in every run.</para>
        ///
        /// <para><b>Projectiles.</b> The template, the first pool (20 instantiated GameObjects) and the
        /// <c>visualBullet</c> fallback load used to run on the first shot — fired from inside a brain
        /// tick: measured a 40.44 ms frame with <c>UnitBrainDriveUnit max=24.956 ms</c>.</para>
        ///
        /// <para>The behaviour fixtures for both live in Unity (<c>Object.Instantiate</c> and
        /// <c>Debug</c> are engine ECalls, so the offline wall cannot execute them); this is the guard
        /// that runs offline.</para>
        /// </summary>
        [Test]
        public void BootPrewarmsTheLootPoolsAndTheProjectilePool()
        {
            string manager = Read("Core/GameManager.cs");

            Assert.That(manager, Does.Contain("PFE.Systems.Loot.LootRuntime.TryEnsureLoaded(out _);"),
                "Boot must warm the loot pools, or the first kill pays ~43 ms inside the sim tick.");
            Assert.That(manager, Does.Contain("\"game.loot.init\""),
                "The prewarm must be a profiler region, or the next review cannot see what it cost.");

            Assert.That(manager, Does.Contain("projectileFactory?.Prewarm();"),
                "Boot must warm the projectile template and pool, or the first shot pays for them "
                + "inside a brain tick.");
            Assert.That(manager, Does.Contain("\"game.projectiles.prewarm\""));
        }

        /// <summary>
        /// The three per-shot allocations in <c>ProjectileFactory</c>, and where each one went.
        ///
        /// <para><c>Spawn</c> used to call <c>_resolver.Inject(p)</c> (full VContainer reflection on
        /// an already-pooled component) and allocate a closure for <c>pool.Get(p =&gt; …)</c> on
        /// <b>every round fired</b>, and <c>Create</c> re-assigned <c>p.OnReturnToPool</c> — a second
        /// closure plus a dictionary lookup per shot — for a delegate that never changes.</para>
        /// </summary>
        [Test]
        public void ProjectileFactory_InjectsOncePerInstanceAndNeverPerShot()
        {
            string factory = Read("Systems/Combat/ProjectileFactory.cs");

            int spawnStart = factory.IndexOf("private Projectile Spawn(");
            int poolStart = factory.IndexOf("private GameObjectPool<Projectile> GetOrCreatePool(");
            Assert.That(spawnStart, Is.GreaterThan(0), "Spawn() not found.");
            Assert.That(poolStart, Is.GreaterThan(spawnStart), "GetOrCreatePool() not found after Spawn().");
            string spawn = factory.Substring(spawnStart, poolStart - spawnStart);

            Assert.That(spawn, Does.Not.Contain("_resolver.Inject("),
                "Injection must not be on the per-shot path: it belongs in onCreate, once per "
                + "instance. ResetProjectile never touches an [Inject] field, so one injection is "
                + "the whole contract.");
            Assert.That(spawn, Does.Not.Contain("pool.Get(p =>"),
                "A per-shot closure is a per-shot allocation. The pose must travel by value through "
                + "the state overload so the callback can be a static lambda.");
            Assert.That(spawn, Does.Contain("static (p, pose) =>"),
                "The positioning callback must be a static lambda over a by-value pose.");
            Assert.That(spawn, Does.Contain("proj.OnReturnToPool = pool.Release;"),
                "The return path must be bound from the pool itself, once, not rebuilt per shot.");

            // Exactly ONE binding site in the whole file, in Spawn. A count rather than a slice
            // because BOTH Create overloads used to assign it, and a slice per overload would go
            // stale the moment a third entry point appears. The trailing space is load-bearing: it
            // is what distinguishes the assignment from the `== null` guard beside it.
            const string Binding = ".OnReturnToPool = ";
            int bind = factory.IndexOf(Binding, System.StringComparison.Ordinal);
            Assert.That(bind, Is.GreaterThan(0), "The return path must be bound somewhere.");
            Assert.That(factory.IndexOf(Binding, bind + 1, System.StringComparison.Ordinal),
                Is.EqualTo(-1),
                "Only one place may bind the return delegate: Spawn's `proj.OnReturnToPool = "
                + "pool.Release;`. Every additional assignment is a closure plus a GetOrCreatePool "
                + "dictionary lookup on the shot path.");

            int poolEnd = factory.IndexOf("public void ClearAllPools()", poolStart);
            Assert.That(poolEnd, Is.GreaterThan(poolStart), "ClearAllPools() not found.");
            string pool = factory.Substring(poolStart, poolEnd - poolStart);

            Assert.That(pool, Does.Contain("_resolver.Inject(p);"),
                "Injection has to happen somewhere: onCreate is the one place that runs once per "
                + "pooled instance.");
        }

        /// <summary>
        /// Combat and death must be attributed to their own regions instead of falling into
        /// <c>sim.tick</c> self time, which on 2026-12-08 held 69.6 ms with nothing to point at.
        /// </summary>
        /// <remarks>
        /// Two placement rules are pinned here, and both are the difference between a measurement and
        /// a number that looks like one:
        /// <list type="bullet">
        ///   <item><description><b><c>combat.damage.tick</c> opens AFTER the empty-queue early-out.</b>
        ///     Opening it before would register a call on every idle tick and drag the per-call figure
        ///     down by exactly the fraction of ticks that had nothing to drain — the same dilution
        ///     that makes the pooled <c>simTick_ms</c> useless.</description></item>
        ///   <item><description><b><c>unit.onDeath</c> opens in <c>RaiseDeath</c>, not in the
        ///     <c>OnDeath</c> body.</b> Eight subclasses override <c>OnDeath</c> and several do work
        ///     before calling <c>base</c>; a scope inside the base body would measure only the one
        ///     subclass that forgot to override. <c>RaiseDeath</c> is the single funnel every death
        ///     path goes through.</description></item>
        /// </list>
        /// </remarks>
        [Test]
        public void CombatDrainAndDeathAreAttributedInsteadOfLandingInTickSelfTime()
        {
            string damage = Read("Systems/Combat/DamageSystem.cs");
            int simTickStart = damage.IndexOf("public void SimTick(int tickIndex)");
            int rollsHit = damage.IndexOf("private bool RollsHit(");
            Assert.That(simTickStart, Is.GreaterThan(0), "DamageSystem.SimTick() not found.");
            Assert.That(rollsHit, Is.GreaterThan(simTickStart), "RollsHit() not found after SimTick().");
            string drain = damage.Substring(simTickStart, rollsHit - simTickStart);

            int earlyOut = drain.IndexOf("if (_pending.Count == 0)");
            int damageScope = drain.IndexOf("Region(\"combat.damage.tick\"", System.StringComparison.Ordinal);
            Assert.That(earlyOut, Is.GreaterThan(0), "the empty-queue early-out must survive.");
            Assert.That(damageScope, Is.GreaterThan(earlyOut),
                "combat.damage.tick must open AFTER the early-out, or an idle tick registers a call "
                + "and the per-call cost is diluted by every tick that had nothing to drain.");
            Assert.That(drain, Does.Contain("_draining.Clear();"),
                "the drain body must still be inside the scope, not moved out of it.");

            string unit = Read("Entities/Units/UnitController.cs");
            int raiseStart = unit.IndexOf("protected bool RaiseDeath()");
            int onDeathDecl = unit.IndexOf("protected virtual void OnDeath()");
            Assert.That(raiseStart, Is.GreaterThan(0), "RaiseDeath() not found.");
            Assert.That(onDeathDecl, Is.GreaterThan(raiseStart), "OnDeath() not found after RaiseDeath().");
            string raise = unit.Substring(raiseStart, onDeathDecl - raiseStart);

            Assert.That(raise, Does.Contain("Region(\"unit.onDeath\""),
                "unit.onDeath must be opened by RaiseDeath, the single funnel every death path uses.");
            Assert.That(raise, Does.Contain("OnDeath();"),
                "the reaction call must sit inside the region, or the scope measures nothing.");

            int deathBodyEnd = unit.IndexOf("private void EnterCorpse()", onDeathDecl);
            Assert.That(deathBodyEnd, Is.GreaterThan(onDeathDecl), "EnterCorpse() not found after OnDeath().");
            string deathBody = unit.Substring(onDeathDecl, deathBodyEnd - onDeathDecl);
            Assert.That(deathBody, Does.Not.Contain("Region(\"unit.onDeath\""),
                "a scope inside the OnDeath body measures only the overrides that call base.");

            int dropScope = deathBody.IndexOf("Region(\"unit.dropLoot\"", System.StringComparison.Ordinal);
            int dropCall = deathBody.IndexOf("DropLootOnDeath();", System.StringComparison.Ordinal);
            Assert.That(dropScope, Is.GreaterThan(0), "unit.dropLoot must be opened around the drop.");
            Assert.That(dropCall, Is.GreaterThan(dropScope),
                "the drop call must sit inside its own nested scope, so the loot spike is separable "
                + "from the rest of the death reaction.");
        }

        /// <summary>
        /// The two remaining combat spikes are <b>one-shot</b> costs, not per-event ones, and the
        /// sub-regions that will prove it have to stay where they were put.
        /// </summary>
        /// <remarks>
        /// <para><b>What the 2026-12-09 run actually measured.</b> <c>unit.onDeath</c> read 9 calls /
        /// 49.3 ms total with a <i>self</i> total of 27.3 ms — and its max was also 27.3. When the
        /// total equals the max, one call is the whole cost and the other eight are noise.
        /// <c>unit.dropLoot</c> is the same shape: 21.8 total, 21.8 max, over 9 calls. So the
        /// "5.5 ms per kill" in the review is an <i>average of one 49.1 ms event and eight free
        /// ones</i> — a first-corpse cost, which belongs at boot, not a per-kill cost to shave.</para>
        ///
        /// <para><b>Same shape in the shot lane.</b> <c>brain.weapons</c> averaged 12.9 us over 8437
        /// calls and peaked at 24.7 ms. A 1900x outlier is something being <i>built</i>, and only the
        /// two calls below can build anything.</para>
        ///
        /// <para>Both splits sit below their lane's early-out on purpose: an idle tick must report no
        /// call at all, or the per-call figure becomes the average of "fired" and "had nothing to do"
        /// — the exact dilution that made the pooled <c>simTick_ms</c> read 0.00.</para>
        /// </remarks>
        [Test]
        public void TheFirstCorpseAndTheFirstShotAreSplitIntoSubRegions()
        {
            // ── Death: three sub-scopes under unit.onDeath ────────────────────────────────────────
            string unit = Read("Entities/Units/UnitController.cs");

            int onDeathDecl = unit.IndexOf("protected virtual void OnDeath()");
            int enterCorpseDecl = unit.IndexOf("private void EnterCorpse()", onDeathDecl);
            Assert.That(onDeathDecl, Is.GreaterThan(0), "OnDeath() not found.");
            Assert.That(enterCorpseDecl, Is.GreaterThan(onDeathDecl), "EnterCorpse() not found after OnDeath().");
            string deathBody = unit.Substring(onDeathDecl, enterCorpseDecl - onDeathDecl);

            int enterScope = deathBody.IndexOf("Region(\"unit.enterCorpse\"", System.StringComparison.Ordinal);
            int enterCall = deathBody.IndexOf("EnterCorpse();", System.StringComparison.Ordinal);
            Assert.That(enterScope, Is.GreaterThan(0),
                "unit.enterCorpse must exist: die()'s branch table is where a trup='0' body builds "
                + "massa*50 blood particles, and that was landing in unit.onDeath self time.");
            Assert.That(enterCall, Is.GreaterThan(enterScope),
                "EnterCorpse() must sit inside its scope, or the scope measures nothing.");

            int xpGuard = deathBody.IndexOf("if (XpReward > 0)", System.StringComparison.Ordinal);
            int xpScope = deathBody.IndexOf("Region(\"unit.xpAward\"", System.StringComparison.Ordinal);
            int addXp = deathBody.IndexOf("AddXp(", System.StringComparison.Ordinal);
            Assert.That(xpGuard, Is.GreaterThan(0), "the XpReward guard must survive.");
            Assert.That(xpScope, Is.GreaterThan(xpGuard),
                "unit.xpAward must open INSIDE the XpReward guard — a death worth no XP must report "
                + "no call, not a cheap one.");
            Assert.That(addXp, Is.GreaterThan(xpScope), "AddXp must sit inside its scope.");

            int spillScope = unit.IndexOf("Region(\"unit.spillDrops\"", System.StringComparison.Ordinal);
            int spillCall = unit.IndexOf("SpillDrops(ctx, player, centreY);", System.StringComparison.Ordinal);
            Assert.That(spillScope, Is.GreaterThan(0),
                "unit.spillDrops must exist: the per-item GameObject + collider + renderer is the "
                + "only allocation a drop makes, and it has to be separable from the table roll.");
            Assert.That(spillCall, Is.GreaterThan(spillScope),
                "SpillDrops must sit inside its scope.");

            // The death line is a trace, not telemetry. Read through the cached static because
            // UnitController has no settings dependency and must not grow one for a log. The line
            // itself stays — what is pinned is that it cannot be reached without the switch.
            const string deathLine = "Debug.Log($\"[{GetType().Name}] has died!\");";
            int deathGuard = deathBody.IndexOf("DebugOverlays.Settings.LogUnitDeaths", System.StringComparison.Ordinal);
            int deathLog = deathBody.IndexOf(deathLine, System.StringComparison.Ordinal);
            Assert.That(deathGuard, Is.GreaterThan(0),
                "the death line must be gated on LogUnitDeaths: a room that retires dozens of units "
                + "in a tick pays it dozens of times, in the Editor at ~1 stack trace each.");
            Assert.That(deathLog, Is.GreaterThan(deathGuard),
                "the death line must sit AFTER its guard, not merely mention the switch.");

            // ── Shot: two sub-scopes under brain.weapons, both after the empty-plan early-out ────
            string mount = Read("Systems/Weapons/EnemyWeaponMount.cs");
            int tickStart = mount.IndexOf("public void Tick(float dt)");
            int soundDecl = mount.IndexOf("private void PlayShootSound(", tickStart);
            Assert.That(tickStart, Is.GreaterThan(0), "EnemyWeaponMount.Tick() not found.");
            Assert.That(soundDecl, Is.GreaterThan(tickStart), "PlayShootSound() not found after Tick().");
            string tickBody = mount.Substring(tickStart, soundDecl - tickStart);

            int emptyPlans = tickBody.IndexOf("if (_plans.Count == 0) return;", System.StringComparison.Ordinal);
            Assert.That(emptyPlans, Is.GreaterThan(0), "the empty-plan early-out must survive.");

            int soundScope = tickBody.IndexOf("Region(\"brain.weapons.sound\"", System.StringComparison.Ordinal);
            int soundCall = tickBody.IndexOf("PlayShootSound(hold);", System.StringComparison.Ordinal);
            Assert.That(soundScope, Is.GreaterThan(emptyPlans),
                "brain.weapons.sound must open AFTER the empty-plan early-out, or 8437 idle mount "
                + "ticks dilute the per-call figure.");
            Assert.That(soundCall, Is.GreaterThan(soundScope), "PlayShootSound must sit inside its scope.");

            int spawnScope = tickBody.IndexOf("Region(\"brain.weapons.spawn\"", System.StringComparison.Ordinal);
            int spawnCall = tickBody.IndexOf("SpawnFromPlans(_plans);", System.StringComparison.Ordinal);
            Assert.That(spawnScope, Is.GreaterThan(emptyPlans),
                "brain.weapons.spawn must open AFTER the empty-plan early-out, for the same reason.");
            Assert.That(spawnCall, Is.GreaterThan(spawnScope), "SpawnFromPlans must sit inside its scope.");
        }

        /// <summary>
        /// The tick cost must be gated on tick frames only. <c>simTick_ms</c> is written as 0.0 on
        /// every frame that ticked nothing, so its pooled median is a blend of "one tick" and "no
        /// tick" — and an uncapped build renders many frames per tick, which moves that blend
        /// without touching the tick at all.
        /// </summary>
        [Test]
        public void PerfCheck_GatesTheTickCostOnTickFramesOnly()
        {
            string py = ReadTool("perfcheck.py");

            Assert.That(py, Does.Contain("def tick_rows(self, rows=None):"),
                "the tick-only filter must be a named read, not inlined at each call site.");
            Assert.That(py, Does.Contain("if r.get(\"ticksDelta\", 0.0) > 0.0]"),
                "the filter must be ticksDelta > 0 — that is the only column that says a tick ran.");

            // The gate itself, and that it is fed the filtered rows rather than the pooled ones.
            int gate = py.IndexOf("b_ticks = base.tick_rows()", System.StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThan(0), "the tick-only regression gate must exist.");
            int gateEnd = py.IndexOf("b_gc = base.column_stats", gate);
            Assert.That(gateEnd, Is.GreaterThan(gate), "the gate must sit before the GC block.");
            string gateBody = py.Substring(gate, gateEnd - gate);
            // The name is composed (`col + "_tick_p50"`), so the literal does not exist in the source
            // — the composed name is pinned by the self-test control below, and here by the two
            // halves that make it.
            Assert.That(gateBody, Does.Contain("check_metric(col + \"_tick_p50\""),
                "the gated metric must be named for what it measures.");
            Assert.That(gateBody, Does.Contain("\"simTick_ms\""),
                "simTick_ms must be one of the gated columns.");
            Assert.That(gateBody, Does.Contain("base.column_stats(col, b_ticks)"),
                "the gate must read the tick-only rows; the pooled column is what it exists to replace.");
            Assert.That(gateBody, Does.Contain("res.warn("),
                "a pair with too few tick frames must say so, not silently report OK.");

            Assert.That(py, Does.Contain("\"regress/simTick_ms_tick_p50\""),
                "the self-test control must name the composed assertion, which is what proves the "
                + "name is built the way the gate builds it.");

            Assert.That(py, Does.Contain("neg_reg_tick_only"),
                "the self-test needs a control that moves simTick_ms WITHOUT moving simFrame_ms, or "
                + "the new gate is indistinguishable from the old one.");
            Assert.That(py, Does.Contain("--- tick-only metrics (frames with ticksDelta > 0) ---"),
                "the report must print the tick-only table beside the pooled one.");
        }
        /// <summary>
        /// Phases must be driven by simulation ticks across all three languages, and the tick budget
        /// must reach the player through the orchestrator.
        /// </summary>
        /// <remarks>
        /// The defect this pins is a measurement one, not a crash: at ~290 fps uncapped the old
        /// 780-frame steady window covered 3.2 s instead of 13 s, so each phase caught a different
        /// second of the turret-vs-merc shootout and <c>batches</c>/<c>setPassCalls</c> "regressed" by
        /// +27..+64 on an identical 2402-renderer room. A phase budget in ticks is the same slice of
        /// game time at any frame rate, which is the only way an A/B over a live room can mean
        /// anything.
        /// </remarks>
        [Test]
        public void PerfScenario_PhasesAreTickPacedAndTheBudgetReachesThePlayer()
        {
            string scenario = Read("Core/Profiling/PfePerfScenario.cs");
            string ps1 = ReadTool("Run-PerfCheck.ps1");
            string py = ReadTool("perfcheck.py");

            // Every budgeted phase must go through PhaseElapsed. The old form compared _phaseFrames
            // against a frame count, which is exactly what shrinks as FPS rises.
            Assert.That(scenario, Does.Contain("bool PhaseElapsed(int phase)"),
                "the phase predicate must exist and be shared.");
            foreach (string phase in new[] { "Warmup", "Idle", "Move", "Fire", "Transition" })
            {
                Assert.That(scenario, Does.Contain("PhaseElapsed(PhasePerf" + phase + ")"),
                    phase + " must advance on PhaseElapsed, not on a raw frame count.");
            }
            Assert.That(scenario, Does.Not.Contain("_phaseFrames >= _warmupFrames"),
                "a phase still comparing _phaseFrames directly is frame-paced and will shrink as FPS rises.");
            Assert.That(scenario, Does.Not.Contain("_phaseFrames >= _idleFrames"),
                "a phase still comparing _phaseFrames directly is frame-paced.");
            Assert.That(scenario, Does.Not.Contain("_phaseFrames >= _fireFrames"),
                "a phase still comparing _phaseFrames directly is frame-paced.");

            // A negative sentinel must survive, or an explicit "-WarmupTicks 0" (a firefight run that
            // starts measuring at room entry) collapses into the same thing as "not specified".
            Assert.That(scenario, Does.Contain("const int NoTickBudget = -1;"),
                "0 is a valid tick budget; 'absent' needs its own sentinel.");
            Assert.That(scenario, Does.Contain("static int ClampTickBudget(int value)"),
                "the sentinel must be preserved through clamping.");

            // The window each phase covered has to be published, or perfcheck cannot tell a truncated
            // phase from a complete one and cannot refuse a mismatched A/B.
            Assert.That(scenario, Does.Contain("pacing_mode = "), "pacing_mode must be in the sidecar.");
            Assert.That(scenario, Does.Contain("phase_truncated = "),
                "a phase that hit the frame ceiling must be named, not silently accepted.");
            Assert.That(scenario, Does.Contain("phase_ticks_"), "per-phase tick counts must be published.");
            Assert.That(scenario, Does.Contain("FreezeAiArg"),
                "the quiet-population switch must exist (see the two standard recipes).");

            // Orchestrator -> player. Without this the tick args are unreachable from the only entry
            // point anyone uses.
            Assert.That(ps1, Does.Contain("'-pfe-perf-warmup-ticks'"),
                "Run-PerfCheck.ps1 must forward the warmup tick budget.");
            Assert.That(ps1, Does.Contain("'-pfe-perf-freeze-ai'"),
                "Run-PerfCheck.ps1 must forward the quiet-population switch.");
            Assert.That(ps1, Does.Contain("[ValidateSet('ticks', 'frames')]"),
                "the pacing mode must be selectable, so legacy runs stay reproducible.");

            // Checker side: the gate that refuses a mixed-pacing A/B.
            Assert.That(py, Does.Contain("\"compare/pacing\""),
                "perfcheck.py must refuse an A/B whose two runs paced their phases differently.");
            Assert.That(py, Does.Contain("PHASE_WINDOW_NAMES"),
                "the per-phase windows must be enumerated in one place.");
        }
    }
}
