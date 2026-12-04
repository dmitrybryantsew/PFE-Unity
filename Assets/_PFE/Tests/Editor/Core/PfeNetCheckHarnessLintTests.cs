using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Wiring lints for the LAN multiplayer harness — <c>PfeNetCheck</c>, the <c>netcheck</c> phase
    /// machine in <c>PfeScenarioTest</c>, and <c>tools/netcheck</c>.
    ///
    /// <para><b>Why lints, again.</b> Everything this harness does needs two running players on a
    /// network socket, so nothing it does can execute in this offline harness. What <i>can</i> go
    /// wrong without a single compile error is the wiring: a second recorder-arming site that makes
    /// the "armed before the handshake" claim false, a phase machine that judges a step whose
    /// precondition never held, a Python checker whose assertions drifted away from the keys the C#
    /// side actually writes, an orchestrator that starts players without the scenario hook. Each of
    /// those is a green run about nothing, and each is visible in the source.</para>
    ///
    /// <para><b>Every test here has an absent control.</b> A lint that only asserts presence passes on
    /// a file where the thing appears in the method it was <i>moved out of</i>. So each presence check
    /// below is paired with an assertion that the same call is <b>not</b> present somewhere it would
    /// be wrong — a second <c>Enable</c> site, the phase machine reading a default instead of a
    /// missing readback, the checker silently skipping a key.</para>
    /// </summary>
    [TestFixture]
    public class PfeNetCheckHarnessLintTests
    {
        private const string CheckRel = "Core/Profiling/PfeNetCheck.cs";
        private const string ScenarioRel = "Core/Profiling/PfeScenarioTest.cs";
        private const string ForensicsRel = "Core/Scripting/NetForensics.cs";
        private const string OverlayRel = "Core/Scripting/PlayerDebugEditorOverlay.cs";

        // The shipping session lives outside Assets/_PFE, so it is read through Root rather than
        // through Read(). It is the authority on what the panel rows actually contain.
        private const string SessionRel = "Assets/PfeNet/PfeReplicationSession.cs";

        /// <summary>Task 2.3 moved the panel's rows out of the session. The publish site, the row
        /// labels and the pump live here now; the session keeps a one-line delegation because Unity
        /// only calls <c>OnGUI</c> on the <c>MonoBehaviour</c>. Named NetPanel, not Overlay: the
        /// character debug overlay already owns that name in this fixture.</summary>
        private const string NetPanelRel = "Assets/PfeNet/PfeNetDebugOverlayRenderer.cs";

        private static string Root => SourceLint.ProjectRoot();

        private static string Read(string relative)
        {
            string full = Path.Combine(Root, "Assets", "_PFE", relative);
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        private static string ToolsDir => Path.Combine(Root, "tools", "netcheck");

        /// <summary>
        /// The shipping replication session, read with comments stripped and string literals kept.
        ///
        /// <para>Both halves are needed: comments must go or the file's prose would satisfy a lint
        /// that looks for a call, and the literals must stay because the <c>key=value</c> tokens the
        /// panel publishes <i>are</i> the data this fixture asserts on.</para>
        /// </summary>
        private static string ReadSession()
        {
            string full = Path.Combine(Root, SessionRel.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        private static string ReadOverlay()
        {
            string full = Path.Combine(Root, NetPanelRel.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        private static string ReadTool(string file)
        {
            string full = Path.Combine(ToolsDir, file);
            Assert.IsTrue(File.Exists(full), "Harness tool missing: " + full);
            return File.ReadAllText(full);
        }

        // ── The recorder may be armed in exactly two places, and they must differ. ─────────────

        [Test]
        public void Arm_HappensOnlyInTheCliHookAndTheTab()
        {
            // The tab arms it when a human clicks; the hook arms it before the session bootstraps.
            // A third site would make "recording started before the handshake" untrue for whoever
            // reads the dump, and a dump's whole value is that its timeline can be trusted.
            //
            // COUNTED per file, on the comment-stripped text. Both details are load-bearing:
            //
            //   - Counting rather than a set of file names, because a second call added to
            //     PfeNetCheck.cs itself keeps the name in the list and the original version of this
            //     test passed on it. The mutation harness caught that.
            //   - Stripping comments, because the file argues for its arming strategy in prose that
            //     names `NetForensics.Enable()`. Counting raw text made this lint insist on 4 sites
            //     when there are 2 -- a false red that would have been "fixed" by loosening the
            //     number, which is how a lint stops guarding anything.
            int sites = 0;
            var files = new System.Collections.Generic.List<string>();
            foreach (string file in Directory.GetFiles(Path.Combine(Root, "Assets"), "*.cs",
                         SearchOption.AllDirectories))
            {
                if (file.Replace('\\', '/').Contains("/Tests/")) continue;
                string text = SourceLint.StripCommentsAndStrings(File.ReadAllText(file));
                int n = Regex.Matches(text, Regex.Escape("NetForensics.Enable(")).Count;
                if (n > 0)
                {
                    sites += n;
                    files.Add(Path.GetFileName(file) + "(" + n + ")");
                }
            }

            Assert.AreEqual(2, sites,
                "NetForensics may be armed in exactly two places (the CLI hook and the F2 tab). Found: " +
                string.Join(", ", files));
            CollectionAssert.Contains(files, "PfeNetCheck.cs(1)");
            CollectionAssert.Contains(files, "PlayerDebugEditorOverlay.cs(1)");
        }

        [Test]
        public void Arm_RunsBeforeTheScenarioAndTheSession()
        {
            string check = Read(CheckRel);
            string hook = SourceLint.MethodBody(check, "static void Hook()");

            // The attribute sits above the signature, so it is NOT in the brace-matched body. Pin the
            // pair instead: a hook whose attribute was changed to BeforeSceneLoad keeps the same body
            // and would otherwise pass, while arming before any scene exists repairs nothing.
            Assert.That(check, Does.Contain("[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]"),
                "The arming hook has to run on scene load, which is the only point that is before the " +
                "session's first snapshot and after a player build will accept a runtime hook at all.");
            Assert.That(check, Does.Contain("static void Hook()"),
                "The attribute alone proves a hook exists, not that it is this one.");
            AssertAbsent(check, "BeforeSceneLoad",
                "BeforeSceneLoad would arm the recorder before the scene and therefore before the " +
                "session this recorder exists to observe has been created.");
            // Arm() is called from Configure, which runs synchronously inside AddComponent -- Start is
            // deferred a frame, and a frame is after the session may already have bootstrapped.
            Assert.That(hook, Does.Contain("check.Configure(args, tag);"),
                "The hook must configure the component directly: Start is deferred to the next frame, " +
                "and the next frame is after the session may already have bootstrapped.");
            AssertAbsent(hook, "Start(",
                "The hook must not depend on Start(). It runs a frame after AddComponent and would " +
                "miss the handshake this recorder exists to capture.");

            Assert.That(SourceLint.MethodBody(check, "void Configure(string[] args, string tag)"),
                Does.Contain("Arm();"),
                "Configure must arm the recorder rather than merely record the flag.");
            AssertAbsent(SourceLint.MethodBody(check, "void Configure(string[] args, string tag)"),
                "NetForensics.Enable(",
                "Configure must delegate to Arm(), so there is one arming site inside this file.");
        }

        // ── The phase machine: no verdict without its precondition. ──────────────────────────────

        [Test]
        public void Phases_CannotBeJudgedOnAbsentReadbacks()
        {
            string scenario = Read(ScenarioRel);
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");

            // Every gate names the readback it waits on. These are presence pins, and each pairs with
            // the absence pin below: a gate that reads `>= 0` would be satisfied by the sentinel that
            // means "the session never published this".
            Assert.That(advance, Does.Contain("rb.Ticks > 0"),
                "The connect phase must wait for a real tick, not for the object to exist.");
            Assert.That(advance, Does.Contain("rb.SnapshotsThisRoom > 0 && rb.LocalProjected > 0"),
                "The baseline phase needs BOTH an applied snapshot and a local projection: without the " +
                "second, a later 'no enemies' is explained by the projection never starting.");
            Assert.That(advance, Does.Contain("rb.RoomApplied > _netRoomBefore"),
                "The room phase must compare against the count when the request went out. `> 0` would " +
                "pass on a machine that had already applied someone else's transition.");
            Assert.That(advance, Does.Contain("rb.SyncedUnits > 1 && rb.HostUnitsSeen > 0"),
                "The enemy phase needs more than one stamped unit (the local player is one) AND at " +
                "least one host unit record; either alone is true on a run where nothing replicated.");
        }

        [Test]
        public void Readbacks_UseASentinelRatherThanADefault()
        {
            string scenario = Read(ScenarioRel);
            string init = MethodBodyOrFail(scenario, "NetReadbacks ReadNetReadbacks()");

            // The initialiser is the whole of this test: -1 for every field, so "the session has not
            // published it" is distinguishable from "the session published zero". A 0 here would make
            // the gates above satisfiable by a process whose session never initialised.
            Assert.That(init, Does.Contain("Ticks = -1"),
                "An unpublished readback must read as absent, not as zero.");
            Assert.That(init, Does.Contain("LocalProjected = -1"));
            Assert.That(init, Does.Contain("SyncedUnits = -1"));
            Assert.That(init, Does.Contain("RoomApplied = -1"));
            AssertAbsent(init, "Ticks = 0",
                "A default of zero is the shape that lets a missing readback read as a healthy one.");

            // The sentinel only means anything if no gate compares it as a number. `Ticks >= 0 && Ticks > 0`
            // is the pattern that makes "unpublished" fail the first half -- the second half alone would
            // be false for -1 and true for 0, so it cannot tell the two apart.
            Assert.That(SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)"),
                Does.Contain("rb.Ticks >= 0 && rb.Ticks > 0"),
                "The first gate must reject the -1 sentinel explicitly; `> 0` alone lets a process that " +
                "never initialised a session report 'connected' as soon as the field defaults to 0.");
        }

        [Test]
        public void Phases_RecordAFailureInsteadOfThrowing()
        {
            string scenario = Read(ScenarioRel);
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("Fail(\"connect\""),
                "A connect timeout must be recorded with the step name, so the artifact says where the " +
                "run stopped instead of ending in an empty CSV.");
            Assert.That(advance, Does.Contain("Fail(\"enemies\""),
                "The enemy timeout is the assertion's own diagnosis and must survive into the artifact.");
            AssertAbsent(advance, "throw ",
                "A throw unwinds past the CSV writer in Finish() and leaves no artifact at all.");

            // Which phases exist and what number each carries is a contract with netcheck.py, which
            // reads the CSV's last phase column and names the step. The numbers are pinned rather than
            // range-checked because they are the only thing distinguishing a netcheck CSV from a move
            // CSV, and a collision would make the two unattributable.
            Assert.That(scenario, Does.Contain("const int PhaseNetWait = 10;"));
            Assert.That(scenario, Does.Contain("const int PhaseNetDone = 15;"));
            Assert.That(scenario, Does.Contain("const int PhaseNetFailed = 16;"));
        }

        [Test]
        public void Checker_AgreesWithTheScenarioOnPhaseNumbers()
        {
            string scenario = Read(ScenarioRel);
            string checker = ReadTool("netcheck.py");

            // Both sides name these numbers. Reading them out of their own constants and comparing is
            // the only version of this check that survives a deliberate renumber: a hand-copied literal
            // in the fixture would keep agreeing with itself after both files changed.
            int done = PhaseValue(scenario, "PhaseNetDone");
            int failed = PhaseValue(scenario, "PhaseNetFailed");

            Assert.That(done, Is.EqualTo(ConstValue(checker, "PHASE_DONE")),
                "PhaseNetDone and PHASE_DONE must be the same number: the checker decides 'completed' " +
                "from the CSV's phase column, and the scenario decides it from this constant.");
            Assert.That(failed, Is.EqualTo(ConstValue(checker, "PHASE_FAILED")),
                "PhaseNetFailed and PHASE_FAILED must be the same number, for the same reason.");

            Assert.That(done, Is.Not.EqualTo(failed), "A done and a failed phase cannot share a number.");
            Assert.That(done, Is.GreaterThan(9),
                "The net phases start at 10 so a netcheck CSV is distinguishable from a move CSV by " +
                "the phase column alone.");
        }

        [Test]
        public void NetCheck_IsAScriptNotASideEffectOfTheMoveTest()
        {
            string scenario = Read(ScenarioRel);
            string tick = SourceLint.MethodBody(scenario, "void Tick()");

            Assert.That(tick, Does.Contain("if (_netCheck)"),
                "netcheck must branch out of Tick before the move phases run: it presses no key and " +
                "takes no shot, so a movement verdict would be a harness fault reported as a finding.");
            Assert.That(tick, Does.Contain("NetCheckTick();"));

            string configure = SourceLint.MethodBody(scenario, "void Configure(string[] args)");
            Assert.That(configure, Does.Contain("wantsMove = false"),
                "Selecting netcheck must switch the move script OFF; two scripts in one run produce a " +
                "CSV whose phase column cannot be read as either.");
            Assert.That(configure, Does.Contain("wantsShots = false"),
                "A headless back buffer says nothing about the wire.");
        }

        // ── The report's machine block is what the checker reads. ───────────────────────────────

        [Test]
        public void Report_CarriesEveryKeyTheCheckerRequires()
        {
            string forensics = Read(ForensicsRel);
            string scalars = SourceLint.MethodBody(forensics, "private static void AppendScalars(StringBuilder text)");

            // Each of these is read by netcheck.py by name. A rename here without a rename there is a
            // checker failure on a healthy build, which trains the reader to ignore red.
            foreach (string key in new[]
                     {
                         "scalar.report_version", "scalar.role", "scalar.recording_s",
                         "scalar.events_ever", "scalar.host_units", "scalar.local_units",
                         "scalar.shared_units", "counter.",
                     })
            {
                Assert.That(scalars, Does.Contain(key),
                    "netcheck.py reads `" + key + "` and a missing key is a hard failure there, so " +
                    "the report must keep emitting it.");
            }

            Assert.That(forensics, Does.Contain("AppendFactScalars(text, facts);"),
                "The session's own readbacks (projTick, localProj, roomTx) must be promoted to " +
                "scalars too, or the checker would have to scrape the session's English.");
        }

        [Test]
        public void Checker_RequiresTheKeysRatherThanToleratingThem()
        {
            string checker = ReadTool("netcheck.py");

            Assert.That(checker, Does.Contain("REQUIRED_REPORT_SCALARS"),
                "The checker must name its required keys; a lenient reader of a schema-less file is " +
                "how a check starts voting on files it does not understand.");
            Assert.That(checker, Does.Contain("def self_test("),
                "Every assertion needs a negative control, or a green run means nothing.");
            Assert.That(checker, Does.Contain("did NOT fail"),
                "The self-test must report a control that failed to fail, by name.");
            AssertAbsent(checker, "except KeyError:\n            pass",
                "Swallowing a missing sidecar key would turn every assertion that depends on it " +
                "vacuous.");

            // The sidecar schema the C# writer emits and the one the checker demands have to agree
            // key-for-key, otherwise a rename on one side is a silent failure on the other. The list is
            // parsed out of REQUIRED_STATUS_KEYS rather than retyped, so this test cannot go stale by
            // agreeing with its own copy of the list.
            string check = Read(CheckRel);
            string status = SourceLint.MethodBody(check, "string BuildStatus(string reason)");
            var required = RequiredStatusKeys(checker);

            Assert.That(required.Length, Is.GreaterThanOrEqualTo(14),
                "REQUIRED_STATUS_KEYS parsed as " + required.Length + " keys; the parser or the list " +
                "changed and this cross-check would otherwise pass on an empty set.");

            foreach (string key in required)
            {
                // Two emission shapes are legal: a literal line (`"schema = 1"`) and a concatenation
                // (`"tag = " + value`). Matching only the second would fail on a required key that IS
                // present, which is a false red -- the mirror of the false green this pair of
                // assertions exists to prevent.
                bool emitted = status.Contains("text.AppendLine(\"" + key + " = \"")
                               || status.Contains("text.AppendLine(\"" + key + " = ");

                Assert.IsTrue(emitted,
                    "netcheck.py requires the sidecar key `" + key + "`, so PfeNetCheck must emit it on " +
                    "its own AppendLine. A required key the writer never produces is a red verdict on a " +
                    "healthy build.");
            }
        }

        [Test]
        public void Orchestrator_StartsTheScenarioHookAndRefusesAStalePlayer()
        {
            string script = ReadTool("Run-NetCheck.ps1");

            Assert.That(script, Does.Contain("'-pfe-scenario', 'netcheck'"),
                "Without the scenario hook there is no CSV, no phase verdict and no watchdog exit.");
            Assert.That(script, Does.Contain("'-pfe-net-forensics'"),
                "Without the arming hook the recorder is never enabled and every dump would be empty.");
            Assert.That(script, Does.Contain("WaitForExit"),
                "A player left running holds the port for the next run and the harness loses its exit.");
            Assert.That(script, Does.Contain("$SkipStaleCheck"),
                "Running against a build older than the source is the one failure mode that produces " +
                "a confident green about code that no longer exists; it must be an explicit override.");
        }

        // ── The seam the first version of this harness got wrong ────────────────────────────────
        // Everything below pins a fault that every earlier test in this file passed, because the
        // tests and the code shared the same wrong assumption. Each one is a fact about the REAL
        // engine or the REAL session, not about the harness's own vocabulary.

        [Test]
        public void Panel_PublishesFromUpdateAndNotOnlyFromOnGUI()
        {
            // OnGUI does not run under -batchmode -nographics. The rebuild-and-publish block used to
            // live inside it, so a headless player published zero rows, every readback stayed at its
            // -1 sentinel, and the phase machine timed out against a session that was working.
            string session = ReadSession();
            string overlay = ReadOverlay();
            string pump = SourceLint.MethodBody(overlay, "internal void PumpOverlayRows()");

            Assert.That(pump, Does.Contain("NetReplicationDebugPanel.Publish("),
                "Publish must happen in PumpOverlayRows, which Update calls.");

            Assert.That(SourceLint.MethodBody(session, "private void Update()"),
                Does.Contain("Overlay.PumpOverlayRows();"),
                "Update is the only per-frame callback that runs headless; without this call a " +
                "batchmode player publishes nothing at all.");

            Assert.That(SourceLint.MethodBody(session, "private void OnGUI()"),
                Does.Contain("Overlay.OnGUI();"),
                "OnGUI must go through the same pump, or an interactive player and a headless one " +
                "would publish from two different implementations.");
            Assert.That(SourceLint.MethodBody(overlay, "internal void OnGUI()"),
                Does.Contain("PumpOverlayRows();"),
                "The renderer's OnGUI must pump too: it is the only caller left on the drawing side.");

            // And nothing else may publish: a second Publish site would be a second definition of
            // what the panel says.
            int publishes = Regex.Matches(
                SourceLint.StripCommentsAndStrings(overlay),
                Regex.Escape("NetReplicationDebugPanel.Publish(")).Count;
            Assert.AreEqual(1, publishes,
                "Exactly one site may publish the rows. Found " + publishes + ".");
            Assert.That(SourceLint.StripCommentsAndStrings(session),
                Does.Not.Contain("NetReplicationDebugPanel.Publish("),
                "Absent control: the session must delegate rather than keep a second publisher.");
        }

        [Test]
        public void Scenario_WritesWhereTheOrchestratorLooks()
        {
            // The CSV defaulted to persistentDataPath, which is ONE directory shared by every process
            // of this build. Host and client wrote into it together and the run directory stayed
            // empty, so the checker reported "no scenario_*.csv" for both sides on every run.
            string scenario = Read(ScenarioRel);
            string dumpDir = SourceLint.MethodBody(scenario, "string DumpDirectory()");

            Assert.That(dumpDir, Does.Contain("_dirOverride"),
                "DumpDirectory must honour the override before falling back to the per-machine folder.");

            // The exact guard, not merely the mention. `if (false) return _dirOverride;` still
            // mentions the field and still compiles, so a presence check on the name alone survived
            // the mutation that restored the original bug.
            Assert.That(dumpDir, Does.Contain("if (!string.IsNullOrEmpty(_dirOverride)) return _dirOverride;"),
                "The override must be the FIRST thing DumpDirectory consults, guarded by a real check.");
            Assert.That(scenario, Does.Contain("DirArg = \"-pfe-scenario-dir\""),
                "The flag the orchestrator passes has to exist.");
            Assert.That(SourceLint.MethodBody(scenario, "void Configure(string[] args)"),
                Does.Contain("_dirOverride = StringArg(args, DirArg, null)"),
                "Configure must read it; a flag that is declared but never parsed is the same as none.");

            string script = ReadTool("Run-NetCheck.ps1");
            int sites = Regex.Matches(script, Regex.Escape("'-pfe-scenario-dir'")).Count;
            Assert.AreEqual(2, sites,
                "Both sides need their own scenario directory. Found " + sites + " site(s).");
        }

        [Test]
        public void Gates_AreRoleAware()
        {
            // The baseline gate required a RECEIVED snapshot, and the enemy gate required host unit
            // records. A host receives neither by construction, so it could never leave either phase
            // and timed out on every run - while the client passed. One gate cannot serve both roles.
            string advance = SourceLint.MethodBody(Read(ScenarioRel), "void AdvanceNetCheck(NetReadbacks rb)");

            // The decision itself must be the role, at the point of the decision. Counting `rb.IsHost`
            // occurrences is not enough: `bool baselineMet = false && rb.IsHost` still contains the
            // token twice and still reads as a role branch while being role-blind - that mutation
            // survived the first version of this test.
            Assert.That(advance, Does.Contain("bool baselineMet = rb.IsHost"),
                "The baseline gate must choose its condition BY ROLE. A host never receives a " +
                "snapshot, so the client's condition can never be satisfied there.");
            Assert.That(advance, Does.Contain("bool enemiesMet = rb.IsHost"),
                "The enemy gate must choose its condition by role for the same reason in reverse: a " +
                "host never receives a unit record, so `HostUnitsSeen` is 0 on a healthy host.");

            Assert.That(advance, Does.Contain("rb.LocalProjected > 0 && rb.Peers > 0"),
                "The host's baseline is its own projection plus a bound peer; it never receives a " +
                "snapshot, so the client's condition is unsatisfiable there.");
            Assert.That(advance, Does.Contain("rb.ProjectedUnits >= 1"),
                "The host's enemy evidence is a projected peer unit; it never receives a unit record.");

            // The client's half must survive the edit - a role branch that replaced both sides with
            // the host's test would satisfy the two assertions above and break the client.
            Assert.That(advance, Does.Contain("rb.SyncedUnits > 1 && rb.HostUnitsSeen > 0"),
                "The client's enemy gate must still require a mirrored unit AND a host record.");
            Assert.That(advance, Does.Contain("rb.SnapshotsThisRoom > 0 && rb.LocalProjected > 0"),
                "The client's baseline must still require an applied snapshot.");
        }

        [Test]
        public void HostUnitsSeen_ComesFromTheRecorder()
        {
            // `Pick(row, "host", ...)` read a token the panel has never emitted, so the value stayed
            // at its -1 sentinel forever and the enemy phase could not be satisfied on any run.
            string scenario = Read(ScenarioRel);
            string read = SourceLint.MethodBody(scenario, "NetReadbacks ReadNetReadbacks()");

            Assert.That(read, Does.Contain("rb.HostUnitsSeen = NetForensics.HostUnitCount"),
                "The host-unit count is the recorder's own number; read it from the recorder.");
            AssertAbsent(read, "Pick(row, \"host\"",
                "A panel token named `host` has never been published - `hostRooms=` and `source=host` " +
                "exist, and a token-boundary match on `host` is not either of them.");
        }

        [Test]
        public void PhaseRow_IsWrittenAfterTheAdvance()
        {
            // The row was written before AdvanceNetCheck, so the frame that reached the verdict wrote
            // the phase it was LEAVING. The CSV's last row therefore never said 15, and "did this run
            // finish" answered no on every healthy run.
            string tick = SourceLint.MethodBody(Read(ScenarioRel), "void NetCheckTick()");

            int advance = tick.IndexOf("AdvanceNetCheck(rb)", System.StringComparison.Ordinal);
            int record = tick.IndexOf("_phase[_frame] = _netPhase;", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(advance, 0, "NetCheckTick no longer advances the phase.");
            Assert.GreaterOrEqual(record, 0, "NetCheckTick no longer records the phase.");
            Assert.Greater(record, advance,
                "The phase must be recorded AFTER it is advanced. Recording first puts the phase the " +
                "run is leaving into the row, so the verdict frame is written as hold and the file " +
                "closes without ever saying done.");
        }

        [Test]
        public void Checker_OnlyRequiresKeysThePanelEmits()
        {
            // The generic guard for the whole class of bug: a required `row.*` key that no build
            // publishes. `row.message` was on the client list because the synthetic fixture emitted
            // it, so the checker and the fixture agreed with each other and disagreed with the player.
            string pump = SourceLint.MethodBody(ReadOverlay(), "internal void PumpOverlayRows()");
            var emitted = EmittedKeys(pump);

            Assert.That(emitted.Count, Is.GreaterThan(40),
                "Parsed only " + emitted.Count + " keys from the panel; the extractor broke and this " +
                "test would otherwise pass on an empty set.");

            string checker = ReadTool("netcheck.py");
            var required = new System.Collections.Generic.List<string>();
            foreach (string name in new[] { "HOST_ONLY_STATUS_KEYS", "CLIENT_ONLY_STATUS_KEYS" })
            {
                required.AddRange(RequiredKeysOf(checker, name));
            }

            Assert.That(required.Count, Is.GreaterThanOrEqualTo(7),
                "Parsed " + required.Count + " required row keys; the parser or the lists changed.");

            foreach (string key in required)
            {
                if (!key.StartsWith("row.", System.StringComparison.Ordinal)) continue;
                string token = key.Substring("row.".Length);
                Assert.IsTrue(emitted.Contains(token),
                    "netcheck.py requires `" + key + "`, but no panel row emits `" + token +
                    "=`. A required key the session never publishes is a red verdict on a healthy run.");
            }
        }

        [Test]
        public void Sidecar_DoesNotLetALaterRowOverwriteAKey()
        {
            // `live=` is published on three different rows (units, bodies, projectiles) and
            // `applied=` on five. Last-wins therefore reported the projectile count under the name of
            // the unit count, and a checker reading `row.live` got a number from a row it never asked
            // about.
            string check = Read(CheckRel);
            string body = SourceLint.MethodBody(check, "void AppendRowKeys(StringBuilder text, string row, HashSet<string> seen)");

            Assert.That(body, Does.Contain("seen.Add(key)"),
                "The writer must remember which keys it has emitted.");
            Assert.That(body, Does.Contain("if (seen.Add(key))"),
                "A key must be written only the first time it appears; first wins, later rows do not " +
                "overwrite.");
        }

        [Test]
        public void Role_UnknownIsItsOwnWord()
        {
            // The old ternary mapped a process with no role onto "client", so a host whose session
            // failed to initialise produced a sidecar claiming to be the client - and the checker's
            // "files on the wrong side?" diagnosis pointed at the run directory instead of at the
            // session that never started.
            string check = Read(CheckRel);

            Assert.That(check, Does.Contain("static string RoleName(NetForensicsRole role)"),
                "Role naming must be explicit about the three cases.");
            Assert.That(check, Does.Contain("RoleName(NetForensics.Role)"),
                "The sidecar must use it.");
            AssertAbsent(check, "== NetForensicsRole.Host ? \"host\" : \"client\"",
                "A two-way ternary silently classifies Unknown as client.");

            string roleName = SourceLint.MethodBody(check, "static string RoleName(NetForensicsRole role)");
            Assert.That(roleName, Does.Contain("return \"unknown\""),
                "Unknown has to be spelled out, not folded into one of the two real roles.");
        }

        [Test]
        public void Orchestrator_RejectsATimeBudgetSmallerThanThePhaseSum()
        {
            // The scenario stops at its run-level cap whether or not the gates held, so a cap below
            // the sum of the phase timeouts converts every stall into "ended mid-phase" and throws
            // away the named failure. This used to be a FRAME budget; frames stopped meaning seconds
            // the moment the host turned out to run at ~500 FPS.
            string script = ReadTool("Run-NetCheck.ps1");

            Assert.That(script, Does.Contain("$phaseBudget"),
                "The orchestrator must compute the phase budget in seconds.");
            Assert.That(script, Does.Contain("if ($ClientTotalSeconds -lt $phaseBudget)"),
                "and refuse a client cap below it.");
            Assert.That(script, Does.Contain("$HostTotalSeconds -lt $hostNeeded"),
                "and refuse a host cap that does not outlive the client.");

            // The host starts earlier and finishes later than the client by construction, so a host
            // budget equal to the client's is already too small: the client boots after the delay
            // and the host then waits for it to leave. The requirement is the client's WHOLE budget
            // plus the launch delay, not merely the sum of the phase timeouts - the client may
            // legitimately spend all of it.
            Assert.That(script, Does.Contain("$hostNeeded = $ClientDelaySeconds + $ClientTotalSeconds"),
                "The host budget has to be derived from the client's whole run plus its launch delay.");

            // The frame-counted knobs are gone. A stray `-pfe-scenario-net-connect-timeout` would be
            // silently ignored by the scenario, which reads seconds, and the run would use defaults.
            AssertAbsent(script, "-pfe-scenario-net-connect-timeout",
                "The scenario reads seconds; a frame timeout argument is silently ignored.");
            AssertAbsent(script, "-pfe-scenario-net-hold'",
                "The hold is a duration, not a frame count.");
            Assert.That(script, Does.Contain("-pfe-scenario-net-connect-seconds"),
                "The seconds flag is the one the scenario actually parses.");
            Assert.That(script, Does.Contain("-pfe-scenario-net-total-seconds"),
                "Each side needs its own run-level cap: the host's is larger than the client's.");
        }

        // ── Frames are not a duration unless something caps the frame rate. ───────────────────────

        [Test]
        public void FrameRateIsCappedSoFrameCountsMeanSomething()
        {
            // FishNet's NetworkManager sets targetFrameRate from `FrameRate`, defaulting to
            // MAXIMUM_FRAMERATE = 500, and the UNITY_SERVER clamp is compiled out of a Development
            // player. So the host ran at ~500 FPS while the client booted for 5 seconds, and a
            // "600 frame" baseline timeout was 1.2 seconds - the host gave up before the client
            // existed. Nothing about that is visible in a phase count.
            string check = Read(CheckRel);

            Assert.That(check, Does.Contain("public const int HarnessFrameRate = 60"),
                "The cap has to be a named constant, because the scenario derives its array budget " +
                "from it - two copies of 60 would drift.");

            // One implementation, because both halves of the harness need it and a second copy of the
            // guard would drift from this one.
            string enforce = SourceLint.StripCommentsAndStrings(
                SourceLint.MethodBody(check, "public static void EnforceFrameRate()"));
            Assert.That(enforce, Does.Contain("Application.targetFrameRate = HarnessFrameRate"),
                "EnforceFrameRate must apply the cap.");
            Assert.That(enforce, Does.Contain("if (Application.targetFrameRate != HarnessFrameRate)"),
                "and the assignment has to be guarded by a comparison that can actually be true - a " +
                "presence check alone is satisfied by an assignment behind `if (false)`.");
            Assert.That(enforce, Does.Contain("QualitySettings.vSyncCount = 0"),
                "vSync overrides targetFrameRate on a windowed player; leaving it on makes the cap " +
                "advisory.");

            string configure = SourceLint.StripCommentsAndStrings(
                SourceLint.MethodBody(check, "void Configure(string[] args, string tag)"));
            Assert.That(configure, Does.Contain("EnforceFrameRate();"),
                "Configure must apply the cap before the session exists, so the rate is already " +
                "bounded when the handshake starts.");

            // The part a one-shot pin cannot do. NetworkManager.UpdateFramerate() writes
            // Application.targetFrameRate from its own FrameRate field every time a connection state
            // changes, so a cap applied at AfterSceneLoad is silently reverted to 500 on connect -
            // and the frame budgets are only meaningful after that point.
            string update = SourceLint.StripCommentsAndStrings(SourceLint.MethodBody(check, "void Update()"));
            Assert.That(update, Does.Contain("EnforceFrameRate();"),
                "PfeNetCheck must RE-ASSERT the cap every frame: FishNet overwrites it on connect, " +
                "and the comment above the call is not the call.");

            // The scenario's arrays are frame-indexed, so its size must be derived from the SECONDS
            // budget at that same rate - otherwise a longer budget runs off the end of the CSV.
            string scenario = Read(ScenarioRel);
            Assert.That(scenario, Does.Contain("PfeNetCheck.HarnessFrameRate"),
                "The scenario must size its per-frame arrays from the harness frame rate, not from " +
                "an unrelated -frames argument that knows nothing about the time budget.");
            Assert.That(scenario, Does.Contain("Mathf.CeilToInt(_netTotalSeconds * PfeNetCheck.HarnessFrameRate)"),
                "The array budget has to be the seconds budget converted at the cap.");

            // Both halves of the harness apply the cap. netcheck must not depend on the forensics
            // flag for its timing to be meaningful: -pfe-net-forensics arms PfeNetCheck, and a run
            // without it would otherwise be uncapped while its phase budget stayed in seconds.
            string scenarioConfigure = SourceLint.StripCommentsAndStrings(
                SourceLint.MethodBody(scenario, "void Configure(string[] args)"));
            Assert.That(scenarioConfigure, Does.Contain("PfeNetCheck.EnforceFrameRate();"),
                "The scenario must apply the same cap. Its phase budget is in seconds, so an " +
                "uncapped rate makes the row count per phase unbounded and machine-dependent.");

            // And re-assert it too: a client that is still booting when FishNet pins 500 keeps its
            // own frame budget honest only if the scenario loop re-pins it as well.
            string scenarioUpdate = SourceLint.StripCommentsAndStrings(
                SourceLint.MethodBody(scenario, "void Update()"));
            Assert.That(scenarioUpdate, Does.Contain("PfeNetCheck.EnforceFrameRate();"),
                "The scenario's Update must re-assert the cap too, or its own _totalFrames stops " +
                "meaning a duration the moment the session connects.");
        }

        [Test]
        public void PhaseTimeoutsAreSecondsNotFrames()
        {
            string scenario = Read(ScenarioRel);
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("UnityEngine.Time.unscaledTime - _netPhaseStartTime"),
                "The phase budget must be measured on the wall clock. A frame delta is only a " +
                "duration if something caps the frame rate, and nothing did.");
            AssertAbsent(advance, "_frame - _netPhaseFrame",
                "A frame delta as a timeout is what made the host give up after 1.2 seconds.");
            AssertAbsent(scenario, "_netPhaseFrame",
                "The frame stamp has to be gone entirely, not merely unused in one place.");
            AssertAbsent(scenario, "_netConnectTimeout",
                "A leftover frame timeout field is a second, silently wrong notion of the budget.");

            // Every comparison in the machine must be against a seconds field.
            foreach (string gate in new[]
                     {
                         "waited > _netConnectSeconds", "waited > _netBaselineSeconds",
                         "waited > _netEnemySeconds", "waited >= _netHoldSeconds"
                     })
            {
                Assert.That(advance, Does.Contain(gate),
                    "Missing seconds gate: " + gate + ". A phase with no seconds gate is a phase " +
                    "with no timeout, which reads as a hang rather than a failure.");
            }

            // Enter and Fail both reset the phase clock. A phase whose clock is never reset inherits
            // the previous phase's elapsed time and times out immediately.
            Assert.That(SourceLint.MethodBody(scenario, "void Enter(int phase)"),
                Does.Contain("_netPhaseStartTime = UnityEngine.Time.unscaledTime"),
                "Entering a phase must restart its clock.");
            Assert.That(SourceLint.MethodBody(scenario, "void Fail(string step, string detail)"),
                Does.Contain("_netPhaseStartTime = UnityEngine.Time.unscaledTime"),
                "A recorded failure must also stamp the clock, so the verdict frame is not judged " +
                "against the phase it replaced.");

            // The run-level cap is what bounds a host waiting for a peer that never leaves.
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");
            Assert.That(tick, Does.Contain("elapsed > _netTotalSeconds"),
                "A run-level wall-clock cap is the only bound on a host holding for its peer.");
            Assert.That(tick, Does.Contain("Fail(\"budget\""),
                "and it must be a named failure, so a hung run still says which phase it died in.");
        }

        [Test]
        public void RoomGate_IsRoleAwareOnBothSides()
        {
            // `applied` counts transitions the HOST has admitted for a peer - Apply() returns
            // immediately on a client - so a shared gate on it made every -RoomX/-RoomY run fail on
            // the client while the host passed. The same asymmetry as the baseline gate.
            string advance = SourceLint.MethodBody(Read(ScenarioRel), "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("bool roomMet = rb.IsHost"),
                "The room gate must choose its condition by role, like the baseline and enemy gates.");
            Assert.That(advance, Does.Contain("rb.RoomSent > _netRoomSentBefore"),
                "The client's evidence is its own send: it never applies a transition.");
            Assert.That(advance, Does.Contain("rb.RoomApplied > _netRoomBefore"),
                "The host's evidence is the transition it applied for that peer.");

            // Both baselines must be sampled BEFORE the request, or the gate compares a counter to
            // itself and can never move.
            Assert.That(advance, Does.Contain("_netRoomSentBefore = rb.RoomSent"),
                "The send baseline has to be captured when the request goes out.");
            Assert.That(advance, Does.Contain("_netRoomBefore = rb.RoomApplied"),
                "The applied baseline has to be captured at the same moment.");

            // And the client's counter must actually be read from the panel row that owns `sent=`.
            // `wire sent=` publishes the same key on a different row.
            string read = SourceLint.MethodBody(Read(ScenarioRel), "NetReadbacks ReadNetReadbacks()");
            Assert.That(read, Does.Contain("rb.RoomSent = Pick(row, \"sent\", rb.RoomSent)"),
                "The client's room gate is unsatisfiable unless `sent` is read from the roomTx row.");
        }

        [Test]
        public void Host_DoesNotLeaveWhileAPeerIsBound()
        {
            // A host quits 120 frames after joining, which tears the session down under a client
            // that is still running - the client then fails its own enemy phase for a reason that
            // has nothing to do with replication.
            string advance = SourceLint.MethodBody(Read(ScenarioRel), "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("bool peerGone = !rb.IsHost || rb.Peers <= 0"),
                "The hold phase must wait for the peer on a host and not on a client - a client has " +
                "no peers to wait for, and `Peers` is -1 there.");
            Assert.That(advance, Does.Contain("if (waited >= _netHoldSeconds && peerGone)"),
                "The hold must require BOTH the duration and the peer's departure; either alone " +
                "either quits early or never quits.");
            AssertAbsent(advance, "if (waited >= _netHoldSeconds) Enter(PhaseNetDone)",
                "The duration alone is the bug: it is satisfied while the peer is still connected.");
        }

        // ── Panel rows publish colliding keys; the readback must be row-scoped. ───────────────────

        [Test]
        public void Readbacks_ScopeCollidingKeysToTheirOwnRow()
        {
            // `live=` is published three times (the projector's live view count, the body list, the
            // projectile list) and `applied=`/`refused=` five. A last-wins scan recorded the
            // projectile count - 0 in a run with no projectiles - and only hit roomTx's `applied`
            // because of an ordering nobody agreed to keep.
            string read = SourceLint.MethodBody(Read(ScenarioRel), "NetReadbacks ReadNetReadbacks()");

            Assert.That(read, Does.Contain("row.StartsWith(\"projTick=\""),
                "`live` must be read only from the projector row, which is the one that publishes the " +
                "live unit-view count.");
            Assert.That(read, Does.Contain("row.StartsWith(\"roomTx \""),
                "`sent`/`applied`/`refused` must be read only from the roomTx row.");

            // Counted, so that a SECOND unguarded read of the same key is a failure rather than an
            // extra. Removing the guard leaves the count at one; adding a bare read takes it to two.
            Assert.AreEqual(1, Regex.Matches(read, Regex.Escape("Pick(row, \"live\"")).Count,
                "Exactly one `live` read, inside the projTick guard. A second one is a colliding " +
                "read, and it is the last one that wins.");
            Assert.AreEqual(1, Regex.Matches(read, Regex.Escape("Pick(row, \"applied\"")).Count,
                "Exactly one `applied` read: the roomTx row's. `interacts applied=` and `units " +
                "applied=` are different counters that happen to share the token.");
            Assert.AreEqual(1, Regex.Matches(read, Regex.Escape("Pick(row, \"refused\"")).Count,
                "Exactly one `refused` read, for the same reason.");
            Assert.AreEqual(1, Regex.Matches(read, Regex.Escape("Pick(row, \"sent\"")).Count,
                "`wire sent=` publishes the same token on another row.");

            // The keys that appear on exactly one row must still be read unconditionally, or the
            // readback goes blank the moment the row moves.
            Assert.That(read, Does.Contain("rb.Ticks = Pick(row, \"ticks\", rb.Ticks)"),
                "A unique key must not be row-gated: gating it makes the readback absent whenever " +
                "the panel reorders its rows.");
        }

        [Test]
        public void TeardownCounters_SurviveRelease()
        {
            // NetReplicationDebugPanel.Release() zeroes its statics when the session goes away, and
            // the destroy dump runs AFTER that - so reading the live statics at dump time recorded
            // panel_publishers = 0 on every run and the checker's check_armed failed on a harness that
            // had armed perfectly. The counters have to be cached while the session is still alive.
            string check = Read(CheckRel);
            // Strings are KEPT here: the assertions below name panel keys that live inside literals,
            // and the absence checks are still safe because a comment cannot satisfy Does.Contain.
            string status = SourceLint.StripCommentsKeepStrings(
                SourceLint.MethodBody(check, "string BuildStatus(string reason)"));

            AssertAbsent(status, "NetReplicationDebugPanel.PublisherCount",
                "The live publisher count is zero by the time the destroy dump runs.");
            AssertAbsent(status, "NetReplicationDebugPanel.LineCount",
                "Same for the live row count: Release() clears it before the dump.");
            Assert.That(status, Does.Contain("panel_publishers = \" + I(_peakPublishers)"),
                "The publisher count must come from the peak captured while the session was alive.");
            Assert.That(status, Does.Contain("panel_lines = \" + I(Rows().Count)"),
                "The row count must come from the cache, not from the released statics.");

            string refresh = SourceLint.StripCommentsAndStrings(SourceLint.MethodBody(check, "void RefreshRows()"));
            Assert.That(refresh, Does.Contain("if (publishers > _peakPublishers) _peakPublishers = publishers;"),
                "The peak has to be captured in the pump, which is the only place the session is still " +
                "publishing; a peak sampled at dump time is a peak of nothing.");

            // RoleLine() resolves the row cache through _instance, so clearing it first makes a
            // destroy-time dump write "no net session in this process" over a live session.
            string destroy = SourceLint.StripCommentsKeepStrings(
                SourceLint.MethodBody(check, "void OnDestroy()"));
            int dump = destroy.IndexOf("Dump(\"destroy\")", System.StringComparison.Ordinal);
            int cleared = destroy.IndexOf("_instance = null", System.StringComparison.Ordinal);
            Assert.IsTrue(dump >= 0, "OnDestroy must still dump on the way out.");
            Assert.IsTrue(cleared >= 0, "OnDestroy must still release the instance.");
            Assert.Less(dump, cleared,
                "The destroy dump must run BEFORE _instance is cleared: RoleLine() reads the row " +
                "cache through it, so the other order reports an empty process.");
        }

        [Test]
        public void RoomRequest_WaitsForTheBootDeclarationFirst()
        {
            // PublishLocalRoomTransition is id-change based, so every client sends exactly one
            // declaration when its local room first resolves - which can be seconds after the room
            // phase starts. Sampling the counter baseline before that declaration lands lets the boot
            // room satisfy the gate and reports a room change that never happened.
            string advance = SourceLint.MethodBody(Read(ScenarioRel), "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("bool bootSeen = rb.IsHost ? rb.RoomApplied >= 1 : rb.RoomSent >= 1"),
                "The request must wait until each side has observed the peer's boot declaration, or " +
                "the baseline is taken against a counter that is still about to move on its own.");

            int boot = advance.IndexOf("bool bootSeen", System.StringComparison.Ordinal);
            int baseline = advance.IndexOf("_netRoomBefore = rb.RoomApplied", System.StringComparison.Ordinal);
            Assert.IsTrue(boot >= 0 && baseline >= 0, "Both the precondition and the baseline must exist.");
            Assert.Less(boot, baseline,
                "The baseline is sampled after the precondition, never before - otherwise waiting for " +
                "the boot declaration is pointless because the counter has already been read.");

            // A boot declaration that never arrives is a named failure, not a silent pass or a hang.
            Assert.That(advance, Does.Contain("the peer's boot "),
                "and never observing it must fail with a message that says so.");
        }

        [Test]
        public void InvokeNative_ReturnsOneObjectAndNeverTheExitCodeAlone()
        {
            // The function returned `$LASTEXITCODE` after its native call had already written stdout
            // to the pipeline, so the "exit code" was an array whose first element was the output
            // line. `$rc -ne 0` filtered that to a truthy string and the self-test step failed on a
            // healthy checker. And it was called with two arguments against one parameter, which
            // bound `$argv = 'python'` and ran `python python`.
            string script = ReadTool("Run-NetCheck.ps1");

            Assert.That(script, Does.Contain("[pscustomobject]@{ Code ="),
                "The result must be one object, so output and exit status cannot be confused.");
            AssertAbsent(script, "return $LASTEXITCODE",
                "Returning the exit code from a function that already emitted the program's stdout " +
                "makes the return value an array.");
            AssertAbsent(script, "function Invoke-Native([string[]]$argv)",
                "The single-array parameter shape is what let a two-argument call bind wrongly.");
            AssertAbsent(script, "$argv[1..($argv.Length - 1)]",
                "That slice reverses to @($null, 'python') when one element is bound, running " +
                "`python python` instead of the checker.");

            // Every call site must go through the object, not the old shape.
            int calls = Regex.Matches(script, Regex.Escape("Invoke-Native ")).Count;
            Assert.GreaterOrEqual(calls, 2, "Expected at least the self-test and the verdict calls.");
            AssertAbsent(script, "Invoke-Native 'python'",
                "A positional string first argument means the two-argument shape is back.");
        }

        // ── Helpers ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <see cref="SourceLint.MethodBody"/> fails the test itself when the signature is missing, so
        /// this wrapper only exists to keep the call sites short.
        /// </summary>
        private static string MethodBodyOrFail(string source, string signature)
        {
            return SourceLint.MethodBody(source, signature);
        }

        /// <summary>
        /// The integer of a C# <c>const int Name = N;</c>. <b>Parsed by hand, not by regex, because
        /// this file is also read with comments stripped.</b> That is not a preference: a regex over the
        /// <i>stripped</i> text would see a declaration whose trailing <c>;</c> and any comment between
        /// <c>N</c> and <c>;</c> are spaces, and a regex over the raw text would happily match a
        /// commented-out copy of the constant that the code no longer has — the exact failure
        /// <see cref="SourceLint"/> was extracted to prevent.
        /// </summary>
        private static int PhaseValue(string source, string name)
        {
            return IntConstant(source, @"const\s+int\s+" + Regex.Escape(name) + @"\s*=",
                name, "the scenario file");
        }

        /// <summary>The integer of a Python module-level <c>NAME = N</c> in netcheck.py.</summary>
        private static int ConstValue(string source, string name)
        {
            return IntConstant(source, @"^[ \t]*" + Regex.Escape(name) + @"[ \t]*=",
                name, "netcheck.py", RegexOptions.Multiline);
        }

        private static int IntConstant(string source, string pattern, string name, string where,
            RegexOptions options = RegexOptions.None)
        {
            Match m = Regex.Match(source, pattern, options);
            Assert.IsTrue(m.Success, "No `" + name + " = <n>` in " + where + ".");

            // Everything from the `=` to the end of the line. The C# terminator and any trailing
            // comment are already spaces (Read() stripped comments), so the remainder is the literal.
            // Reading the whole remainder rather than `\d+` means `= 1 + 2` fails as a literal instead
            // of silently yielding 1.
            int eq = source.IndexOf('=', m.Index);
            int end = source.IndexOfAny(new[] { '\r', '\n' }, eq);
            if (end < 0) end = source.Length;

            string literal = source.Substring(eq + 1, end - eq - 1).Trim().TrimEnd(';').Trim();
            int value;
            Assert.IsTrue(int.TryParse(literal, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out value),
                "`" + name + "` is not an integer literal in " + where + ": '" + literal + "'");
            return value;
        }

        /// <summary>
        /// The string literals inside <c>REQUIRED_STATUS_KEYS</c>. Parsed rather than copied for the same
        /// reason as <see cref="PhaseValue"/>: a fixture that re-lists the keys passes after both files
        /// have been renamed together, which is precisely the drift it exists to catch.
        /// </summary>
        private static string[] RequiredStatusKeys(string checker)
        {
            Match block = Regex.Match(checker, @"REQUIRED_STATUS_KEYS\s*=\s*\(([^)]*)\)",
                RegexOptions.Singleline);
            Assert.IsTrue(block.Success, "netcheck.py has no literal REQUIRED_STATUS_KEYS tuple.");

            var keys = new System.Collections.Generic.List<string>();
            foreach (Match m in Regex.Matches(block.Groups[1].Value, "\"([A-Za-z_][A-Za-z0-9_]*)\""))
            {
                keys.Add(m.Groups[1].Value);
            }

            return keys.ToArray();
        }

        /// <summary>
        /// Every <c>key=</c> token that appears inside a string literal of the given method body.
        ///
        /// <para><b>Why only literals.</b> The rows are built by concatenation
        /// (<c>"  live=" + count</c>), so the key is always in a literal and the value never is.
        /// Searching the whole body would also match C# identifiers that happen to precede an
        /// <c>=</c>, and would then claim the panel publishes keys it does not.</para>
        /// </summary>
        private static System.Collections.Generic.HashSet<string> EmittedKeys(string body)
        {
            var keys = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
            foreach (Match literal in Regex.Matches(body, "\"((?:[^\"\\\\]|\\\\.)*)\""))
            {
                foreach (Match token in Regex.Matches(literal.Groups[1].Value, @"\b([A-Za-z][A-Za-z0-9]*)="))
                {
                    keys.Add(token.Groups[1].Value);
                }
            }

            return keys;
        }

        /// <summary>The string literals of a Python tuple, e.g. <c>CLIENT_ONLY_STATUS_KEYS</c>.</summary>
        private static string[] RequiredKeysOf(string checker, string tupleName)
        {
            Match block = Regex.Match(checker, Regex.Escape(tupleName) + @"\s*=\s*\(([^)]*)\)",
                RegexOptions.Singleline);
            Assert.IsTrue(block.Success, "netcheck.py has no literal " + tupleName + " tuple.");

            var keys = new System.Collections.Generic.List<string>();
            foreach (Match m in Regex.Matches(block.Groups[1].Value, "\"([A-Za-z_][A-Za-z0-9_.]*)\""))
            {
                keys.Add(m.Groups[1].Value);
            }

            return keys.ToArray();
        }

        private static void AssertAbsent(string source, string needle, string why)
        {
            Assert.That(source, Does.Not.Contain(needle), why);
        }

        // ── Positive control ────────────────────────────────────────────────────────────────────

        [Test]
        public void Control_TheLintCanActuallyFail()
        {
            string check = Read(CheckRel);
            Assert.Throws<AssertionException>(
                () => Assert.That(check, Does.Contain("__NO_SUCH_SYMBOL_IN_PFENETCHECK__"), "control"),
                "A lint that cannot report a missing symbol is not a guard.");

            // And the tools really are readable, so a missing-file failure above would mean a missing
            // file rather than a broken path helper.
            Assert.That(ReadTool("netcheck.py").Length, Is.GreaterThan(1000));
            Assert.That(ReadTool("Run-NetCheck.ps1").Length, Is.GreaterThan(1000));
            Assert.That(Regex.IsMatch(ReadTool("Run-NetCheck.ps1"), @"--self-test"),
                "The orchestrator must be able to prove the checker before trusting it.");
        }
    }
}
