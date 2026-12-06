using System.Collections.Generic;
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
            // reads the CSV's last phase column and names the step.
            //
            // These were three pinned literals, and pinning is the wrong shape for this check: the
            // numbers move whenever a phase is inserted before `hold` (the suite steps did exactly
            // that), so a pin fails on a CORRECT renumber while proving nothing that
            // Checker_AgreesWithTheScenarioOnPhaseNumbers does not already prove - it compares these
            // same constants against netcheck.py's. What is left for this lint is the property a
            // renumber can actually break: two phases sharing a number, which would make "the run
            // finished" and "the run stalled in step N" the same row.
            int wait = PhaseValue(scenario, "PhaseNetWait");
            int done = PhaseValue(scenario, "PhaseNetDone");
            int failed = PhaseValue(scenario, "PhaseNetFailed");

            Assert.That(wait, Is.GreaterThan(2),
                "The net phases must start above the move scenario's 0-2, or a netcheck CSV and a " +
                "move CSV cannot be told apart by their phase column.");
            Assert.That(done, Is.Not.EqualTo(failed),
                "A done phase and a failed phase cannot share a number: the checker reads 'the run " +
                "finished' and 'the run stopped' from that one column.");

            var numbers = new List<int>();
            foreach (Match m in Regex.Matches(scenario, @"const int (PhaseNet[A-Za-z]+) = (\d+);"))
            {
                numbers.Add(int.Parse(m.Groups[2].Value,
                    System.Globalization.CultureInfo.InvariantCulture));
            }
            Assert.That(numbers.Count, Is.GreaterThanOrEqualTo(6),
                "Expected the net phase block to declare at least six phases (wait, baseline, room, " +
                "enemies, hold, done). Found " + numbers.Count + " - the regex or the block changed.");
            Assert.That(new HashSet<int>(numbers).Count, Is.EqualTo(numbers.Count),
                "Two net phases share a number. The phase column is the only thing that says where a " +
                "run stopped, so a collision makes a stalled run indistinguishable from a finished one.");
        }

        [Test]
        public void Suite_RejectsAnUnknownStepInsteadOfIgnoringIt()
        {
            string scenario = Read(ScenarioRel);
            string parse = SourceLint.MethodBody(scenario, "void ParseNetSuite(string suite)");
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");

            // A typo in a suite string must not produce a run that quietly tested less than it was
            // asked to. The parser records the error; the tick reports it.
            Assert.That(parse, Does.Contain("_netSuiteError ="),
                "An unrecognised suite step must be recorded, not skipped: a run that silently tests " +
                "fewer steps than requested still reports a verdict, and the verdict is a lie.");
            Assert.That(parse, Does.Contain("unknown suite step"),
                "The recorded error must name the offending token, or the operator cannot tell which " +
                "word in the list was wrong.");
            Assert.That(tick, Does.Contain("_netSuiteError != null"),
                "The suite error has to be raised on the first tick: ParseNetSuite runs during " +
                "Configure, where Fail() would write a phase before the CSV is sized.");
            Assert.That(tick, Does.Contain("Fail(\"suite\""),
                "A bad suite string is a run-level failure, and it must carry its own step name so " +
                "the artifact says 'suite' rather than blaming a phase the run never reached.");

            // The accepted words live in NetStepTable now, not in the parser. Asserting on the table
            // rather than on this method is deliberate: the parser no longer names a step at all, so
            // a lint that looked for `"move"` here would pass on a parser that had quietly stopped
            // accepting it - it would be pinning the shape of the old code, not the behaviour.
            Assert.That(scenario, Does.Contain("new NetStepDef(\"move\","),
                "`move` must be a row in NetStepTable.");
            Assert.That(scenario, Does.Contain("new NetStepDef(\"fire\","),
                "`fire` must be a row in NetStepTable.");
        }

        [Test]
        public void Suite_AllIsDerivedFromTheStepTable()
        {
            string scenario = Read(ScenarioRel);
            string parse = SourceLint.MethodBody(scenario, "void ParseNetSuite(string suite)");

            // `all` must LOOP the table. Written as one AddStep per step it silently stops covering a
            // step added later: `-Suite all` then runs fewer steps than it names, and the run still
            // produces a verdict - a green that cannot fail.
            //
            // Pinned by expression, not by identifier: `AddStep(NetStep` is a prefix of BOTH the loop
            // body and a literal call, so a substring check on it would be satisfied by the very
            // mutant it is meant to catch.
            Assert.That(parse, Does.Contain("AddStep(NetStepTable[s].Id)"),
                "`all` must expand by looping NetStepTable, so a step added to the table is covered " +
                "without a second edit.");
            Assert.That(parse, Does.Contain("NetStepTable.Length"),
                "`all`'s expansion must be bounded by the table's length, not by a literal count.");

            Assert.That(parse, Does.Not.Contain("AddStep(NetStepMove);"),
                "`all` must not enumerate steps by hand: a hand-written expansion silently stops " +
                "covering a step added later, and `-Suite all` then tests less than all.");
            Assert.That(parse, Does.Not.Contain("AddStep(NetStepFire);"),
                "`all` must not enumerate steps by hand (fire).");
        }

        [Test]
        public void Suite_StepIdentityComesFromTheTable()
        {
            string scenario = Read(ScenarioRel);
            string next = SourceLint.MethodBody(scenario, "void NextStep()");
            string list = SourceLint.MethodBody(scenario, "string SuiteList()");

            // Id -> phase and id -> name must both be table lookups. The previous shape was a ternary
            // on `== NetStepMove`, which sends every OTHER id down the `fire` branch: a third step
            // would have run in fire's phase and been reported under fire's name, and nothing in the
            // artifacts would have said so.
            Assert.That(next, Does.Not.Contain("== NetStepMove"),
                "NextStep must look the phase up in NetStepTable, not choose between two steps: a " +
                "two-way ternary routes every id but one into the same phase.");
            Assert.That(next, Does.Contain("StepPhase("),
                "NextStep must resolve the phase through StepPhase().");

            Assert.That(list, Does.Not.Contain("== NetStepMove"),
                "SuiteList must name steps from the table, not from a two-way ternary.");
            Assert.That(list, Does.Contain("StepName("),
                "SuiteList must resolve names through StepName().");
        }

        [Test]
        public void Suite_VocabularyAgreesAcrossTheHarness()
        {
            // Three parsers accept the same words: the player (NetStepTable), the orchestrator
            // ($stepWindows) and the checker (KNOWN_SUITE_STEPS). They are deliberately separate
            // copies - a checker that imported the player's list would agree with a player that had
            // forgotten a step - so the agreement has to be asserted rather than assumed.
            //
            // Both directions of drift are silent without this: a step the orchestrator does not know
            // is rejected before launch (loud, at least), but a step the PLAYER knows and the CHECKER
            // does not reports "not requested" and passes without testing anything.
            string scenario = Read(ScenarioRel);
            string ps1 = ReadTool("Run-NetCheck.ps1");
            string py = ReadTool("netcheck.py");

            List<string> player = PlayerSteps(scenario);
            Assert.IsNotEmpty(player, "NetStepTable declared no steps; this comparison would be vacuous.");

            CollectionAssert.AreEquivalent(player, OrchestratorSteps(ps1),
                "Run-NetCheck.ps1 and PfeScenarioTest.NetStepTable must accept the same steps: a step " +
                "the orchestrator does not know is rejected before launch, and a step the player does " +
                "not know is accepted there and then ignored here.");

            CollectionAssert.AreEquivalent(player, CheckerSteps(py),
                "netcheck.py and PfeScenarioTest.NetStepTable must accept the same steps: a step the " +
                "checker does not know reports 'not requested' and passes without testing anything.");
        }

        // ── The suite steps' evidence chain ───────────────────────────────────────────────────────
        //
        // Every lint below pins something a step needs in order to be MEASURABLE. Each of the bugs
        // they guard was found in review rather than by a run, because none of them can be seen
        // without two players on a socket - which is exactly the class this fixture exists for.

        [Test]
        public void Move_RecordsTheLocalPositionInTheNetcheckCsv()
        {
            string scenario = Read(ScenarioRel);
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");

            // A netcheck run never executes Tick(), which is where the legacy move scenario records
            // posX/posY. So every netcheck CSV row carried posX=0.0000 - and move/peer-followed
            // measures the walk from these two columns, so it was guaranteed to fail with "the walk
            // itself never happened" while the walk was in fact happening.
            Assert.That(tick, Does.Contain("_posX[_frame] = localPosition.x;"),
                "NetCheckTick must record the local player's position: the move assertion measures the " +
                "walk from posX/posY, and a netcheck run has no other writer for them.");
            Assert.That(tick, Does.Contain("_posY[_frame] = localPosition.y;"),
                "NetCheckTick must record the local Y as well.");
        }

        [Test]
        public void Fire_DrivesAttackThroughAMouseButton()
        {
            string scenario = Read(ScenarioRel);
            string inject = SourceLint.MethodBody(scenario, "void InjectAttack(bool pressed)");

            // Attack is <Mouse>/leftButton in InputReader, not a key. Key.Enter is what Unity's
            // unused default .inputactions template maps to Attack, and this game never reads that
            // asset - so pressing Enter fired nothing and the step reported a replication fault.
            Assert.That(scenario, Does.Not.Contain("FireKeys"),
                "The fire step must not press a keyboard key: Attack is bound to <Mouse>/leftButton.");
            Assert.That(scenario, Does.Not.Contain("Key.Enter"),
                "Key.Enter is not Attack's binding in this game; pressing it proves nothing.");

            Assert.That(inject, Does.Contain("WithButton(MouseButton.Left"),
                "InjectAttack must set the left button on a MouseState.");
            Assert.That(inject, Does.Contain("QueueStateEvent(mouse"),
                "InjectAttack must queue the state at the DEVICE, or the action callbacks never run.");

            string fire = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");
            Assert.That(fire, Does.Contain("InjectAttack(true)"),
                "The fire phase must actually press Attack.");
        }

        [Test]
        public void Fire_EvidenceSurvivesTheDisconnect()
        {
            string scenario = Read(ScenarioRel);

            // The host outlives the client; the client's departure destroys the peer body; the panel
            // the sidecar is harvested from then has no row left to carry `shots=`. So the evidence
            // has to live in the CSV series, which keeps the frames before the disconnect.
            Assert.That(scenario, Does.Contain("peerShots,peerFire,peerProjectiles"),
                "The netcheck CSV must carry the peer's fire evidence as columns: the sidecar's row is " +
                "gone by the time the host dumps.");
            Assert.That(scenario, Does.Contain("_netPeerShots[_frame] = rb.HasPeer ? rb.PeerShots : -1;"),
                "The peer's shots must be recorded per frame, with -1 for 'no body row'.");
            Assert.That(scenario, Does.Contain("_netPeerFire[_frame] = rb.HasPeer ? rb.PeerFire : -1;"),
                "The peer's fire clips must be recorded per frame.");
        }

        [Test]
        public void Fire_ReadsEvidenceThatCanOnlyComeFromThePeer()
        {
            string py = ReadTool("netcheck.py");
            string fire = SourceLint.PythonBody(py, "def check_fire(self):");

            // Pinned as CALLS, not as bare words: this method's own prose names both tokens it must
            // not use, so a substring check on the identifier would be red on correct code.
            Assert.That(fire, Does.Not.Contain("s(\"row.shots\")"),
                "check_fire must not read the sidecar's shots row: the row is destroyed when the peer " +
                "leaves, so the read is absent on every healthy host dump.");
            Assert.That(fire, Does.Not.Contain("s(\"row.projCaptured\")"),
                "projCaptured is the LOCAL projector's count - on the client it counts this machine's " +
                "own projection, not rounds that arrived from the host.");

            Assert.That(fire, Does.Contain("max_of(\"peerShots\")"),
                "The host's evidence must come from the CSV series, where it survives the disconnect.");
            Assert.That(fire, Does.Contain("r(\"counter.ProjectileAccepted\")"),
                "The client's independent evidence must be ProjectileAccepted, which the remote " +
                "projectile display bumps when a round off the wire is applied.");
        }

        [Test]
        public void Orchestrator_DerivesTheBudgetsFromThePhaseList()
        {
            string ps1 = ReadTool("Run-NetCheck.ps1");

            // A fixed default cannot fit every suite: the base chain needs 108 s and -Suite all needs
            // 175, so 150 refused to start the very suite the steps exist for.
            Assert.That(ps1, Does.Contain("[int]$ClientTotalSeconds = 0,"),
                "-ClientTotalSeconds must default to 0 (derive), not to a number smaller than a suite.");
            Assert.That(ps1, Does.Contain("[int]$HostTotalSeconds = 0,"),
                "-HostTotalSeconds must default to 0 (derive).");
            Assert.That(ps1, Does.Contain("if ($ClientTotalSeconds -le 0)"),
                "0 must mean 'derive from the phase budget'.");
            Assert.That(ps1, Does.Contain("$ClientTotalSeconds = $phaseBudget"),
                "The derived client budget must be the phase budget, or the run ends mid-phase.");
            Assert.That(ps1, Does.Contain("elseif ($ClientTotalSeconds -lt $phaseBudget)"),
                "An EXPLICIT value that is too small must still be rejected: deriving must not " +
                "silently discard a caller's deliberate budget.");
        }

        [Test]
        public void Steps_WaitForThePeerBodyInsteadOfFailing()
        {
            string scenario = Read(ScenarioRel);
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");

            // The peer's body is built by the enemy phase's last few frames, and the panel rebuilds at
            // 4 Hz, so its absence on a step's first tick is timing, not fault. Failing there aborted
            // the step at frame 0 with no evidence; waiting lets the phase timeout be the failure.
            //
            // Scoped to each `case` block, not to AdvanceNetCheck as a whole: the two step phases
            // carry the SAME guard, so a body-wide `Does.Contain` is satisfied by whichever one still
            // has it. A mutant that regressed only the move phase survived exactly that way.
            string move = SourceLint.MethodBody(scenario, "case PhaseNetMove:");
            string fire = SourceLint.MethodBody(scenario, "case PhaseNetFire:");

            Assert.That(move, Does.Contain("if (!rb.HasPeer)"),
                "The move step must break out of the tick until the peer's body appears.");
            Assert.That(fire, Does.Contain("if (!rb.HasPeer)"),
                "The fire step must break out of the tick until the peer's body appears.");

            // ...and the wait must be BOUNDED by the phase's own budget. A bare `break` defers the
            // failure to the run-level cap: the run then burns its whole budget and reports a cap
            // that names neither the step nor the missing body, which is the least useful red verdict
            // this harness can produce. `_netXSeconds + _netEnemySeconds` is the phase's own window
            // plus the allowance the enemy phase is given to build the body.
            //
            // Extracted from inside each case, so the sibling phase's timeout cannot satisfy it, and
            // scoped to the guard block itself, so a `Fail("move"` from the local-player check a few
            // lines above cannot satisfy the step-name half either.
            string moveGuard = SourceLint.MethodBody(move, "if (!rb.HasPeer)");
            string fireGuard = SourceLint.MethodBody(fire, "if (!rb.HasPeer)");

            Assert.That(moveGuard, Does.Contain("waited > _netMoveSeconds + _netEnemySeconds"),
                "The move step's wait must time out on its own phase budget plus the enemy allowance, " +
                "or a missing body is only ever reported by the run-level cap.");
            Assert.That(moveGuard, Does.Contain("Fail(\"move\""),
                "The move step's timeout must fail as `move`, so the report names the step that could " +
                "not proceed instead of the run as a whole.");
            Assert.That(fireGuard, Does.Contain("waited > _netFireSeconds + _netEnemySeconds"),
                "The fire step's wait must time out on its own phase budget plus the enemy allowance.");
            Assert.That(fireGuard, Does.Contain("Fail(\"fire\""),
                "The fire step's timeout must fail as `fire`.");

            Assert.That(advance, Does.Not.Contain("no body row carried peerX/peerY"),
                "The move step must not fail on a missing body: that is timing, not a fault.");
            Assert.That(advance, Does.Not.Contain("no body row to read"),
                "The fire step must not fail on a missing body either.");
        }

        /// <summary>Step names from the player's table rows.</summary>
        private static List<string> PlayerSteps(string scenario)        {
            var names = new List<string>();
            foreach (Match m in Regex.Matches(scenario, "new NetStepDef\\(\"([a-z]+)\","))
                names.Add(m.Groups[1].Value);
            return names;
        }

        /// <summary>Step names from the orchestrator's step-window table.</summary>
        private static List<string> OrchestratorSteps(string ps1)
        {
            // Exactly one declaration, or the lint could be reading a copy quoted in a comment.
            MatchCollection decls = Regex.Matches(ps1, "\\$stepWindows = \\[ordered\\]@\\{([^}]*)\\}");
            Assert.AreEqual(1, decls.Count,
                "Run-NetCheck.ps1 must declare $stepWindows exactly once: the lint compares the " +
                "vocabulary, and it cannot tell a declaration from a comment quoting one.");

            var names = new List<string>();
            foreach (Match k in Regex.Matches(decls[0].Groups[1].Value, "([a-z]+)\\s*="))
                names.Add(k.Groups[1].Value);
            return names;
        }

        /// <summary>Step names from the checker's vocabulary tuple.</summary>
        private static List<string> CheckerSteps(string py)
        {
            MatchCollection decls = Regex.Matches(py, "KNOWN_SUITE_STEPS = \\(([^)]*)\\)");
            Assert.AreEqual(1, decls.Count,
                "netcheck.py must declare KNOWN_SUITE_STEPS exactly once, for the same reason.");

            var names = new List<string>();
            foreach (Match q in Regex.Matches(decls[0].Groups[1].Value, "\"([a-z]+)\""))
                names.Add(q.Groups[1].Value);
            return names;
        }

        [Test]
        public void Suite_StepsRunAfterEnemiesAndReachHoldThroughOneChain()
        {
            string scenario = Read(ScenarioRel);
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");

            // The enemy phase must hand off to the step chain. If it jumps straight to Hold, the
            // steps never run - and a run with -Suite move would report a clean verdict having
            // tested nothing, which is the failure mode this whole harness exists to remove.
            //
            // Scoped to the ENEMY case, not to AdvanceNetCheck as a whole: the step phases call
            // NextStep() themselves, so a body-wide "contains NextStep()" is satisfied by the very
            // code that would still be there after the enemies hand-off had been deleted. The first
            // version of this assertion was body-wide and its mutant survived for exactly that.
            int enemiesCase = advance.IndexOf("case PhaseNetEnemies:", System.StringComparison.Ordinal);
            int moveCase = advance.IndexOf("case PhaseNetMove:", System.StringComparison.Ordinal);
            Assert.That(enemiesCase, Is.GreaterThanOrEqualTo(0), "case PhaseNetEnemies not found.");
            Assert.That(moveCase, Is.GreaterThan(enemiesCase), "case PhaseNetMove must follow enemies.");
            Assert.That(advance.Substring(enemiesCase, moveCase - enemiesCase), Does.Contain("NextStep();"),
                "PhaseNetEnemies must advance through NextStep(), not jump to Hold: the steps are " +
                "the only reason the suite exists.");

            string next = SourceLint.MethodBody(scenario, "void NextStep()");
            Assert.That(next, Does.Contain("_netStepIndex++"),
                "NextStep must advance the index, or the same step runs forever.");
            Assert.That(next, Does.Contain("_netSteps.Count"),
                "NextStep must fall through to Hold when the list is exhausted, or a run with no " +
                "suite never leaves the step chain.");
            Assert.That(next, Does.Contain("PhaseNetHold"),
                "The end of the chain is the hold phase, which is what lets the host wait for its peer.");

            // Enter() is the single place the chain's phases are entered, so the step reset belongs
            // there rather than in each case.
            string enter = SourceLint.MethodBody(scenario, "void Enter(int phase)");
            Assert.That(enter, Does.Contain("_netStepSampled = false;"),
                "Enter must clear the step baseline flag: a second step would otherwise inherit the " +
                "first step's baselines and 'the peer moved' would be measured from before the " +
                "previous step had finished moving it.");
        }

        [Test]
        public void Suite_StepsReleaseTheKeyboardOnExit()
        {
            string scenario = Read(ScenarioRel);
            string enter = SourceLint.MethodBody(scenario, "void Enter(int phase)");

            // The Input System device holds its state until it is changed, so a walk that is never
            // released keeps walking through every later phase. That is not cosmetic: the hold phase
            // would sample positions that are still moving, and the next run's baselines would be
            // taken from a player mid-stride.
            //
            // Pinned as the whole guard, `)` included, because the exemption list is the part that
            // keeps going stale: it used to exempt BOTH steps, which meant the walk stayed pressed
            // through fire. Fire presses a mouse button now, so D held across it is not the fire
            // step's input - it is the move step outliving itself, and the fire phase's evidence
            // would then be read off a body that is still walking.
            Assert.That(enter, Does.Contain("if (_netKeysHeld && phase != PhaseNetMove)"),
                "Enter must release the keys on the way out of MOVE, so the walk cannot leak into the " +
                "phases after it - fire included, which drives the mouse, not the keyboard.");
            Assert.That(enter, Does.Contain("InjectKeys(NoKeys)"),
                "The release is an empty keyboard state queued at the device - the only thing that " +
                "reaches the action callbacks.");

            // The mouse is a separate device and needs its own release. Left held, Attack stays down
            // through the hold phase and the local player keeps firing rounds no assertion accounts
            // for; on the client the extra rounds would be attributed to a step that had finished.
            Assert.That(enter, Does.Contain("if (_netMouseHeld && phase != PhaseNetFire)"),
                "Enter must release the mouse button on the way out of FIRE, for the same reason the " +
                "keyboard is released on the way out of MOVE.");
            Assert.That(enter, Does.Contain("InjectAttack(false)"),
                "The mouse release is the button going up at the device, not a flag the harness " +
                "keeps for itself.");
        }

        [Test]
        public void PhaseSchema_IsPublishedByThePlayerAndRequiredByTheChecker()
        {
            string check = Read(CheckRel);
            string checker = ReadTool("netcheck.py");

            // The suite phases were inserted BEFORE `hold`, so 14/15 changed meaning. Only the writer
            // can say which numbering it used; a checker that guessed reported "the run ended in the
            // fire phase" about a run that finished perfectly.
            Assert.That(check, Does.Contain("phase_schema"),
                "PfeNetCheck must publish the phase numbering it writes, or a stale player's CSV is " +
                "read with the new numbering's meanings.");
            Assert.That(checker, Does.Contain("PHASE_SCHEMA"),
                "netcheck.py must state the numbering it reads, so the two can be compared.");
            Assert.That(checker, Does.Contain("phase_schema"),
                "The checker must READ the published schema; defining PHASE_SCHEMA without comparing " +
                "it to the player's is a constant nobody consults.");

            string phases = SourceLint.PythonBody(checker, "def check_phases(self):");
            Assert.That(phases, Does.Contain("phase_schema"),
                "The schema comparison has to live in the assertion that reads the phase column, so " +
                "it runs before any phase number is interpreted.");
            Assert.That(phases.IndexOf("phase_schema", System.StringComparison.Ordinal),
                        Is.LessThan(phases.IndexOf("last_phase", System.StringComparison.Ordinal)),
                "The numbering must be verified BEFORE the last phase is read: checking it afterwards " +
                "still lets a stale player's numbers decide the verdict first.");
        }

        [Test]
        public void PeerPosition_IsReadOnlyFromABodyRow()
        {
            string scenario = Read(ScenarioRel);
            string readbacks = SourceLint.MethodBody(scenario, "NetReadbacks ReadNetReadbacks()");
            // Comments stripped, literals KEPT: the `peerX=` token this lint looks for is a string
            // literal in the panel, so the strings-stripped reader would report it missing on a
            // panel that publishes it.
            string panel = ReadOverlay();

            // `peerX`/`peerY` describe the peer's BODY. Read from any row, they would be absent - and
            // an absent position read as the origin is a four-hundred-pixel "movement" on the first
            // snapshot, which makes every move assertion pass for the wrong reason.
            Assert.That(readbacks, Does.Contain("row.StartsWith(\"  slot \""),
                "peerX/peerY must be scoped to the per-body row, which is the only row that carries " +
                "a position.");
            Assert.That(readbacks, Does.Contain("rb.HasPeer"),
                "The readback must record whether a body row was seen at all: (0,0) is a real " +
                "position and 'no body' is not.");

            Assert.That(panel, Does.Contain("\" peerX=\""),
                "The panel must publish the peer's position, or the readback has nothing to read.");
            Assert.That(panel, Does.Contain("body.WorldPosition"),
                "The position must come from the body, in world units - the same space the CSV's " +
                "posX/posY use for the local player.");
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
            Assert.That(script, Does.Contain("'-pfe-forensics'"),
                "Without the arming hook the recorder is never enabled and every dump would be empty.");
            AssertAbsent(script, "'-pfe-net-forensics'",
                "The recorder's flags must not sit in the session's -pfe-net-* namespace: " +
                "PfeNetCommandLine rejects anything it does not recognise and disables the session.");
            Assert.That(script, Does.Contain("WaitForExit"),
                "A player left running holds the port for the next run and the harness loses its exit.");
            Assert.That(script, Does.Contain("$SkipStaleCheck"),
                "Running against a build older than the source is the one failure mode that produces " +
                "a confident green about code that no longer exists; it must be an explicit override.");
        }

        [Test]
        public void HarnessFlags_StayOutOfTheSessionNamespace()
        {
            // PfeNetCommandLine claims the whole -pfe-net-* prefix: TryParse returns false for any
            // argument in it that it does not recognise, and Bootstrap() then disables the session
            // outright. Naming the recorder's flags -pfe-net-forensics therefore meant that EVERY
            // harness run started no session at all; the phase machine then reported
            // "connect: no session tick after 20.0s", which names the symptom and not the cause, and
            // the actual reason was one "[PfeNet] invalid -pfe-net-* arguments" line in the player log.
            //
            // The allow-list is DERIVED from the parser rather than copied into this fixture, so
            // adding a session switch cannot silently widen what the harness may squat on.
            string parserPath = Path.Combine(Root, "Assets", "PfeNet", "Core", "PfeReplicationCodec.cs");
            Assert.IsTrue(File.Exists(parserPath), "Lint target missing: " + parserPath);
            string parser = SourceLint.StripCommentsKeepStrings(File.ReadAllText(parserPath));

            var known = new HashSet<string>();
            foreach (Match m in Regex.Matches(parser, "\"(-pfe-net-[a-z-]+)\""))
            {
                known.Add(m.Groups[1].Value);
            }
            Assert.That(known.Count, Is.GreaterThanOrEqualTo(5),
                "No -pfe-net-* switches found in the parser: the extraction broke, and an empty " +
                "allow-list would make every argument below fail for the wrong reason.");

            string script = ReadTool("Run-NetCheck.ps1");
            var passed = new List<string>();
            foreach (Match m in Regex.Matches(script, "'(-pfe-net-[a-z-]+)'"))
            {
                passed.Add(m.Groups[1].Value);
            }
            Assert.That(passed.Count, Is.GreaterThan(0),
                "The orchestrator passes no -pfe-net-* switch, so it starts no session to test.");

            foreach (string arg in passed)
            {
                Assert.That(known, Does.Contain(arg),
                    "The orchestrator passes " + arg + ", which PfeNetCommandLine does not recognise. " +
                    "TryParse then returns false and Bootstrap() disables the session for the whole " +
                    "run - so the harness tests nothing and reports it as a connect timeout.");
            }

            // Fixing the script is not enough on its own: a class that still DECLARES a flag in that
            // namespace would read a name the orchestrator can never pass it.
            AssertAbsent(Read(CheckRel), "\"-pfe-net-",
                "A recorder flag in the session's namespace disables the session before it starts.");
        }

        [Test]
        public void Checker_ReadsThePlayerLogsTheOrchestratorWrites()
        {
            // The one assertion that explains a session which never started lives in the player log,
            // and it is a cross-language path contract: the orchestrator names the file, the checker
            // guesses where it is. Both halves have to agree or the assertion reads an empty string
            // and passes for the same reason a missing file would - which is how a run that tested
            // nothing keeps reporting "no session tick" as if the client were merely slow.
            string checker = ReadTool("netcheck.py");
            Assert.That(checker, Does.Contain("os.path.join(os.path.dirname(side_root), name + \".log\")"),
                "The checker must look beside the side directory, where Run-NetCheck.ps1 writes.");
            Assert.That(checker, Does.Contain("(\"harness/session-not-refused\", self.check_logs, \"control/log-refused\")"),
                "and the log assertion has to be registered, or it is dead code with a control id.");
            Assert.That(checker, Does.Contain("if seen == 0:"),
                "An absent log must fail the assertion: a check satisfied by an empty string cannot " +
                "fail, and a control that cannot fail is not a control.");

            string script = ReadTool("Run-NetCheck.ps1");
            Assert.That(script, Does.Contain("Join-Path $RunDir 'host.log'"),
                "The orchestrator must write the log where the checker looks for it.");
            Assert.That(script, Does.Contain("Join-Path $RunDir 'client.log'"),
                "Same for the client side.");
        }

        [Test]
        public void RoomCommand_FailsOnItsOwnVerdict()
        {
            // TeleportToRoom has three failure replies, all starting "[player] " ("No player in
            // scene.", "LandMap not available.", "No room at (x, y).") and exactly one success reply
            // ("Teleported to room (x, y) at ..."). Waiting for a transition that cannot happen turned
            // a one-line refusal into a 30-second timeout on BOTH sides, and the timeout's own message
            // ("applied=1 (before 1)") described a counter rather than the reason nothing moved.
            string advance = SourceLint.MethodBody(Read(ScenarioRel), "void AdvanceNetCheck(NetReadbacks rb)");

            Assert.That(advance, Does.Contain("reply.IndexOf(\"Teleported to room\", System.StringComparison.Ordinal) < 0"),
                "The request must be judged by the command's own reply, and only the success reply " +
                "may continue the phase. Fully qualified: this file cannot import System (it writes " +
                "Object for UnityEngine.Object).");
            Assert.That(advance, Does.Contain("the room command did not teleport"),
                "and a refusal must be a named failure that quotes the reply.");

            int request = advance.IndexOf("ExecuteConsole($\"room {_netRoomX} {_netRoomY}\")",
                System.StringComparison.Ordinal);
            int verdict = advance.IndexOf("Teleported to room", System.StringComparison.Ordinal);
            Assert.IsTrue(request >= 0 && verdict >= 0, "Both the request and its verdict must exist.");
            Assert.Greater(verdict, request,
                "The reply can only be judged after the command ran; a check placed before the call " +
                "reads a previous phase's string.");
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

        // ── Simulated WAN ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A shipping file outside <c>Assets/_PFE</c>, with comments AND string literals stripped.
        ///
        /// <para>Both strippings matter here. Comments, because every one of these files explains the
        /// unreliable-kind rule in prose and a lint that read the prose would be satisfied by a
        /// comment describing code that no longer exists. Literals, because the assertion below is
        /// that a <i>kind name</i> appears in a table, and a log string mentioning
        /// <c>SimReplicationMessageKind.Snapshot</c> is not a table entry.</para>
        /// </summary>
        private static string ReadShipping(string relative)
        {
            string full = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsAndStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        /// <summary>The kind names a block of code mentions, sorted, so two tables compare as sets.</summary>
        private static List<string> KindsNamedIn(string body)
        {
            var names = new List<string>();
            foreach (Match m in Regex.Matches(body, "SimReplicationMessageKind\\.([A-Za-z]+)"))
            {
                string name = m.Groups[1].Value;
                if (!names.Contains(name)) names.Add(name);
            }
            names.Sort(System.StringComparer.Ordinal);
            return names;
        }

        [Test]
        public void Wire_FaultInjectionDropsOnlyTheLossTolerantKinds()
        {
            string transport = ReadShipping("Assets/PfeNet/PfeFishNetWire.cs");
            string rules = ReadShipping("Assets/PfeNet/Core/PfeReplicationDeliveryRules.cs");
            string injector = ReadShipping("Assets/PfeNet/Core/PfeFaultInjectingWire.cs");

            // The set is stated TWICE, and that is deliberate. The transport's table is private and
            // lives in an assembly that only compiles when FISHNET is defined; the injector is plain
            // C# in PFE.Net.Core so it can be unit-tested without a transport. Importing one from the
            // other would either drag FishNet into the offline wall or force a public API onto the
            // adapter for a test's benefit - so the two are compared instead, the same arrangement the
            // three netcheck step vocabularies use.
            string transportTable = SourceLint.MethodBody(transport,
                "private static bool RidesUnreliable(SimReplicationMessageKind kind)");
            string rulesTable = SourceLint.MethodBody(rules,
                "public static bool RidesUnreliable(SimReplicationMessageKind kind)");

            List<string> transportKinds = KindsNamedIn(transportTable);
            List<string> ruleKinds = KindsNamedIn(rulesTable);

            Assert.That(transportKinds, Is.Not.Empty,
                "The transport's unreliable table names no kind at all; the extractor broke, and an " +
                "empty set would agree with any other empty set below.");
            CollectionAssert.AreEqual(transportKinds, ruleKinds,
                "The fault injector and the transport disagree about which kinds may be lost. A kind " +
                "the transport sends reliably but the injector drops is a session that dies for a " +
                "reason the verdict blames on the game.");

            // ...and the injector must READ the table rather than keep its own copy. Without this,
            // the two lists could agree today and drift the first time one of them is edited.
            string send = SourceLint.MethodBody(injector,
                "public void Send(SimReplicationEnvelope envelope)");
            Assert.That(send, Does.Contain("PfeReplicationDeliveryRules.RidesUnreliable(envelope.Kind)"),
                "The drop decision must come from the shared rules table, not from a condition " +
                "inlined in Send.");
            CollectionAssert.IsEmpty(KindsNamedIn(send),
                "Send names a message kind directly, so it carries a second copy of the unreliable " +
                "set - the copy that will not be edited when the first one is.");
        }

        // ── Review recording ───────────────────────────────────────────────────────────────────

        [Test]
        public void Record_CapturesInsideTheWindowAndPublishesWhatItCaptured()
        {
            string scenario = Read(ScenarioRel);
            string ps1 = ReadTool("Run-NetCheck.ps1");

            string loop = SourceLint.MethodBody(scenario, "IEnumerator RecordLoop()");

            // The API contract, not a style preference: CaptureScreenshotIntoRenderTexture fills the
            // target at the end of the frame it was called in. Called from Update, the read either
            // returns the previous frame or a target the GPU is still writing - a torn image that
            // looks like a rendering bug in the game.
            Assert.That(loop, Does.Contain("WaitForEndOfFrame"),
                "The recorder must capture after the frame has finished rendering, which is what " +
                "WaitForEndOfFrame is for.");

            // The window. Recording the connect phase spends the frame budget on a loading screen;
            // recording the teardown ends the clip on a black window.
            Assert.That(loop, Does.Contain("_netPhase < PhaseNetBaseline"),
                "The clip must not start before the first snapshot arrived.");
            Assert.That(loop, Does.Contain("_netPhase >= PhaseNetDone"),
                "The clip must stop at the verdict, not run into the teardown.");

            // The stride is derived from the requested rate, so "10 fps" means the same thing on a
            // machine running at 30 as on one running at 200.
            Assert.That(loop, Does.Contain("_frame % _recordStride"),
                "The capture cadence must be a stride over frames, not every frame.");

            string capture = SourceLint.MethodBody(scenario, "void CaptureRecordFrame()");
            Assert.That(capture, Does.Contain("ScreenCapture.CaptureScreenshotIntoRenderTexture(_recordRt)"),
                "The capture must go through the URP-safe render-target path; Camera.Render is not " +
                "supported under SRP and CaptureScreenshot reads the back buffer.");
            Assert.That(capture, Does.Not.Contain("EncodeToPNG"),
                "The capture must not read the target back in the same frame it was filled; the " +
                "write belongs to the next iteration, which is why it is a separate method.");

            string write = SourceLint.MethodBody(scenario, "void WriteRecordFrame()");
            Assert.That(write, Does.Contain("EncodeToPNG"),
                "The deferred step is what actually writes the PNG.");
            Assert.That(write, Does.Contain("_recordManifest.Add"),
                "Every written frame must also be recorded in the manifest, or the stitched video " +
                "cannot be aligned with the CSV row that explains what is on screen.");

            // Release is not optional: a RenderTexture left alive holds GPU memory until the process
            // dies, and the run directory of a repeated harness is exactly where that accumulates.
            string finish = SourceLint.MethodBody(scenario, "void Finish()");
            Assert.That(finish, Does.Contain("_recordRt.Release()"),
                "Finish must release the recording target.");
            Assert.That(finish, Does.Contain("WriteRecordManifest()"),
                "Finish must write the manifest, or the last frames are written but unlisted.");

            // The summary is the only place "no video" can be told apart from "no video asked for".
            string net = SourceLint.MethodBody(scenario, "void AppendNetCheckSection(List<string> lines)");
            Assert.That(net, Does.Contain("record_frames = "),
                "The summary must publish how many frames were recorded, as a greppable key rather " +
                "than aligned prose - the one line in that section a tool is meant to read.");

            // ── orchestrator ──
            // BOTH headless flags mean "do not render", and only one of them is named that way.
            // -nographics is the obvious one; -batchmode is documented as "do not display anything"
            // and was MEASURED on this build to write uniformly black frames even with the graphics
            // device initialised (2/2 captures, mean=0.00 std=0.00, versus 4/4 non-blank windowed).
            //
            // So the assertion is the BRANCH, not the absence of the flags: both must be added inside
            // `if (-not $Record)` and neither may reappear in the recording branch. Pinning the pair
            // as a forbidden substring was the previous shape and it forbade the only correct place
            // to put them - a lint that has to be deleted to fix a bug is not a guard.
            string headless = SourceLint.MethodBody(ps1, "if (-not $Record)");
            Assert.That(headless, Does.Contain("'-batchmode'"),
                "A non-recording run must stay in -batchmode; it is what keeps it cheap.");
            Assert.That(headless, Does.Contain("'-nographics'"),
                "A non-recording run must stay headless.");

            // The recording branch, taken as text: from the recorder's own flag to the start of the
            // shared argument list. If either headless flag is reintroduced anywhere in it, the run
            // renders nothing and every captured frame is black.
            int recFlag = ps1.IndexOf("'-pfe-scenario-record-fps'");
            int sharedArgs = ps1.IndexOf("'-pfe-autostart'");
            Assert.That(recFlag, Is.GreaterThan(0), "The recorder's frame-rate flag must be passed.");
            Assert.That(sharedArgs, Is.GreaterThan(recFlag), "The shared argument list must follow it.");
            string recordBranch = ps1.Substring(recFlag, sharedArgs - recFlag);
            Assert.That(recordBranch, Does.Not.Contain("-batchmode"),
                "A recording run must not be launched with -batchmode: it writes black frames.");
            Assert.That(recordBranch, Does.Not.Contain("-nographics"),
                "A recording run must not be launched with -nographics: it renders nothing.");
            Assert.That(ps1, Does.Contain("'-pfe-scenario-record-fps', \"$RecordFps\""),
                "The frame rate must actually reach the player. A -Record that passes no rate leaves " +
                "the recorder switched off, and the run then reports a video that was never captured.");
            Assert.That(ps1, Does.Contain("'-screen-width'"),
                "The window size must be pinned: two sides rendering at different sizes give hstack " +
                "nothing to stack, and the encoder fails at the end of a run that already passed.");
            Assert.That(ps1, Does.Contain("Join-ReviewVideo"),
                "The orchestrator must stitch the two series, or the frames are an artifact nobody " +
                "can watch.");
            Assert.That(ps1, Does.Contain("hstack=inputs=2"),
                "Side by side is the whole point: two separate videos cannot show a desync.");
        }

        // ── The input gate ─────────────────────────────────────────────────────────────────────

        [Test]
        public void Steps_DismissThePopupThatBlocksInputInsteadOfWaitingItOut()
        {
            string scenario = Read(ScenarioRel);
            string input = Read("Core/Input/InputReader.cs");
            string move = SourceLint.MethodBody(scenario, "case PhaseNetMove:");

            // The important-message popup sets ModalInputBlocked while it is up, ControlActive folds
            // that in, and LocalPlayerInputSampler zeroes the move vector when ControlActive is false.
            // So a headless walk cannot start until something presses a key - the popup's own
            // dismissal rule (ImpMessView.AnyPressThisFrame: any key, or any mouse button).
            Assert.That(scenario, Does.Contain("const Key DismissKey = Key.F7"),
                "The nudge must use F7: F1-F6 and F8-F10 are debug overlays, F11 is fullscreen, and " +
                "the rest of the keyboard is bound by InputReader.");
            Assert.That(input, Does.Not.Contain("/f7"),
                "F7 must stay unbound in InputReader, or the nudge would also trigger a game action.");
            Assert.That(scenario, Does.Contain("_holdKeysWithNudge = new Key[_holdKeys.Length + 1]"),
                "The nudge state must be built ONCE from the held keys: the move phase measures " +
                "timing, so it cannot allocate per frame.");

            // Scoped to the move phase. The fire phase presses a MOUSE button, which the popup also
            // accepts, so it needs no nudge - and a body-wide assertion would be satisfied by
            // whichever phase happened to carry it.
            Assert.That(move, Does.Contain("InjectKeys(_holdKeysWithNudge)"),
                "The move phase must be able to press the dismissal key.");
            Assert.That(move, Does.Contain("!_player.ControlActive"),
                "The nudge must be gated on the player NOT being in control. Sent unconditionally it " +
                "would fire F7 into every healthy run, and a key that is pressed for no reason is a " +
                "second variable in the one phase that measures movement.");
            Assert.That(move, Does.Contain("(_frame & 1) == 0"),
                "It must ALTERNATE. The popup dismisses on a press EDGE, so a key held down is one " +
                "edge and then silence - a popup that appears later would never be dismissed.");

            // The readback, so a blocked run says which gate it was rather than "nothing moved".
            // It lives in BuildSummary, not AppendNetCheckSection: the gate is a property of the
            // player, not of the netcheck phases, and it is printed for every scenario mode.
            string summary = SourceLint.MethodBody(scenario, "string BuildSummary()");
            Assert.That(summary, Does.Contain("input gate"),
                "The summary must publish the gate state: a walk that happened with the gate shut " +
                "and a walk that never happened produce the same numbers.");
            Assert.That(scenario, Does.Contain("ScriptControl={_player.ScriptControlEnabled}"),
                "The gate line must name both operands: a closed gate is a cutscene or the popup, " +
                "and only one of them can be dismissed with a key.");
        }

        // ── Review frames and the motor slot ────────────────────────────────────────────────────

        [Test]
        public void Record_FramesAreStoredTheRightWayUp()
        {
            string scenario = Read(ScenarioRel);
            string write = SourceLint.MethodBody(scenario, "void WriteRecordFrame()");
            string finish = SourceLint.MethodBody(scenario, "void Finish()");

            // CaptureScreenshotIntoRenderTexture hands back the frame bottom-row-first, and
            // ReadPixels copies it out without turning it over. So the capture has to be flipped
            // before it is encoded - measured 2026-12-06 against the same build's file path: the RT
            // frame carried the HUD along the top and the dialogue bar along the bottom, and a
            // FLIP_TOP_BOTTOM of it matched the file capture pixel for pixel.
            Assert.That(write, Does.Contain("new Vector2(1f, -1f), new Vector2(0f, 1f)"),
                "The capture must be blitted with a negative Y scale, or every recorded frame is " +
                "upside down.");
            Assert.That(write, Does.Contain("RenderTexture.active = _recordFlipRt"),
                "The read must come from the flipped target.");
            Assert.That(write, Does.Not.Contain("RenderTexture.active = _recordRt"),
                "Reading the raw capture is the bug itself: bottom-row-first pixels written as a PNG.");
            Assert.That(finish, Does.Contain("_recordFlipRt.Release()"),
                "The flip target is a RenderTexture too; leaving it alive holds GPU memory until exit.");
        }

        [Test]
        public void MotorSlot_IsSeededFromTheFallbackWhenItIsAcquired()
        {
            string motor = Read("Systems/Physics/TilePhysicsController.cs");
            string ensure = SourceLint.MethodBody(motor, "void EnsureMotorSlot(MotorWorld store)");

            // Everything written before the simulation attaches goes into `_localMotor`, because
            // MotorStore is null until AttachSimulation sets simLoop. MapBridge.SpawnPlayer is
            // exactly that order - SetPixelPosition(spawn), then AttachSimulation - so an empty slot
            // discarded the spawn and the player started at (0,0): the room's corner, in the wall.
            Assert.That(ensure, Does.Contain("store.Acquire()"),
                "The slot must still be acquired here.");
            Assert.That(ensure, Does.Contain("store.Access(_motorHandle)"),
                "Acquiring without reaching the record would leave nothing to seed.");
            Assert.That(ensure, Does.Contain("seeded = _localMotor"),
                "The acquired slot must be seeded from the pre-attach copy: Acquire returns a CLEARED " +
                "record, and the position the motor was last told lives in _localMotor.");
            Assert.That(ensure, Does.Contain("if (!_motorHandle.IsValid)"),
                "Seeding belongs to the acquire. Run unconditionally it would overwrite live sim " +
                "state on every access, because MotorData calls this on each read.");
        }

        // ── The step's precondition, the raw axis, and the client's fire evidence ────────────────

        [Test]
        public void Steps_DoNotTimeAWalkAgainstABodyThatCannotWalkYet()
        {
            string scenario = Read(ScenarioRel);
            string player = Read("Entities/Player/PlayerController.cs");
            string move = SourceLint.MethodBody(scenario, "case PhaseNetMove:");
            string enter = SourceLint.MethodBody(scenario, "void Enter(int phase)");

            // `map.spawnPlayer` runs ~11 s after boot; the move phase starts ~1 s after it. Measured
            // 2026-12-06: both sides sat at exactly posX=8.4000 for ~600 frames and then moved the
            // instant the spawn landed, and the walk that DID happen in the last 2 s was reported as
            // "the walk itself never happened". A step cannot time a body that does not exist.
            Assert.That(player, Does.Contain("public bool SimulationAttached => SimDriven;"),
                "The player must be able to say whether the sim owns it: before AttachSimulation " +
                "there is no motor store and no drive, so input cannot move the body at all.");
            Assert.That(move, Does.Contain("_player.SimulationAttached"),
                "The move phase must wait for a simulated body before sampling its baselines.");
            Assert.That(move, Does.Contain("_netPhaseStartTime = UnityEngine.Time.unscaledTime"),
                "The phase clock must be RE-ARMED when the body appears: the walk's budget starts " +
                "then, not at boot, or 10 s of 'not spawned yet' is charged to 'input broken'.");
            Assert.That(move, Does.Contain("_netStepArmed = true"),
                "The wait must latch: re-checking every tick without a latch would re-arm the clock " +
                "on every frame and the phase could never time out.");
            Assert.That(enter, Does.Contain("_netStepArmed = false"),
                "Every phase must clear the latch, so each step waits on its own preconditions.");
        }

        [Test]
        public void Fire_TheClientCountsAStreamRoundAsWellAsAClip()
        {
            string scenario = Read(ScenarioRel);
            string fire = SourceLint.MethodBody(scenario, "case PhaseNetFire:");

            // Measured 2026-12-06 on a healthy wire: the client's `peerFire` was 0 for the whole run
            // while 701 projectile views were spawned from the host's stream and
            // counter.ProjectileAccepted reached 1338. The fire CLIP is an animation event on a
            // display body; gating the step on it alone made the client's fire step unsatisfiable.
            Assert.That(fire,
                Does.Contain("rb.PeerFire > _netPeerFire0 || rb.PeerProjectiles > _netPeerProjectiles0"),
                "The client's evidence must be the clip OR a round displayed from the stream. Pin " +
                "the expression, not the identifiers: two separate comparisons would satisfy an " +
                "assertion that never ORed them.");
            Assert.That(fire, Does.Contain("rb.PeerShots > _netPeerShots0"),
                "The host's evidence is still the rounds its simulated peer body fired.");
        }

        [Test]
        public void NetRows_CarryTheRawAxisAndBothGatesThatCanZeroIt()
        {
            string scenario = Read(ScenarioRel);
            string player = Read("Entities/Player/PlayerController.cs");
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");
            string csv = SourceLint.MethodBody(scenario, "string BuildCsv()");

            // A netcheck run never executes Tick(), which is where inputX used to be filled. Every
            // netcheck row of every run therefore carried inputX=0.000, and the only conclusion
            // available from it - "the key never arrived" - was the one conclusion the column could
            // not support.
            Assert.That(tick, Does.Contain("_inputX[_frame] = live.x"),
                "The netcheck tick must record the RAW move axis, or no run can say whether the key " +
                "reached the action.");
            Assert.That(tick, Does.Contain("_netControl[_frame] = _player.ControlActive ? 1 : 0"),
                "The control lock must be recorded per frame: it is one of the two gates that zero " +
                "the axis, and the summary's gate line is only the state at the END of the run.");
            Assert.That(tick, Does.Contain("_netPaused[_frame] = _player.WorldPaused ? 1 : 0"),
                "The interface pause gate must be recorded too. It zeroes the axis without touching " +
                "ControlActive, so a world held frozen by the PipBuck reads as 'in control'.");
            Assert.That(player, Does.Contain("public bool WorldPaused => IsWorldPaused;"),
                "The player must publish the pause gate: it is private, and the harness cannot ask " +
                "a question the property does not answer.");
            Assert.That(csv, Does.Contain("\"control,paused,\""),
                "The two gate columns must be in the header.");
            Assert.That(csv, Does.Contain("_netControl[i]"),
                "And written per row, not only declared.");
            Assert.That(csv, Does.Contain("_netPaused[i]"),
                "And written per row, not only declared.");
        }

        [Test]
        public void ProjectileReadback_CountsStreamViewsNotTheLocalProjector()
        {
            string scenario = Read(ScenarioRel);
            string readbacks = SourceLint.MethodBody(scenario, "NetReadbacks ReadNetReadbacks()");

            // `projCaptured` is the LOCAL projector: on a client it counts what this machine
            // projected, so it reads 0 while remote rounds are arriving fine. The projectile-view
            // row is the opposite number - views built FOR stream projectiles.
            Assert.That(readbacks, Does.Contain("row.StartsWith(\"projView \", System.StringComparison.Ordinal)"),
                "The readback must be scoped to the projectile-view row: `spawned=` is also published " +
                "by the door-drop list, and a last-wins scan would read that one.");
            Assert.That(readbacks, Does.Contain("Pick(row, \"spawned\", rb.PeerProjectiles)"),
                "PeerProjectiles must come from the view row's `spawned`.");
            // Pinned as a CALL, not as the identifier: the comment above names `projCaptured` to
            // explain why it was dropped, and a bare Does.Not.Contain would forbid its own prose.
            Assert.That(readbacks, Does.Not.Contain("Pick(row, \"projCaptured\""),
                "The local projector's counter must not feed the peer-round readback.");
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
