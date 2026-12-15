using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Core.Profiling;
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

        /// <summary>A file under <c>Assets/PfeNet</c> — the shipping session's own assembly, which is
        /// outside <c>Assets/_PFE</c> and so cannot go through <see cref="Read"/>.</summary>
        private static string ReadNet(string file)
        {
            string full = Path.Combine(Root, "Assets", "PfeNet", file);
            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        // ── The host's peer body animation must be OBSERVED, not assumed. ──────────────────────

        [Test]
        public void Animation_TheHostBodyIsSampledBecauseItsCounterLivesOnTheOtherPath()
        {
            // Play-test #13 read `frames=0` on the host beside 473 px of peer travel and called it
            // "the peer slides as a still image". It was the counter, not the picture: the host's peer
            // body is driven by its own CharacterAnimationDriver and returns from ApplyState before
            // the display counters are reachable, so `AnimFrameChanges` is structurally zero there.
            //
            // The fix has three parts, and every one of them is a place this can silently revert to:
            // a counter that the simulated path can move, a per-frame caller that feeds it, and a
            // published token that reads the shape-aware value. Each is pinned separately.
            string body = ReadNet("PfeRemoteBody.cs");
            string session = ReadSession();
            string panel = ReadOverlay();

            Assert.That(body, Does.Contain("public int DrawnFrameChanges"),
                "The simulated body needs its own frame counter; without it `frames=` on the host is "
                + "a zero from an absent source.");

            // The shape-aware selector, pinned as an EXPRESSION rather than as a name: a property
            // that returned `AnimFrameChanges` unconditionally would still be called
            // `AnimationFrameChanges` and would still read 0 on the host.
            Assert.That(body, Does.Contain("public int AnimationFrameChanges => _simulated ? DrawnFrameChanges : AnimFrameChanges;"),
                "AnimationFrameChanges must select the drawn-rig counter for a simulated body and the "
                + "applied-pose delta for a view body.");

            string sample = SourceLint.MethodBody(body, "public void SampleDrawnAnimation()");
            // Guarded on `_simulated`, because a view body's rig is advanced by SetState from the
            // snapshot and sampling it too would count frames this machine did not decide to draw.
            Assert.That(sample, Does.Contain("if (!_simulated || _assembler == null) return;"),
                "SampleDrawnAnimation must only observe simulated bodies that have a rig.");
            Assert.That(sample, Does.Contain("_assembler.CurrentFrame"),
                "The sample must read the rig's own frame, which is the frame its quads were built from.");
            // The first read is a BASELINE. Counting it would report one advance no body ever drew,
            // which is the same class of lie as the zero this counter exists to remove.
            Assert.That(sample, Does.Contain("_lastDrawnFrame < 0"),
                "The first sample must seed the baseline rather than count a change.");
            // And the change must be COUNTED. Reading the frame and discarding it leaves the counter
            // at 0 for a body that is animating — a silent no-op that satisfies every assertion
            // above, which is what the mutation harness caught on the first pass.
            Assert.That(sample, Does.Contain("DrawnFrameChanges++;"),
                "The sample must increment DrawnFrameChanges; observing the frame is not counting it.");

            // The caller. Pinned inside TickDisplayBodyVisuals, which is the one loop that runs on
            // BOTH roles: sampling from the client-only path would leave the host as blind as before.
            string visuals = SourceLint.MethodBody(session, "private void TickDisplayBodyVisuals()");
            Assert.That(visuals, Does.Contain("body.SampleDrawnAnimation();"),
                "The session must sample a simulated body's rig once per render frame.");
            Assert.That(visuals, Does.Contain("if (body.IsSimulated)"),
                "Simulated bodies must be branched on explicitly - they are sampled, not skipped.");
            // And the old shape, which skipped them entirely, must be gone. Pinned as the whole
            // statement because a substring of it would still match a longer condition.
            Assert.That(Regex.IsMatch(visuals, @"(?m)^\s*if \(body != null && !body\.IsSimulated\) body\.TickVisual\(Time\.deltaTime\);\s*$"),
                Is.False,
                "The one-line `!IsSimulated -> TickVisual` form skips authority bodies entirely, which "
                + "is what made the host's animation unobservable.");

            // The published token. `AnimFrameChanges` here would compile, read 0 on the host, and
            // reproduce the original misdiagnosis with a counter that is now correct elsewhere.
            Assert.That(panel, Does.Contain("\" frames=\" + body.AnimationFrameChanges +"),
                "The panel's `frames=` token must publish the shape-aware counter.");
            Assert.That(panel, Does.Not.Contain("\" frames=\" + body.AnimFrameChanges +"),
                "`frames=` must not publish the display-path counter: it is structurally 0 on the host.");
        }

        // ── The camera is the one view element the artifacts could not see. ────────────────────

        [Test]
        public void Camera_IsSampledOnlyFromTheNetCheckTickAndPublishedBesideTheSchema()
        {
            // Play-test #13 lost the client's whole game view for 250 frames with every counter
            // healthy. The camera was unpublished, so the only evidence was the video, and a pixel
            // shift cannot separate "the camera left the player" from "the view zoomed out".
            string scenario = Read(ScenarioRel);
            string check = Read(CheckRel);
            string checker = ReadTool("netcheck.py");

            // The call site, pinned INSIDE the netcheck tick. A bare `Does.Contain("SampleCamera();")`
            // would also match a call placed in the shared per-frame path, where it would add a
            // camera read to every -Perf run and put a native property access inside the measurement
            // window. This is the "not guarded" trap in its usual shape: the substring cannot say
            // WHERE the call is.
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");
            Assert.That(tick, Does.Contain("SampleCamera();"),
                "The camera must be sampled from the netcheck tick, which is the only path a perf "
                + "run does not take.");

            string sample = SourceLint.MethodBody(scenario, "void SampleCamera()");
            Assert.That(sample, Does.Contain("_camera.orthographicSize"),
                "The sample must read the framing, or a zoom is indistinguishable from a move.");
            Assert.That(sample, Does.Contain("follow.target == _player.transform"),
                "The sample must say whether the driver follows the player - that is the cause datum.");

            // Published where the checker looks. `r()` reads the forensics report and coerces to int;
            // these are floats written to the STATUS sidecar beside `net_csv_schema`, so a reader
            // that put them in the report would be invisible and one that read them with `s()` would
            // see every value as missing.
            Assert.That(check, Does.Contain("camera.max_dist = "),
                "PfeNetCheck must publish the camera distance beside net_csv_schema.");
            Assert.That(check, Does.Contain("camera.follows_player = "),
                "PfeNetCheck must publish whether the driver follows the player.");

            Assert.That(checker, Does.Contain("\"visual/camera-follows-player\""),
                "The checker must gate on the camera readback; an unpublished readback is a readback "
                + "nobody reads.");
            Assert.That(checker, Does.Contain("side.status.get(\"camera.max_dist\")"),
                "The checker must read the camera keys from the STATUS sidecar, where they are written.");
            // The accessor trap: `r()` coerces to int and reads the other artifact, so it would
            // silently return the default for every one of these keys and the gate would pass on
            // absence. Pinned as the exact call that must not appear.
            Assert.That(checker, Does.Not.Contain("side.r(\"camera.max_dist\")"),
                "camera.max_dist is a float in the status sidecar; r() reads the report and returns "
                + "an int, so it would read every value as absent.");

            Assert.That(checker, Does.Contain("\"control/camera-parked\": camera_parked"),
                "The camera gate needs its negative control, or it is a pass that cannot fail.");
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

        [Test]
        public void Move_WaitsForThePeerToBeAbleToWalkBeforeWalking()
        {
            // A walk taken alone is not a test of replication. The peer's body exists from the connect
            // handshake - on the HOST that is ~10 s before the peer's own player does - so a move step
            // that only waits for `HasPeer` starts walking while the other machine is still booting.
            //
            // Measured 2026-12-09 on a run whose replication link was working: host walked on rows
            // 2972..3235, the client's body first moved at 3299. `move/overlaps` reported it, and
            // smoothness and animation were answered about a stationary body.
            string scenario = Read(ScenarioRel);

            // The two readbacks the gate is built from, parsed from the panel's own body row.
            string readbacks = SourceLint.MethodBody(scenario, "NetReadbacks ReadNetReadbacks()");
            Assert.That(readbacks, Does.Contain("Pick(row, \"cmd\""),
                "The peer's applied-command count must be read from the body row: it is the only " +
                "host-side evidence that the peer is sending intent.");
            Assert.That(readbacks, Does.Contain("\"(no unit)\""),
                "The peer's unit-record marker must be read from the body row: a body built from the " +
                "connect-time spawn has no unit yet, and that is the placeholder this gate excludes.");
            Assert.That(readbacks, Does.Contain("rb.PeerCommands"),
                "and the parsed value must land on the readback the step reads.");

            // The gate itself, scoped to the move case block: the fire step has its own `HasPeer`
            // guard, so a body-wide assertion would be satisfied by the wrong phase.
            string move = SourceLint.MethodBody(scenario, "case PhaseNetMove:");
            Assert.That(move, Does.Contain("rb.IsHost && !(rb.PeerHasUnit && rb.PeerCommands > 0)"),
                "The HOST's move step must wait until the peer's body is backed by a unit AND has " +
                "applied a command. Without it the host walks during its own boot.");

            // Ordering, not presence: a gate that runs after the baselines are sampled and the keys
            // pressed is decoration. `_netStepSampled` is the line that commits to walking.
            int gate = move.IndexOf("rb.PeerHasUnit && rb.PeerCommands > 0", System.StringComparison.Ordinal);
            int commit = move.IndexOf("_netStepSampled = true", System.StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThan(0), "The gate must be in the move case block.");
            Assert.That(commit, Is.GreaterThan(gate),
                "The gate must run BEFORE the step commits to walking, or it cannot stop the walk.");

            // The client is the other half: it must NOT be gated on its peer's commands, because the
            // peer it draws is the host's view body and a view never applies a command. Gating it
            // would make the client's move phase unsatisfiable.
            Assert.That(move, Does.Contain("if (rb.IsHost &&"),
                "The gate must be host-only; a view body's `cmd` is always 0, so gating the client on " +
                "it would hang its move phase until the timeout.");
        }

        /// <summary>Step names from the player's table rows.</summary>
        private static List<string> PlayerSteps(string scenario)
        {            var names = new List<string>();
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
            string inject = SourceLint.MethodBody(scenario, "void InjectNetKeyboard()");

            // The Input System device holds its state until it is changed, so a walk that is never
            // released keeps walking through every later phase. That is not cosmetic: the hold phase
            // would sample positions that are still moving, and the next run's baselines would be
            // taken from a player mid-stride.
            //
            // The RELEASE itself moved out of Enter and into InjectNetKeyboard, which derives the
            // movement bit from the phase. Two injection points was the bug: a device keeps the LAST
            // state queued in a frame, so a dismissal press made on the frame a step ended was
            // silently thrown away by the release that followed it. What Enter must do now is only
            // say that the walk is over - and unconditionally, because leaving the flag set through
            // Enter(PhaseNetMove) let a second move step walk before its arming wait had confirmed
            // the peer's body existed.
            Assert.That(Regex.IsMatch(enter, @"(?m)^\s*_netKeysHeld = false;\s*$"),
                "Enter must end the walk UNCONDITIONALLY, so the release is written on the same "
                + "frame by the one injection point. A guarded assignment passes a substring test "
                + "while leaving the latch set across Enter(PhaseNetMove) - which is the bug: the "
                + "second move step then walks before its arming wait has confirmed the peer's body.");
            AssertAbsent(enter, "InjectKeys(",
                "Enter must NOT queue a keyboard state: a second state in one frame replaces the "
                + "first, which is how a dismissal press went missing.");

            Assert.That(inject, Does.Contain("_netPhase == PhaseNetMove && _netKeysHeld"),
                "The movement bit must come from the phase AND the arming latch - a step that is "
                + "still waiting for the peer's body must not walk, or it walks alone.");
            Assert.That(inject, Does.Contain("if (walking || mask != _netKeyMask)"),
                "The release is the mask losing its movement bit, and it must be queued even though "
                + "the state only changed once - otherwise the walk leaks into the next phase.");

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
            //
            // The pinned assignment moved from `= HarnessFrameRate` to `= wanted` when perf mode was
            // added: the rate is now derived (`PerfMode ? -1 : HarnessFrameRate`) rather than fixed.
            // This lint keeps its own claim - the cap is a NAMED constant and it is still applied on a
            // normal run - and `Perf_LeavesTheFrameLimiterUncappedOnlyWhenAsked` owns the other half.
            string enforce = SourceLint.StripCommentsAndStrings(
                SourceLint.MethodBody(check, "public static void EnforceFrameRate()"));
            Assert.That(enforce, Does.Contain("Application.targetFrameRate = wanted"),
                "EnforceFrameRate must apply the computed rate.");
            Assert.That(enforce, Does.Contain("if (Application.targetFrameRate != wanted)"),
                "and the assignment has to be guarded by a comparison that can actually be true - a " +
                "presence check alone is satisfied by an assignment behind `if (false)`.");
            Assert.That(enforce, Does.Contain(": HarnessFrameRate"),
                "The non-perf branch of the derivation must be the named constant, not a literal 60. " +
                "The scenario sizes its CSV arrays from the same constant.");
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
            //
            // The rate is no longer a single constant: an unthrottled perf run produces frames at
            // several times the pin, so the budget is computed from a per-mode `assumedFps`. Both
            // branches are pinned, because a budget sized only for 60 Hz is exactly the run that
            // overruns - and an overrun used to surface as an IndexOutOfRange counted as a tick
            // exception rather than as a too-small budget.
            string scenario = Read(ScenarioRel);
            Assert.That(scenario, Does.Contain("PfeNetCheck.HarnessFrameRate"),
                "The scenario must size its per-frame arrays from the harness frame rate, not from " +
                "an unrelated -frames argument that knows nothing about the time budget.");
            Assert.That(scenario, Does.Contain(
                    "int assumedFps = PerfModeRequested ? PerfFrameRateCeiling : PfeNetCheck.HarnessFrameRate;"),
                "The array budget's rate must be the perf ceiling when perf mode is on and the pin " +
                "otherwise. One value for both modes overruns on the unthrottled one.");
            Assert.That(scenario, Does.Contain("Mathf.CeilToInt(_netTotalSeconds * assumedFps)"),
                "The array budget has to be the seconds budget converted at that rate.");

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

            // The cache must refuse a STRICTLY SHORTER snapshot (teardown), while STILL refreshing
            // on equal size so the sidecar carries end-of-run counters. Measured 2026-12-11 on a
            // `-Perf` run: `<=` froze `_rowCache` on the first 34-row publish at tick 17 (leaving
            // `mirroring=0`, `world=unknown` for a 25,000-frame run).
            Assert.That(refresh, Does.Contain("if (live.Count < _rowCache.Count) return;"),
                "RefreshRows must refuse a strictly shorter snapshot while refreshing equal-size " +
                "updates so live counters do not freeze at boot.");
            AssertAbsent(refresh, "live.Count <= _rowCache.Count",
                "<= freezes the row cache on the first full-size publish (tick 17), dropping every " +
                "later counter update.");
            int keepGuard = refresh.IndexOf("if (live.Count < _rowCache.Count) return;",
                                            System.StringComparison.Ordinal);
            int clearAt = refresh.IndexOf("_rowCache.Clear()", System.StringComparison.Ordinal);
            Assert.IsTrue(clearAt >= 0, "RefreshRows must still replace the cache when it does accept.");
            Assert.Less(keepGuard, clearAt,
                "The size guard must run BEFORE the clear, or the partial snapshot is copied anyway.");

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

        [Test]
        public void AppendRowKeys_TwoRowsSharingALabelKeepTheFirst()
        {
            // The exact client pair from run 20261211_213308. `world contract …` also opens with the
            // bare label `world`, and last-wins replaced the checker's row with one that has no
            // `world=` in it — `check_world`'s split then raised IndexError and the assertion reported
            // a checker crash instead of the match the first row carried.
            string text = RowKeysFor(
                "world=match  localRooms=4  hostRooms=4",
                "world contract rx=1  tx=0  bad=0  blocked=0");

            Assert.That(text, Does.Contain("rowtext.world = world=match"),
                "the first row under a name must win, so the checker reads the verdict row");
            Assert.That(text, Does.Not.Contain("rowtext.world = world contract"),
                "absent control: the second row must not overwrite the first");
            Assert.That(text, Does.Contain("row.rx = 1"),
                "the losing row's own keys must still be published — only its name is taken");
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
            // the headless branch and neither may reappear in any rendering branch. Pinning the pair
            // as a forbidden substring was the previous shape and it forbade the only correct place
            // to put them - a lint that has to be deleted to fix a bug is not a guard.
            //
            // The branch is `$renders` rather than `$Record` since perf mode and the overlay were
            // added: there are now THREE reasons a run must render (recording, the overlay, perf
            // timing), and the headless branch is the negation of all three. Keying this on `$Record`
            // would have gone on passing while a perf run was launched headless - measuring an empty
            // pipeline - because -Perf never sets $Record.
            string headless = SourceLint.MethodBody(ps1, "if (-not $renders)");
            Assert.That(headless, Does.Contain("'-batchmode'"),
                "A non-rendering run must stay in -batchmode; it is what keeps it cheap.");
            Assert.That(headless, Does.Contain("'-nographics'"),
                "A non-rendering run must stay headless.");
            Assert.That(ps1, Does.Contain("$renders = [bool]($Record -or $VisualDebug -or $Perf)"),
                "The headless branch must be the negation of ALL THREE rendering reasons. A flag " +
                "missing from this union is a run that renders nothing while claiming to measure " +
                "something.");

            // The perf branch is the other half of the same claim: it renders, so it must not carry
            // either headless flag - and it must pin the window size, because two perf runs at
            // different resolutions differ by the fill rate and would be compared as builds.
            //
            // Matched in its QUOTED form, because the branch's own comment names both flags to explain
            // why they are absent. A bare-substring assertion here failed on the explanation, not the
            // code - and would have to be deleted to be fixed, which is not a guard.
            string perfBranch = SourceLint.MethodBody(ps1, "} elseif ($Perf) {");
            Assert.That(perfBranch, Does.Not.Contain("'-batchmode'"),
                "A perf run must not be launched with -batchmode: it blanks the back buffer, so the " +
                "frame time describes an empty pipeline.");
            Assert.That(perfBranch, Does.Not.Contain("'-nographics'"),
                "A perf run must not be launched with -nographics: there is no swapchain to measure.");
            Assert.That(perfBranch, Does.Contain("'-screen-width'"),
                "A perf run must fix its render size; a resolution that varies between runs is a " +
                "fill-rate difference reported as a build difference.");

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

            // The important-message popup sets ModalInputBlocked while it is up, ControlActive folds
            // that in, and LocalPlayerInputSampler zeroes the move vector when ControlActive is false.
            // So a headless walk cannot start until something presses a key - the popup's own
            // dismissal rule (ImpMessView.AnyPressThisFrame: any key, or any mouse button).
            Assert.That(scenario, Does.Contain("const Key DismissKey = Key.F7"),
                "The nudge must use F7: F1-F6 and F8-F10 are debug overlays, F11 is fullscreen, and " +
                "the rest of the keyboard is bound by InputReader.");
            Assert.That(input, Does.Not.Contain("/f7"),
                "F7 must stay unbound in InputReader, or the nudge would also trigger a game action.");

            // The chord table, not a per-frame concatenation: `KeyboardState` throws on Key.None, so
            // the array cannot be padded to a fixed length and sliced - the unused tail has to be
            // absent, which means one array per combination, built once because the move phase
            // measures timing.
            Assert.That(scenario, Does.Contain("_chords = new Key[8][];"),
                "The keyboard states must be built once into the mask table: the move phase measures " +
                "timing, so it cannot allocate per frame.");
            Assert.That(scenario, Does.Contain("_chords[mask] = chord.ToArray();"),
                "Each mask needs its own array - a shared one padded with Key.None throws inside " +
                "KeyboardState.");

            string inject = SourceLint.MethodBody(scenario, "void InjectNetKeyboard()");
            Assert.That(inject, Does.Contain("gateClosed && pulse"),
                "The dismiss chord must be gated on the player NOT being in control. Sent " +
                "unconditionally it would fire F7 and E into every healthy run, and a key that is " +
                "pressed for no reason is a second variable in the one phase that measures movement.");
            Assert.That(inject, Does.Contain("(_frame & 1) == 0"),
                "It must ALTERNATE. The popup and the dialogue both dismiss on a press EDGE, so a " +
                "key held down is one edge and then silence - a blocker that appears later would " +
                "never be dismissed.");
            Assert.That(inject, Does.Contain("InjectKeys(_chords[mask])"),
                "The one injection point must be the mask lookup, or the table decides nothing.");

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

        [Test]
        public void Steps_CloseThePipBuckOnlyWhileItIsOnScreen()
        {
            // The third blocker, and the only one that is not a gate on the input at all: the
            // PipBuck acquires the interface pause gate, so it freezes the WORLD and leaves
            // ControlActive open. Measured 2026-12-09 22:51 - an attack click with a vendor under the
            // cursor opened its trade page at row 1910 of 2154 and it stayed up until the run gave
            // up, covering the view and pinning the world.
            string scenario = Read(ScenarioRel);
            string input = Read("Core/Input/InputReader.cs");

            Assert.That(input, Does.Contain("\"<Keyboard>/tab\""),
                "The close key must be the one InputReader binds to PipToggle; a different key here " +
                "would press nothing the device listens for.");
            Assert.That(scenario, Does.Contain("const Key PipCloseKey = Key.Tab"),
                "The PipBuck is closed with the key InputReader binds to PipToggle.");

            // The ONE thing that makes this safe. OnOff is a TOGGLE, so a press made "to be sure"
            // opens the device - the exact symptom this is here to clear.
            Assert.That(scenario, Does.Contain("_pipBuck.IsOpen"),
                "The press must be gated on the device's own open flag. Gated on `paused` it would " +
                "press Tab during S.A.T.S. and open a device nobody asked for.");
            string inject = SourceLint.MethodBody(scenario, "void InjectNetKeyboard()");
            int gate = inject.IndexOf("pipOpen && pulse", System.StringComparison.Ordinal);
            int press = inject.IndexOf("mask |= 4", System.StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "The PipBuck branch must consult the open flag and the pulse.");
            Assert.That(press, Is.GreaterThan(gate),
                "The open-flag test must come BEFORE the bit is set, or the branch is decoration.");
            Assert.That(inject, Does.Contain("_pipCloseCooldown = PipCloseCooldownFrames"),
                "A refused close must not be re-pressed on the next frame: the key is a toggle, so " +
                "pressing again reopens what the last press closed.");

            // And it must be visible in the artifact. `paused` cannot say it: the pause gate is also
            // S.A.T.S., so a reader would "explain" a frozen walk with a device nobody opened.
            string checker = ReadTool("netcheck.py");
            Assert.That(checker, Does.Contain("PIP_OPEN_BUDGET_ROWS"),
                "The checker needs a budget for how long the device may stay on screen, or a run " +
                "that never closed it reads as healthy.");
            Assert.That(checker, Does.Contain("def check_overlay(self)"),
                "The budget must be enforced by an assertion, not only recorded.");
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

        // ── Row naming: the label a checker addresses, not the first key ────────────────────────
        //
        // The rest of this fixture pins source text because the harness needs two live players.
        // These do not need that crutch: `AppendRowKeys` is a pure function of its arguments, so the
        // naming rule is executed here rather than read.
        //
        // It earns the attention because its drift is invisible in a log. Measured 2026-12-11: the
        // client published `drops spawned=0 …` and `projView spawned=11 …`, both named after their
        // first key, so the second silently overwrote the first under `rowtext.spawned` — and
        // `visual/projectile-origin` reported "published no projView row" while the row it wanted sat
        // in the file under a name nobody asks for.

        /// <summary>Run the real formatter over the given rows, as the sidecar writer does.</summary>
        private static string RowKeysFor(params string[] rows)
        {
            var text = new StringBuilder();
            var seen = new HashSet<string>();
            foreach (string row in rows) PfeNetCheck.AppendRowKeys(text, row, seen);
            return text.ToString();
        }

        [Test]
        public void AppendRowKeys_ALabelLedRowIsNamedAfterItsLabel()
        {
            // The exact shape the client published in run 20261211_201631.
            string text = RowKeysFor(
                "projView spawned=11  updated=54  firstPeer=(1335,200)  catalog=213");

            Assert.That(text, Does.Contain("rowtext.projView = projView spawned=11"),
                "a label-led row must publish under its label; naming it after the first key " +
                "(`spawned`) is a name no checker asks for");
            Assert.That(text, Does.Not.Contain("rowtext.spawned"),
                "absent control: with a label present, the first key must not name the row");
        }

        [Test]
        public void AppendRowKeys_TwoLabelLedRowsDoNotCollide()
        {
            // Both of these open with `spawned=`, which is why the label has to win.
            string text = RowKeysFor(
                "drops spawned=0  removed=0  unknownContent=0",
                "projView spawned=11  updated=54  firstPeer=(1335,200)");

            Assert.That(text, Does.Contain("rowtext.drops = drops spawned=0"),
                "the door-drop row must keep its own name");
            Assert.That(text, Does.Contain("rowtext.projView = projView spawned=11"),
                "the projectile-view row must not be overwritten by the door-drop row");
        }

        [Test]
        public void AppendRowKeys_AKeyLedRowIsStillNamedAfterItsKey()
        {
            // The absent control for the change above: rows that open with `key=value` must be
            // untouched, or every existing `rowtext.<key>` reader breaks at once.
            string text = RowKeysFor("projUnits=27  projPlayers=0  localProj=1");

            Assert.That(text, Does.Contain("rowtext.projUnits = projUnits=27"),
                "a key-led row must still be named after its first key");
            Assert.That(text, Does.Contain("row.projPlayers = 0"),
                "the per-key lines must still be published");
        }

        // ── Perf mode, the A/B gate and the review media ────────────────────────────────────────
        //
        // Three cross-language contracts, none of which a compile can check: the frame limiter's
        // uncapped branch, the CSV schema the player writes against the one the checker demands, and
        // the orchestrator's refusal of a contaminated baseline. Each is a green run about nothing
        // when it drifts, which is why they are pinned in source.

        /// <summary>The CSV columns schema 3 added, in the order <c>BuildCsv</c> writes them.</summary>
        private static readonly string[] NetCsvSchema3Columns =
        {
            "reconcileErrPx", "reconcileSnaps", "facingLocal", "facingPeer",
            "animFrames", "wpnOffPx", "bytesOutBps", "bytesInBps", "snapJitterMs",
        };

        /// <summary>The CSV columns schema 4 added: why the input gate was shut, one per cause, plus
        /// the one blocker that never closes it. See <c>NetCsvSchema</c> for the measurement.</summary>
        private static readonly string[] NetCsvSchema4Columns =
        {
            "scriptLock", "modalBlocked", "pipOpen",
        };

        [Test]
        public void Perf_LeavesTheFrameLimiterUncappedOnlyWhenAsked()
        {
            // The 60 Hz pin makes a frame a predictable slice of wall time - and makes every frame
            // 16.67 ms of idle, so a 4 ms regression is invisible. Perf mode must therefore write
            // "uncapped", and must write it through a CONDITION rather than by dropping the pin
            // entirely: the pin is what keeps a normal run's frame count a duration.
            string check = Read(CheckRel);
            string body = SourceLint.MethodBody(check, "public static void EnforceFrameRate()");

            Assert.That(body, Does.Contain("PfeNetHarnessFlags.PerfMode"),
                "EnforceFrameRate must consult the perf flag; without it the flag exists and nothing "
                + "reads it, which is a switch that silently does nothing.");
            Assert.That(body, Does.Contain("? -1 : HarnessFrameRate"),
                "Perf mode must set the limiter to -1 (Unity's \"no cap from me\") and every other "
                + "run to the harness pin. Any other arithmetic here is a third pacing mode nobody "
                + "documented.");
            Assert.That(body, Does.Contain("Application.targetFrameRate = wanted"),
                "The assignment has to use the computed value, or the ternary is decoration.");

            // The reverse: a normal run must still be pinned. A file that wrote -1 unconditionally
            // would satisfy every assertion above and make every earlier run's frame budget a lie.
            AssertAbsent(body, "targetFrameRate = -1;",
                "An unconditional -1 unpins the default run, whose phase timeouts are expressed in "
                + "seconds and whose CSV is sized from the pin.");
        }

        [Test]
        public void Perf_FlagsStayOutOfTheSessionNamespace()
        {
            // The same rule HarnessFlags_StayOutOfTheSessionNamespace enforces for the forensics
            // flags, applied to the three this change adds. -pfe-scenario-* belongs to the phase
            // machine and -pfe-forensics-* to the sidecar writer; neither is in -pfe-net-*.
            string scenario = Read(ScenarioRel);
            Assert.That(scenario, Does.Contain("\"-pfe-scenario-perf\""),
                "Perf mode needs its own flag on the phase machine.");
            Assert.That(scenario, Does.Contain("\"-pfe-scenario-visual-debug\""),
                "The overlay needs its own flag: recording renders the frame, the overlay also draws "
                + "into it, and a perf baseline has to reject either one independently.");

            string check = Read(CheckRel);
            Assert.That(check, Does.Contain("\"-pfe-forensics-git-rev\""),
                "Provenance is passed in by the orchestrator; a player cannot run git.");
            Assert.That(check, Does.Contain("\"-pfe-forensics-git-dirty\""));
            AssertAbsent(check, "\"-pfe-net-",
                "A flag in the session's namespace disables the session before it starts.");

            // And the orchestrator must actually pass what the players read.
            string script = ReadTool("Run-NetCheck.ps1");
            Assert.That(script, Does.Contain("'-pfe-scenario-perf'"),
                "The orchestrator must ask for perf mode, or -Perf changes nothing about the player.");
            Assert.That(script, Does.Contain("'-pfe-scenario-visual-debug'"));
            Assert.That(script, Does.Contain("'-pfe-forensics-git-rev'"));
            Assert.That(script, Does.Contain("'-pfe-forensics-git-dirty'"));
        }

        [Test]
        public void Orchestrator_RefusesToContaminateAPerfBaseline()
        {
            // A perf run that quietly recorded, or drew an overlay, is a baseline with a periodic
            // spike - worse than no baseline, because it is a number somebody compares against. The
            // refusal has to happen BEFORE the players launch: a warning after two headless players
            // have burned their budgets is a run directory full of artifacts for a measurement that
            // was never valid.
            string script = ReadTool("Run-NetCheck.ps1");
            Assert.That(script, Does.Contain("if ($Perf -and $Record)"),
                "The orchestrator must refuse -Perf with -Record.");
            Assert.That(script, Does.Contain("if ($Perf -and $VisualDebug)"),
                "and -Perf with -VisualDebug.");

            // Both refusals must be BEFORE the player is located, or the refusal costs a launch.
            int refuseRecord = script.IndexOf("if ($Perf -and $Record)", System.StringComparison.Ordinal);
            int refuseOverlay = script.IndexOf("if ($Perf -and $VisualDebug)", System.StringComparison.Ordinal);
            int locatePlayer = script.IndexOf("Step 'Locating the Development player'", System.StringComparison.Ordinal);
            Assert.That(refuseRecord, Is.GreaterThan(0));
            Assert.That(refuseOverlay, Is.GreaterThan(0));
            Assert.That(locatePlayer, Is.GreaterThan(0));
            Assert.That(refuseRecord, Is.LessThan(locatePlayer),
                "The -Perf/-Record refusal must run before the player is located, so a refused "
                + "combination costs nothing.");
            Assert.That(refuseOverlay, Is.LessThan(locatePlayer));

            // And the rendering decisions must be driven by one flag, not by -Record alone. A perf
            // run that kept -batchmode would measure an empty pipeline: a headless player has no
            // swapchain, so every ftGpu_ms is 0 and the comparison is between two zeros.
            Assert.That(script, Does.Contain("$renders = [bool]($Record -or $VisualDebug -or $Perf)"),
                "One derived flag decides -batchmode, the window style and the frame budget; three "
                + "separate tests of the three switches is three chances to disagree.");
            Assert.That(script, Does.Contain("if (-not $renders)"),
                "The batchmode/nographics branch must be driven by the derived flag.");
        }

        [Test]
        public void Csv_SchemaIsBumpedAndTheCheckerDemandsIt()
        {
            // Adding columns is free in JsonUtility terms and NOT free in checker terms: an older
            // player writes a CSV with none of them, and a checker that read the absent columns
            // would report "the peer never animated" about a file that has no such column - a
            // confident diagnosis of the artifact instead of "this player is older than this
            // checker". The schema constant is the only thing that can tell them apart.
            string scenario = Read(ScenarioRel);
            string checker = ReadTool("netcheck.py");

            Match declared = Regex.Match(scenario, @"public const int NetCsvSchema = (\d+);");
            Assert.IsTrue(declared.Success, "The player must publish a CSV schema constant.");
            string playerSchema = declared.Groups[1].Value;

            Match required = Regex.Match(checker, @"^NET_CSV_SCHEMA = (\d+)\r?$",
                RegexOptions.Multiline);
            Assert.IsTrue(required.Success, "The checker must declare the CSV schema it reads.");
            Assert.AreEqual(playerSchema, required.Groups[1].Value,
                "The player writes CSV schema " + playerSchema + " and the checker reads " +
                required.Groups[1].Value + ". One of the two was bumped without the other, so every "
                + "run is now either a false stale-player report or a silent misread.");

            // Every new column must be in the header the player writes AND in the row it writes.
            string csv = SourceLint.MethodBody(scenario, "string BuildCsv()");
            foreach (string column in NetCsvSchema3Columns)
            {
                Assert.That(csv, Does.Contain(column),
                    "Column " + column + " is declared by the schema bump but never written by "
                    + "BuildCsv, so the checker would read an empty column and report a fault.");
            }
            foreach (string column in NetCsvSchema4Columns)
            {
                Assert.That(csv, Does.Contain(column),
                    "Column " + column + " is declared by the schema-4 bump but never written by "
                    + "BuildCsv, so the checker would read an empty column and report a fault.");
            }
        }

        [Test]
        public void Checker_ReadsEveryColumnThePlayerWrites()
        {
            // The other half of the same contract: a column the player writes and the checker never
            // mentions is dead weight that reads as coverage. Checked as a set rather than one by one
            // so a new column cannot be added to the CSV without a decision about who reads it.
            string scenario = Read(ScenarioRel);
            string checker = ReadTool("netcheck.py");
            string csv = SourceLint.MethodBody(scenario, "string BuildCsv()");

            foreach (string column in NetCsvSchema3Columns)
            {
                Assert.That(csv, Does.Contain(column), "not written by BuildCsv: " + column);
                Assert.That(checker, Does.Contain("\"" + column + "\""),
                    "The player writes " + column + " and netcheck.py never names it: the column "
                    + "exists, costs bytes in every row, and decides nothing.");
            }
            foreach (string column in NetCsvSchema4Columns)
            {
                Assert.That(csv, Does.Contain(column), "not written by BuildCsv: " + column);
                Assert.That(checker, Does.Contain("\"" + column + "\""),
                    "The player writes " + column + " and netcheck.py never names it: the column "
                    + "exists, costs bytes in every row, and decides nothing.");
            }
        }

        [Test]
        public void Perf_SteadyStateWindowIsOpenedByTheScenario()
        {
            // The recorder's window is normally opened by PfePerfScenario's warmup phase. A netcheck
            // run has no such phase, so without an explicit call the window never opens and every
            // number in frames_*.csv describes boot - a file full of measurements of the wrong thing.
            string scenario = Read(ScenarioRel);
            Assert.That(scenario, Does.Contain("PfeFrameSeriesRecorder.NotifySteadyStateStart()"),
                "The netcheck phase machine must open the recorder's steady window itself.");

            string body = SourceLint.MethodBody(scenario, "void NotifyNetSteadyState()");
            Assert.That(body, Does.Contain("if (_netSteadyNotified) return;"),
                "Opening the window twice slides it forward to wherever the run happens to be, "
                + "dropping the frames it had already measured. Every step's exit path reaches the "
                + "enemy phase's completion, so a second call is one branch away.");

            // And it must be called from the enemy phase's success path, not from Configure: the
            // whole point of the boundary is that the world is populated and the handshake is over.
            string advance = SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)");
            Assert.That(advance, Does.Contain("NotifyNetSteadyState();"),
                "The steady window must be opened when the enemy phase completes.");
            AssertAbsent(SourceLint.MethodBody(scenario, "void Configure(string[] args)"),
                "NotifyNetSteadyState()",
                "Configure runs before the world exists; opening the window there measures boot.");
        }

        [Test]
        public void Pacing_IsPublishedByThePlayerAndRequiredByTheChecker()
        {
            // Nine keys, one writer, one reader. A key the player stops writing must be a named
            // missing-key report and not a silent default - and a key the checker stops requiring
            // is a readback nobody would notice going absent.
            string check = Read(CheckRel);
            string checker = ReadTool("netcheck.py");
            string status = SourceLint.MethodBody(check, "string BuildStatus(string reason)");

            foreach (string key in new[]
                     {
                         "vsync_count", "target_frame_rate", "unthrottled", "perf_mode",
                         "visual_debug", "record_fps", "net_csv_schema", "git_rev", "git_dirty",
                     })
            {
                Assert.That(status, Does.Contain("\"" + key + " = \""),
                    "PfeNetCheck.BuildStatus must publish " + key + ".");
                Assert.That(checker, Does.Contain("\"" + key + "\""),
                    "netcheck.py never names " + key + ": the pacing block is published and "
                    + "nothing reads it.");
            }

            // `unthrottled` has to be OBSERVED, not echoed from the request. The limiter is
            // re-asserted every frame precisely because FishNet writes 500 back on connect, so the
            // requested value is not evidence that it stuck.
            Assert.That(status, Does.Contain("QualitySettings.vSyncCount == 0 && Application.targetFrameRate <= 0"),
                "`unthrottled` must be derived from the live limiter state. Echoing perf_mode would "
                + "report a run as unthrottled when its pin had already been overwritten.");
        }

        [Test]
        public void Goals_ConfigNamesMetricsTheCheckerPublishes()
        {
            // A goal whose key does not match a published metric prints a header, no rows, and - with
            // --enforce-goals - a failure about the config rather than about the build. The set is
            // derived from collect_metrics' return keys so adding a metric is one edit.
            string checker = ReadTool("netcheck.py");
            string goals = ReadTool("net_goals.json");

            // One group with a non-capturing alternation, on ONE line: every value in
            // collect_metrics' return dict is produced by exactly one of these four call shapes, and
            // splitting the pattern across source lines silently stops it being a single literal.
            const string publishedShape =
                "\"(\\w+\\.\\w+)\": (?:_percentile|_mean|side\\.tickable|\\(None if)";

            var published = new HashSet<string>();
            foreach (Match m in Regex.Matches(checker, publishedShape))
            {
                published.Add(m.Groups[1].Value);
            }
            Assert.That(published.Count, Is.GreaterThanOrEqualTo(10),
                "No metric keys extracted from collect_metrics: the extraction broke, and an empty "
                + "set would make every goal below fail for the wrong reason.");

            var named = new HashSet<string>();
            foreach (Match m in Regex.Matches(goals, "\"(host|client)\\.([\\w.]+)\"\\s*:"))
            {
                named.Add(m.Groups[2].Value);
            }
            Assert.That(named.Count, Is.GreaterThan(0), "net_goals.json names no metric.");

            foreach (string metric in named)
            {
                Assert.That(published, Does.Contain(metric),
                    "net_goals.json has a goal for `" + metric + "`, which collect_metrics does not "
                    + "publish. The scorecard would print NO DATA for it forever.");
            }
        }

        [Test]
        public void Perf_EveryNewAssertionHasANegativeControlWithAMutator()
        {
            // The rule the whole checker rests on: an assertion nothing can make fail is not a test.
            // Checked textually here because the real proof runs in `netcheck.py --self-test`, and
            // this lint is what stops a control id being registered without its mutator - a state
            // that reads as coverage in the cases() table and fails at run time with a message about
            // the checker rather than the build.
            string checker = ReadTool("netcheck.py");

            var controls = new HashSet<string>();
            foreach (Match m in Regex.Matches(checker, "\"(control/[a-z-]+)\""))
            {
                controls.Add(m.Groups[1].Value);
            }
            Assert.That(controls.Count, Is.GreaterThanOrEqualTo(35),
                "Expected the full control set; found " + controls.Count + ".");

            var registered = new HashSet<string>();
            foreach (Match m in Regex.Matches(checker, "\"control/[a-z-]+\"\\s*\\)"))
            {
                registered.Add(m.Groups[0].Value.Trim().TrimEnd(')', ' ').Trim('"'));
            }

            // The mutator registry is the dict literal keyed by control id.
            int registryAt = checker.IndexOf("mutators = {", System.StringComparison.Ordinal);
            Assert.That(registryAt, Is.GreaterThan(0), "No mutator registry found.");
            string registry = checker.Substring(registryAt);
            foreach (string control in registered)
            {
                Assert.That(registry, Does.Contain("\"" + control + "\": "),
                    control + " is registered on an assertion but has no mutator, so its assertion "
                    + "is a pass that cannot fail.");
            }
        }

        [Test]
        public void Review_TheContactSheetJoinsThroughTheManifestTheScenarioWrites()
        {
            // Three artifacts, three clocks, one join. The PNG series is numbered by CAPTURE index,
            // which is unrelated to anything in either CSV; `frames.txt` is the only file that maps a
            // capture to a scenario frame. A reviewer that guessed the join would caption the wrong
            // picture, which is worse than captioning none.
            string scenario = Read(ScenarioRel);
            Assert.That(scenario, Does.Contain("file,scenarioFrame,phase"),
                "The scenario must write the manifest header netreview.py parses.");

            string review = ReadTool("netreview.py");
            Assert.That(review, Does.Contain("scenarioFrame"),
                "netreview.py must join through the manifest, not through the capture index.");
            Assert.That(review, Does.Contain("\"frames\""),
                "and it must look in the per-side `frames/` directory the recorder writes.");
            Assert.That(review, Does.Contain("unityFrame"),
                "The scenario CSV and the frame series are written by different components with "
                + "different frame counters; `unityFrame` is the join that cannot drift.");

            // And the orchestrator must call it, or none of the above ever runs.
            string script = ReadTool("Run-NetCheck.ps1");
            Assert.That(script, Does.Contain("netreview.py"),
                "Run-NetCheck.ps1 must invoke the reviewer.");
            Assert.That(script, Does.Contain("--strip"),
                "The telemetry strip is a second pass, after the video exists.");
        }

        [Test]
        public void Review_IsBuiltBeforeTheStitchDeletesTheFrames()
        {
            // The stitch deletes the PNG series unless -KeepFrames is set. A contact sheet built from
            // deleted frames is an empty picture that still reports success, so the ORDER of the two
            // steps is load-bearing and not obvious from either one alone.
            string script = ReadTool("Run-NetCheck.ps1");
            int sheet = script.IndexOf("Step 'Building the anomaly contact sheet'", System.StringComparison.Ordinal);
            int stitch = script.IndexOf("Step 'Stitching the review video'", System.StringComparison.Ordinal);
            int strip = script.IndexOf("Step 'Burning the telemetry strip'", System.StringComparison.Ordinal);

            Assert.That(sheet, Is.GreaterThan(0), "The contact sheet step is missing.");
            Assert.That(stitch, Is.GreaterThan(0), "The stitch step is missing.");
            Assert.That(strip, Is.GreaterThan(0), "The telemetry strip step is missing.");
            Assert.That(sheet, Is.LessThan(stitch),
                "The contact sheet must be built BEFORE the stitch, which deletes the PNG series.");
            Assert.That(stitch, Is.LessThan(strip),
                "The telemetry strip needs review.webm, so it runs after the stitch.");
        }

        [Test]
        public void Overlay_DoesNoWorkWhenItWasNotAskedFor()
        {
            // The overlay is opt-in and must cost nothing when off. Two things make that true, and
            // both are source facts: the component is only ADDED under the flag, and its OnGUI
            // early-returns before it resolves a camera or allocates a style.
            string session = ReadShipping("Assets/PfeNet/PfeReplicationSession.cs");
            Assert.That(session, Does.Contain("PfeNetHarnessFlags.VisualDebug"),
                "The overlay component must be created only when the flag is set.");

            // Order, not presence: an `AddComponent` above the flag check adds the component on
            // every run and merely hides it, which pays the OnGUI call forever.
            int guard = session.IndexOf("PfeNetHarnessFlags.VisualDebug", System.StringComparison.Ordinal);
            int add = session.IndexOf("AddComponent<PfeNetSyncDebugOverlay>", System.StringComparison.Ordinal);
            Assert.That(add, Is.GreaterThan(0), "The session never creates the overlay at all.");
            Assert.That(guard, Is.LessThan(add),
                "The flag must be tested BEFORE the component is added. Adding it unconditionally "
                + "and hiding it inside OnGUI still pays a scripted GUI call on every frame of every "
                + "run, which is exactly the cost a perf baseline must not carry.");

            string overlay = ReadShipping("Assets/PfeNet/PfeNetSyncDebugOverlay.cs");
            string onGui = SourceLint.MethodBody(overlay, "void OnGUI()");
            Assert.That(onGui, Does.Contain("PfeNetHarnessFlags.VisualDebug"),
                "OnGUI must check the flag: the flag can be cleared between runs in one process, and "
                + "a component that exists is not a component that was asked for.");
            int earlyOut = onGui.IndexOf("PfeNetHarnessFlags.VisualDebug", System.StringComparison.Ordinal);
            int camera = onGui.IndexOf("Camera.main", System.StringComparison.Ordinal);
            Assert.That(camera, Is.GreaterThan(0),
                "The overlay must project through the camera; if this is absent the extraction "
                + "broke and the ordering assertion below would compare against -1.");
            Assert.That(earlyOut, Is.LessThan(camera),
                "The flag must be read BEFORE the camera is resolved. Resolving Camera.main is the "
                + "first thing in this method that costs anything, and an early-out after it does no "
                + "work that matters.");
        }

        // ── Positive control ────────────────────────────────────────────────────────────────────

        [Test]
        public void Camera_TheReadbackJudgesTheMeasuredWindowNotTheBoot()
        {
            // The run of 2026-12-11 07:39 was red because its worst camera distance was at frame 320
            // on the host (phase 11) and frame 23 on the client (phase 10) - both before the first
            // steady row. The camera has to be judged over the same window the rest of the suite uses.
            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string camera = SourceLint.MethodBody(scenario, "void SampleCamera()");
            Assert.That(camera, Does.Contain("if (_netPhase < PhaseNetEnemies) return;"),
                "Boot frames must not decide the camera gate: the player spawns after the camera, so "
                + "phases 10-12 report a large distance while the world is still being assembled.");
            string tick = SourceLint.MethodBody(scenario, "void NetCheckTick()");
            Assert.That(tick, Does.Contain("SampleCamera();"),
                "The camera readback must be taken inside the netcheck tick, not in a render hook "
                + "that a perf run also pays for.");
            Assert.That(tick, Does.Contain("SampleScriptGate();"),
                "A closed gate must be sampled next to the camera, or the next stuck-run report still "
                + "cannot say who held the lock.");
        }

        [Test]
        public void Camera_ATeleportOpensASettleWindowSoTheCatchUpIsNotAFollowDefect()
        {
            // The run of 2026-12-11 17:52 went red on the host with `max 7.55 units at frame 343`.
            // Frame 343 was the FIRST sampled frame and frame 342 was the spawn: the player jumped
            // from x=0 to x=8.4, and `CameraFollow` is a first-order lag (smoothSpeed 5), so the
            // camera was legitimately still 7.55 units behind while it caught up. That is a spawn
            // transient, not the Phase-15 drop the gate exists to catch.
            //
            // The fix must be a TIME window opened by a detected teleport, not a phase or frame
            // index: a room change mid-run teleports just as the spawn does, and the frame at which
            // either happens is not fixed. Both halves are pinned - the detection AND the gate on
            // the maximum - because a window that is opened but not consulted hides nothing.
            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string camera = SourceLint.MethodBody(scenario, "void SampleCamera()");

            Assert.That(camera, Does.Contain("CamTeleportUnits"),
                "A teleport must be detected by distance, so a spawn and a room change are both "
                + "recognised without knowing when either happens.");
            Assert.That(camera, Does.Contain("_camSettleUntil = UnityEngine.Time.unscaledTime + CamSettleSeconds;"),
                "A teleport must OPEN a settle window; without it the catch-up is charged to the "
                + "follow and the gate is red on every spawn.");
            Assert.That(camera, Does.Contain("UnityEngine.Time.unscaledTime >= _camSettleUntil"),
                "The maximum must be gated on the window CLOSING, or the window is decorative. A "
                + "camera that never catches up still reports its distance once it closes, so the "
                + "gate keeps its teeth.");

            // The window must not swallow a whole run. `CamSettleSeconds` has to be a real fraction
            // of a second: a settle of seconds would hide the very drop this gate was added for.
            // Pinned on the FILE, not the method body: the constant is a field.
            Assert.That(scenario, Does.Contain("const float CamSettleSeconds = 0.75f;"),
                "The settle window must be short. A long one would hide a camera that stays off its "
                + "player, which is the fault the gate exists for.");
        }

        [Test]
        public void NetCheck_KeepsInjectedInputAliveWhenTheWindowIsUnfocused()
        {
            // The run of 2026-12-11 17:52: the host armed its walk and held D for 34 s, yet `inputX`
            // was 0.000 on all 19,091 rows while `control` was 1 - the key never reached the action -
            // and the foreground client walked 495 px. Unity's Input System resets and disables
            // devices on focus loss, and a netcheck run launches TWO windowed players: the host
            // first, the client 5 s later, which takes the foreground.
            //
            // `PfePerfScenario` has set IgnoreFocus since it was written; the netcheck harness did
            // not, so the result depended on which window the OS happened to focus. The guard must
            // be in this harness too, and it must be unconditional - gating it on a mode would put
            // the bug straight back on the `-Perf` path, which is the windowed one.
            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string configure = SourceLint.MethodBody(scenario, "void Configure(string[] args)");

            Assert.That(configure, Does.Contain(
                    "InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;"),
                "The netcheck harness must keep injected input alive when its window is unfocused, "
                + "or a two-window run drops the host's keys whenever the client takes focus.");
        }

        /// <summary>
        /// The same defect, second half: the Configure-time write is not sufficient on its own.
        ///
        /// <para><b>Measured 2026-12-11 across four runs of ONE build:</b> two hosts walked 495 px,
        /// and two read <c>inputX=0.000</c> on every one of 21,642 move rows while their client read
        /// <c>1.000</c> on 20,369 of 20,371. A write that lands before the Input System has installed
        /// the settings object the player ends up using is silently discarded, so the guard has to be
        /// re-applied on the path that injects — and the failure has to name the device, because
        /// <c>Keyboard.current</c> stays non-null while a disabled device eats every queued state.</para>
        /// </summary>
        [Test]
        public void NetCheck_ReassertsTheInputBackgroundBehaviourEveryFrame()
        {
            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string inject = SourceLint.MethodBody(scenario, "void InjectNetKeyboard()");

            Assert.That(inject, Does.Contain("KeepDevicesAlive();"),
                "InjectNetKeyboard must re-assert the background behaviour every frame; without it a "
                + "replaced settings object silently disables the unfocused peer's keyboard.");

            string keep = SourceLint.MethodBody(scenario, "void KeepDevicesAlive()");
            Assert.That(keep, Does.Contain(
                    "settings.backgroundBehavior != InputSettings.BackgroundBehavior.IgnoreFocus"),
                "The re-assert must compare before writing, so a healthy run does not churn the "
                + "setting — and its change event — every frame.");
            Assert.That(keep, Does.Contain(
                    "settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;"),
                "The re-assert must actually set it.");
            Assert.That(keep, Does.Contain("EnsureDeviceEnabled(Keyboard.current"),
                "KeepDevicesAlive must re-enable a Keyboard that Unity disabled before AfterSceneLoad; "
                + "setting IgnoreFocus does not re-enable already-disabled devices.");
            Assert.That(keep, Does.Contain("EnsureDeviceEnabled(Mouse.current"),
                "KeepDevicesAlive must re-enable a Mouse that Unity disabled before AfterSceneLoad; "
                + "setting IgnoreFocus does not re-enable already-disabled devices.");

            string ensure = SourceLint.MethodBody(
                scenario, "void EnsureDeviceEnabled(InputDevice device, ref bool logged, string name)");
            Assert.That(ensure, Does.Contain("if (device == null || device.enabled) return;"),
                "EnsureDeviceEnabled must compare before enabling so a healthy frame does zero work.");
            Assert.That(ensure, Does.Contain("InputSystem.EnableDevice(device);"),
                "EnsureDeviceEnabled must call InputSystem.EnableDevice to clear DisabledWhileInBackground.");

            // Read with string literals KEPT: the token lives inside an interpolated string, and
            // ReadStripped blanks those, so a stripped-body assertion here could never match.
            string raw = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Core", "Profiling", "PfeScenarioTest.cs"));
            string gate = SourceLint.MethodBody(
                SourceLint.StripCommentsKeepStrings(raw), "string GateText()");

            Assert.That(gate, Does.Contain("Keyboard={KeyboardToken()}"),
                "GateText must report the keyboard's state: a disabled device accepts "
                + "QueueStateEvent and discards it while every other gate reads open.");
        }

        [Test]
        public void ScriptGate_TheSkipIsARightClickEdgeAndSharesOneMouseState()
        {
            // E feeds ActionKeyPressed (one dialogue line). Only RMB feeds AdvancePressed, which is
            // the oracle's "run past the last line" branch. A harness that presses E for 18,708 frames
            // and never releases a script has not tried the one input that can release it.
            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string inject = SourceLint.MethodBody(scenario, "void InjectNetKeyboard()");
            Assert.That(inject, Does.Contain("InjectScriptSkip(gateClosed && pulse);"),
                "The skip must be pressed only while the gate is shut, and as an edge - a held RMB "
                + "would be one press, not a skip per frame.");

            string skip = SourceLint.MethodBody(scenario, "void InjectScriptSkip(bool pressed)");
            Assert.That(skip, Does.Contain("_netSkipHeld = pressed;"),
                "The skip must remember its level so the attack half can carry it in the same frame.");
            Assert.That(skip, Does.Contain("state.WithButton(MouseButton.Right, pressed);"),
                "The skip has to be the RIGHT button. The left button is Attack and would add a shot "
                + "to every dialogue the harness tried to read.");
            Assert.That(skip, Does.Contain("if (_netAttackQueued) return;"),
                "Two MouseState events in one frame means the device sees only the last one: if the "
                + "fire step already queued, the skip must ride in that state instead.");

            string attack = SourceLint.MethodBody(scenario, "void InjectAttack(bool pressed)");
            Assert.That(attack, Does.Contain("_netAttackQueued = true;"),
                "The attack half must declare the frame's mouse state, or the skip can overwrite it.");
            Assert.That(attack, Does.Contain("state.WithButton(MouseButton.Right, _netSkipHeld);"),
                "A skip issued on a frame that already fired must survive in the attack's state.");
            Assert.That(SourceLint.MethodBody(scenario, "void AdvanceNetCheck(NetReadbacks rb)"),
                Does.Contain("_netAttackQueued = false;"),
                "The per-frame flag must be reset at the frame boundary, not left from the last shot.");
        }

        [Test]
        public void ScriptGate_TheOwnerOfTheLockIsPublishedAsWellAsTheLockItself()
        {
            // `scriptLock` in the CSV only says the gate is shut. These four sidecar keys say who shut
            // it, how long it has been shut, and whether a key ever reached the probe - the three
            // questions that decided nothing in the 07:39 run.
            string system = Read("Systems/Map/Scripting/ScriptSystem.cs");
            // A substring is NOT enough: `ControlLockHoldersDisabled` contains the old name, so a
            // mutant that renames the property away would otherwise satisfy this assertion while
            // publishing nothing. Pin the whole declaration line.
            Assert.That(Regex.IsMatch(system, @"(?m)^\s*public int ControlLockHolders\s*$"),
                "Without a holder count, a stale lock and a live blocking dialogue both look like "
                + "control=0 and get the same wrong fix.");
            Assert.That(system, Does.Contain("public bool InputActionLatched"),
                "The harness must be able to tell a script waiting for a key from a script that never "
                + "got one.");
            Assert.That(system, Does.Contain("public bool InputAdvanceLatched"),
                "The skip latch needs the same readback as the action latch.");

            string scenario = Read("Core/Profiling/PfeScenarioTest.cs");
            string sample = SourceLint.MethodBody(scenario, "void SampleScriptGate()");
            Assert.That(sample, Does.Contain("scripts.ControlLockHolders"),
                "The sample must read the system, not a cached copy.");
            Assert.That(sample, Does.Contain("scripts.InputActionLatched"),
                "The action latch must be sampled on the same frame as the holder count.");

            string status = SourceLint.MethodBody(Read(CheckRel), "string BuildStatus(string reason)");
            foreach (string key in new[]
                     {
                         "script.lock_holders", "script.lock_frames",
                         "script.action_latched", "script.advance_latched",
                     })
            {
                Assert.That(status, Does.Contain(key),
                    "The status sidecar must publish " + key + " or the next stuck gate is silent.");
            }
        }

        [Test]
        public void FirePhase_EquipsFireableStarterWeaponWhenCurrentIsRefused()
        {
            string scenario = Read(ScenarioRel);
            string fire = SourceLint.MethodBody(scenario, "case PhaseNetFire:");
            Assert.That(fire, Does.Contain("EnsureNetFireWeapon();"),
                "PhaseNetFire must verify the held weapon passes HitAvoidance.CanFire before " +
                "pulling the trigger; otherwise SampleScene's level-4 minigun fires 0 rounds on " +
                "a level-1 Littlepip.");

            string helper = SourceLint.MethodBody(scenario, "void EnsureNetFireWeapon()");
            Assert.That(helper, Does.Contain("HitAvoidance.CanFire("),
                "EnsureNetFireWeapon must ask the same skill gate RangedWeaponController uses.");
            Assert.That(helper, Does.Contain("\"Weapons/r32\""),
                "Fallback must load Littlepip's level-0 starter pistol r32 (matched by StartingLoadout's p32 ammo).");
            Assert.That(helper, Does.Contain("loadout.Equip("),
                "EnsureNetFireWeapon must equip the starter weapon onto PlayerWeaponLoadout.");
        }

        [Test]
        public void Control_TheLintCanActuallyFail()        {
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
