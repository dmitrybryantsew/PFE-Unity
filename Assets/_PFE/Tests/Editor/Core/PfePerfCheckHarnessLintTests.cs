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
    }
}
