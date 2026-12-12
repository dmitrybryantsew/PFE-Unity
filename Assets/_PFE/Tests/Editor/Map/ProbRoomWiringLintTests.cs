using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Pins the <b>wiring</b> of the room-cleared event — the five call sites that reach
    /// <c>ProbRoomSessions</c> from gameplay.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> <c>ProbationState</c> was landed and green
    /// for a while with <b>no construction site at all</b> — a whole subsystem unreachable with the wall
    /// green, which is precisely the shape this project has now hit three times (the prob adapter, the
    /// checkpoint return, the NPC flyer). The rules are covered behaviourally in
    /// <c>ProbRoomSessionsTests</c>; what that fixture cannot see is whether anything calls them.</para>
    ///
    /// <para><b>Why a source lint rather than a behavioural test.</b> Four of the five sites are
    /// <c>MonoBehaviour</c>s — <c>AreaTriggerSystem</c>, <c>RoomUnitSpawner</c>,
    /// <c>RoomVisualController</c> and <c>RoomTransitionManager</c> — and arranging them needs a
    /// <c>GameObject</c>, a live room registry and a <c>CampaignManager.Current</c>. Outside the editor
    /// the first of those throws <c>SecurityException: ECall methods must be packaged into a system
    /// module</c> before reaching an assertion, so a fixture that tried would never run here at all
    /// (rule: a test whose arrange cannot run proves nothing). What is left — and what this fixture
    /// asserts — is that each oracle entry point is actually consulted.</para>
    ///
    /// <para><b>Each assertion is one link.</b> AS3 reaches <c>prob.check()</c> from opening a box
    /// (<c>Interact.as:880</c>, <c>:1321</c>, <c>:1753</c>) and from a unit's <c>die()</c>
    /// (<c>Unit.as:4395-4402</c>, <c>:4499</c>), and <c>prob.over()</c> / <c>prob.out()</c> from
    /// <c>Location.reactivate</c> / <c>deactivate</c>. A site that reads the room and then never calls
    /// the session is indistinguishable from one that does neither, so every link is named — and the
    /// first assertion in each test is a positive control on the destination name, so a rename cannot
    /// turn a guard into a check of a dead name.</para>
    /// </summary>
    [TestFixture]
    public sealed class ProbRoomWiringLintTests
    {
        private const string SessionPath = "Systems/Map/Generation/ProbRoomSession.cs";
        private const string TriggerPath = "Systems/Map/Scripting/AreaTriggerSystem.cs";
        private const string SpawnerPath = "Systems/Map/Rendering/RoomUnitSpawner.cs";
        private const string VisualPath = "Systems/Map/Rendering/RoomVisualController.cs";
        private const string TransitionPath = "Systems/Map/Streaming/RoomTransitionManager.cs";
        private const string BridgePath = "Systems/Map/MapBridge.cs";

        /// <summary>
        /// Comment-free source that still contains its string literals.
        ///
        /// <para><b>Needed for exactly one assertion here.</b> <see cref="SourceLint.ReadStripped"/>
        /// blanks literals, so a <c>case "wave":</c> label arrives as <c>case  :</c> and a
        /// <c>Does.Contain("case \"wave\":")</c> on it can never match — a lint that fails on arrival
        /// and reads like a missing branch. For a dispatch label the literal <i>is</i> the data, which
        /// is the case <see cref="SourceLint.StripCommentsKeepStrings"/> exists for. Same shape as
        /// <c>KillQuestWiringLintTests.ReadKeepingStrings</c>.</para>
        /// </summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Assert.IsTrue(System.IO.File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            string text = SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));

            // The same anti-vacuity control the stripped reader carries: if the stripper stopped
            // working, every assertion here would be satisfiable by a comment.
            Assert.That(text, Does.Not.Contain("///"), "the comment stripper did not strip");

            return text;
        }

        /// <summary>
        /// The interaction path: a door / container / knob open reaches <c>prob.check()</c> through the
        /// verb host's <c>CheckProbRoom</c> slot.
        /// </summary>
        [Test]
        public void InteractionOpen_ReachesTheRoomClearedCheck()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string trigger = SourceLint.ReadStripped(TriggerPath);

            // ── Positive control on the destination. ─────────────────────────────────────────────
            Assert.That(session, Does.Contain("public ProbEffects Check(RoomInstance room)"),
                "ProbRoomSessions no longer exposes Check(RoomInstance). If it moved, move this guard " +
                "with it — otherwise the caller-side assertions below check a name that exists nowhere.");

            // ── Link 1: the dispatcher's slot is filled, not left null. ─────────────────────────
            // It was null before this wiring landed, alongside a null `probHost` — the two together
            // meant `Interact`'s three checks were dropped on the floor.
            Assert.That(trigger, Does.Contain("CheckProbRoom = CheckProbRoomFor"),
                "AreaTriggerSystem no longer fills ObjectVerbHost.CheckProbRoom. AS3 reaches " +
                "prob.check() from Interact.as:880 (looting a container), :1321 (a knob with action 0) " +
                "and :1753 (the `dam` verb's non-explosive arm); with the slot null all three are " +
                "silently dropped, which is the state this project shipped.");

            // ── Link 2: the slot's target actually consults the session. ────────────────────────
            string body = SourceLint.MethodBody(trigger, "public static void CheckProbRoomFor(RoomInstance room)");

            Assert.That(body, Does.Contain("sessions.Check(room)"),
                "CheckProbRoomFor resolves a ProbRoomSessions and then never calls Check on it — the " +
                "read-then-ignore shape that is indistinguishable from not reading at all.");
        }

        /// <summary>
        /// The death path: a unit dying reaches <c>prob.check()</c>, and the wave counter with it, from
        /// the room's own spawner scan.
        /// </summary>
        [Test]
        public void UnitDeath_ReachesTheRoomClearedCheck_FromTheRoomRefresh()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string spawner = SourceLint.ReadStripped(SpawnerPath);
            string visual = SourceLint.ReadStripped(VisualPath);

            // ── Positive controls on the destinations. ─────────────────────────────────────────
            Assert.That(session, Does.Contain("public ProbEffects Check(RoomInstance room)"),
                "ProbRoomSessions no longer exposes Check(RoomInstance).");
            Assert.That(session, Does.Contain("public ProbEffects CheckWave(RoomInstance room, bool killedOne)"),
                "ProbRoomSessions no longer exposes CheckWave(RoomInstance, bool).");
            Assert.That(spawner, Does.Contain("public void CheckDeaths()"),
                "RoomUnitSpawner no longer exposes CheckDeaths().");

            // ── Link 1: AS3's order is checkWave THEN check (Unit.as:4497-4501). ────────────────
            string deaths = SourceLint.MethodBody(spawner, "public void CheckDeaths()");

            int wave = deaths.IndexOf("sessions.CheckWave(");
            int check = deaths.IndexOf("sessions.Check(");
            Assert.That(wave, Is.GreaterThanOrEqualTo(0),
                "CheckDeaths no longer reports a wave kill. AS3's die() is scrDie -> checkWave -> " +
                "check, and the wave counters are what gate the six wave-only probs.");
            Assert.That(check, Is.GreaterThan(wave),
                "CheckDeaths calls Check before CheckWave, or does not call it at all. The oracle's " +
                "order is checkWave first (Unit.as:4499) and check second (:4501).");

            // ── Link 2: the room's per-frame refresh drives the scan. ──────────────────────────
            // Per lesson #159: a call added to one driver's path and not the other is dead on the live
            // path. `UpdateVisuals` is the room's refresh, and it is the only caller this has.
            string update = SourceLint.MethodBody(visual, "public void UpdateVisuals()");
            Assert.That(update, Does.Contain("ReportProbRoomDeaths()"),
                "RoomVisualController.UpdateVisuals no longer reports prob-room deaths. The scan is " +
                "in that method precisely because it is already the per-frame room refresh — a second " +
                "driver for one call would be a second schedule to drift.");

            string report = SourceLint.MethodBody(visual, "private void ReportProbRoomDeaths()");
            Assert.That(report, Does.Contain("roomUnitSpawner.CheckDeaths()"),
                "ReportProbRoomDeaths hands the provider over and then never runs the scan.");

            // ── Link 3: the provider is a getter, not the object. ─────────────────────────────
            // `RoomTransitionManager.BuildProbSessions` replaces the registry wholesale on every land
            // build, so a captured reference would go stale on the second land and never notice.
            Assert.That(report, Does.Contain("ProbSessionsProvider"),
                "ReportProbRoomDeaths no longer sets ProbSessionsProvider, so CheckDeaths returns on " +
                "its null guard and no death is ever reported.");
            Assert.That(report, Does.Contain("RoomTransitionManager.Instance"),
                "ReportProbRoomDeaths no longer resolves RoomTransitionManager.Instance per call. A " +
                "captured registry would survive into the next land (lesson #178).");
        }

        /// <summary>
        /// The entry path: entering a prob room runs <c>prob.over()</c>, and leaving it runs
        /// <c>prob.out()</c> on the room the player is <b>leaving</b>.
        /// </summary>
        [Test]
        public void EnterAndLeave_ReachTheRoomClearedSession()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string transition = SourceLint.ReadStripped(TransitionPath);

            // ── Positive controls on the destinations. ─────────────────────────────────────────
            Assert.That(session, Does.Contain("public ProbEffects Enter(RoomInstance room, bool playerAboveTopThreshold)"),
                "ProbRoomSessions no longer exposes Enter(RoomInstance, bool).");
            Assert.That(session, Does.Contain("public ProbEffects Leave(RoomInstance room)"),
                "ProbRoomSessions no longer exposes Leave(RoomInstance).");
            Assert.That(transition, Does.Contain("public PFE.Systems.Map.Generation.ProbRoomSessions ProbSessions"),
                "RoomTransitionManager no longer exposes ProbSessions, so every caller-side " +
                "assertion in this fixture would be checking a name that exists nowhere.");

            // ── Link 1: the registry is built when the land's context is set. ───────────────────
            string build = SourceLint.MethodBody(transition, "private void BuildProbSessions()");
            Assert.That(build, Does.Contain("sessions.Register("),
                "BuildProbSessions builds an empty registry. AS3 creates a Probation for every prob " +
                "room it builds a Location for (Land.as:790-803); without the register calls the " +
                "registry answers null for every room and the whole event is unreachable again.");

            // ── Link 2: over() fires on entry — from PerformTransition, once the room is active. ──
            //
            // This assertion used to look for `_probSessions?.Enter(` inside TryEnterProb, and it was
            // that placement which broke the lock-in: TryEnterProb runs one frame BEFORE the room is
            // activated (`PerformTransition` opens with `yield return null`, and `ActivateRoom` is
            // after it), while `activateProb` refuses while `loc.active` is false
            // (Probation.as:275). So `close='1'` rooms computed the seal, refused it, and stayed open —
            // with every link in the chain apparently wired.
            string enter = SourceLint.MethodBody(transition, "public bool TryEnterProb(string probId, Vector3 doorWorldPosition)");
            Assert.That(enter, Does.Not.Contain("_probSessions?.Enter("),
                "TryEnterProb calls prob.over() before the transition's first yield, i.e. while the " +
                "room is still inactive, so a close='1' room never seals. It belongs in " +
                "PerformTransition, after ActivateRoom.");

            string perform = SourceLint.MethodBody(transition,
                "IEnumerator PerformTransition(");
            int activated = perform.IndexOf("streamingManager.ActivateRoom(toRoom, fromRoom)", StringComparison.Ordinal);
            int over = perform.IndexOf("_probSessions?.Enter(", StringComparison.Ordinal);

            Assert.That(activated, Is.GreaterThanOrEqualTo(0),
                "PerformTransition no longer activates the destination room through the streaming " +
                "manager, so there is nothing left for over() to wait for — re-point this link.");
            Assert.That(over, Is.GreaterThanOrEqualTo(0),
                "PerformTransition no longer calls prob.over(). AS3's Location.reactivate ends with " +
                "if(this.prob) this.prob.over() and runs on EVERY entry, so a cleared room re-runs it " +
                "with both branches no-ops — dropping it also drops the enter banner and the broom " +
                "reset that stops a room sweeping itself.");
            Assert.That(over, Is.GreaterThan(activated),
                "prob.over() runs before ActivateRoom. activateProb returns early while loc.active is " +
                "false (Probation.as:275), so the room is left unsealed.");

            // ── Link 3: out() fires on the room being LEFT, and before the swap. ──────────────
            string leave = SourceLint.MethodBody(transition, "public bool TryReturnFromProb()");
            Assert.That(leave, Does.Contain("_probSessions?.Leave("),
                "TryReturnFromProb no longer calls prob.out(). That is the branch that loots the " +
                "prizes of a CLEARED room (Probation.as:247-251) and resets the wave timer on an " +
                "uncleared one — without it a cleared room's prize stays locked for ever.");

            // `out()` refers to the loc the player is LEAVING, not the destination
            // (Location.as:2269), so the room must be read while the prob room is still the current
            // one and the call must land before the swap that changes it. Spending `_savedRoom` in
            // between is deliberate and is NOT the invariant — both statements run before the
            // coroutine either way, so ordering against the save proves nothing.
            int leavingRead = leave.IndexOf("RoomInstance leaving = landMap.currentRoom");
            int leaveCall = leave.IndexOf("_probSessions?.Leave(");
            int swap = leave.IndexOf("StartCoroutine(");
            Assert.That(leavingRead, Is.GreaterThanOrEqualTo(0),
                "TryReturnFromProb no longer reads landMap.currentRoom into `leaving`. Whatever it " +
                "passes to Leave is then some other room, and `out()` would loot the wrong room's prizes.");
            Assert.That(leaveCall, Is.GreaterThan(leavingRead),
                "out() now runs before `leaving` is read, so it cannot be observing the prob room the " +
                "player is standing in.");
            Assert.That(swap, Is.GreaterThan(leaveCall),
                "out() now runs after the transition coroutine starts. `out()` is the branch that " +
                "loots a cleared room's prizes, and by then currentRoom is already the destination.");
        }

        /// <summary>
        /// Link 6 — <c>doorsOnOff</c>'s sparkle (<c>Probation.as:295</c>). The rule is behavioural and
        /// covered in <c>ProbRoomSessionsTests</c>; what no fixture can see is whether the scene layer
        /// ever binds the delegate. An unbound <c>Shine</c> is silent by design (a null adapter costs the
        /// flash, not the seal), so without this link the feature could regress to "never flashes" with
        /// every fixture green — the same failure shape as the missing construction site this file was
        /// written for.
        /// </summary>
        [Test]
        public void DoorsOnOff_ShineIsBoundAndForwarded()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string transition = SourceLint.ReadStripped(TransitionPath);
            string bridge = SourceLint.ReadStripped(BridgePath);

            // Positive controls first: the names this link is about still exist.
            Assert.That(session, Does.Contain("public Action<RoomInstance, ObjectInstance> Shine"),
                "ProbRoomSessions no longer declares the Shine delegate, so this link is checking a " +
                "dead name — re-point it.");
            Assert.That(transition, Does.Contain("SetParticleEmitter("),
                "RoomTransitionManager no longer exposes SetParticleEmitter, so nothing can hand it the " +
                "scene's particle adapter — re-point this link.");
            Assert.That(bridge, Does.Contain("SetProbContext(probContext)"),
                "MapBridge no longer sets the prob context, so this ordering check would be vacuous.");

            // 1. The registry forwards the effects' shine list.
            string apply = SourceLint.MethodBody(session, "static void ApplyDoors(");
            Assert.That(apply, Does.Contain("effects.ShineDoorUids"),
                "ApplyDoors ignores ShineDoorUids, so doorsOnOff computes a flash nobody emits.");
            Assert.That(apply, Does.Contain("shine?.Invoke("),
                "ApplyDoors no longer invokes the shine delegate — the flash is dropped silently.");

            // 2. The manager binds it when it builds the sessions.
            string build = SourceLint.MethodBody(transition, "private void BuildProbSessions()");
            Assert.That(build, Does.Contain("Shine ="),
                "BuildProbSessions leaves Shine unbound, so every room in the land seals without a flash.");
            Assert.That(build, Does.Contain("BuildShine("),
                "BuildProbSessions sets Shine to something other than the one binding in BuildShine, " +
                "which is how the seal and the flash drift apart.");

            // 3. And the scene actually hands the adapter over, BEFORE the context builds the sessions.
            //    (SetParticleEmitter re-binds an existing registry, so this is belt-and-braces — but the
            //    order is the cheap half to keep right.)
            int emitter = bridge.IndexOf("SetParticleEmitter(_particleEmitter)", StringComparison.Ordinal);
            int context = bridge.IndexOf("SetProbContext(probContext)", StringComparison.Ordinal);
            Assert.That(emitter, Is.GreaterThanOrEqualTo(0),
                "MapBridge never calls SetParticleEmitter, so _particleEmitter is never handed over and " +
                "the shine is unbound in every scene.");
            Assert.That(emitter, Is.LessThan(context),
                "MapBridge hands the particle adapter over AFTER building the prob context, so the " +
                "sessions bind a null emitter and never flash.");
        }

        // =====================================================================
        //  The wave driver — step(), createWave(), and the two delegates
        // =====================================================================

        private const string RoomPath = "Systems/Map/RoomInstance.cs";
        private const string WaveSpawnerPath = "Systems/Map/Rendering/ProbWaveSpawner.cs";

        /// <summary>
        /// <c>prob.step()</c> is driven from the room's 30 Hz step, and the hook is actually bound.
        ///
        /// <para><b>Two independent ways this can be silently dead.</b> The oracle's <c>t_wave</c> is a
        /// <i>frame</i> count (<c>beg_t = 90</c> at <c>World.fps = 30</c>), so a driver on a rendered
        /// frame makes a 3-second wave arrive in 1.5 s at 60 fps and 0.75 s at 120 — a defect no
        /// assertion about "the wave fired" can see. And a hook that nothing assigns is a null
        /// conditional: <c>RoomInstance.Update</c> would invoke nothing, forever, with the wall green.
        /// Both are pinned here, and the second is pinned by name so a rename cannot turn it into a
        /// check of a dead identifier.</para>
        /// </summary>
        [Test]
        public void WaveTimer_IsDrivenFromTheRoomStep_AndTheHookIsBound()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string room = SourceLint.ReadStripped(RoomPath);
            string visual = SourceLint.ReadStripped(VisualPath);

            // ── Positive controls on the three names this link joins. ───────────────────────────
            Assert.That(session, Does.Contain("public ProbEffects Step(RoomInstance room)"),
                "ProbRoomSessions no longer exposes Step(RoomInstance) — re-point this link.");
            Assert.That(room, Does.Contain("public Action<RoomInstance> ProbStepHook"),
                "RoomInstance no longer declares ProbStepHook, so there is nothing for the controller " +
                "to bind and the wave timer has no driver again.");
            Assert.That(visual, Does.Contain("private void StepProbRoom(RoomInstance room)"),
                "RoomVisualController no longer has StepProbRoom — re-point this link.");

            // ── Link 1: the room's step invokes the hook, BEFORE the unit loop. ────────────────
            // AS3 steps the prob first (`Location.as:3355-3358`), so a wave spawned this step is in
            // `units` before the loop below reads it. Reversing the two costs the new bodies one frame
            // of simulation — invisible, and exactly the kind of thing that never gets found.
            string update = SourceLint.MethodBody(room, "public void Update(float deltaTime)");

            int hook = update.IndexOf("ProbStepHook?.Invoke(this)", StringComparison.Ordinal);
            int units = update.IndexOf("units[i].Update()", StringComparison.Ordinal);

            Assert.That(hook, Is.GreaterThanOrEqualTo(0),
                "RoomInstance.Update no longer invokes ProbStepHook, so prob.step() is never called " +
                "and no wave ever fires — the state this feature exists to remove.");
            Assert.That(units, Is.GreaterThanOrEqualTo(0),
                "RoomInstance.Update no longer runs the unit loop — re-point this link.");
            Assert.That(hook, Is.LessThan(units),
                "The prob step runs AFTER the unit loop. AS3 steps it first (Location.as:3355-3358) so " +
                "a wave spawned this step is simulated this step.");

            // ── Link 2: the controller binds the hook. ────────────────────────────────────────
            string initialize = SourceLint.MethodBody(visual, "public void Initialize(RoomInstance room)");
            Assert.That(initialize, Does.Contain("roomInstance.ProbStepHook = StepProbRoom"),
                "RoomVisualController.Initialize never binds ProbStepHook. The field then stays null " +
                "for the life of the room, `?.Invoke` does nothing, and every wave assertion above " +
                "passes while no enemy is ever built.");

            // ── Link 3: the binder reaches the registry. ──────────────────────────────────────
            string stepBody = SourceLint.MethodBody(visual, "private void StepProbRoom(RoomInstance room)");
            Assert.That(stepBody, Does.Contain("ProbSessions"),
                "StepProbRoom does not resolve the registry, so it has nothing to step.");
            Assert.That(stepBody, Does.Contain("sessions?.Step(room)"),
                "StepProbRoom resolves the registry and never calls Step — the read-then-ignore shape.");

            // ── Link 4: NOT driven from a rendered frame. ─────────────────────────────────────
            // A negative that a positive cannot express: `LateUpdate` is the tempting place, and the
            // only symptom of putting it there is a wave that arrives at the wrong time.
            string late = SourceLint.MethodBody(visual, "private void LateUpdate()");
            Assert.That(late, Does.Not.Contain("StepProbRoom"),
                "The prob step is driven from LateUpdate, which runs once per RENDERED frame. t_wave is " +
                "a frame count at 30 fps, so the wave would arrive 3 s x (fps / 30) after the arm.");
            Assert.That(late, Does.Not.Contain("ProbStepHook"),
                "LateUpdate drives the prob hook directly — the timer belongs to the room's 30 Hz step.");
        }

        /// <summary>
        /// The two delegates are bound when the land builds its sessions, and the effects reach them.
        ///
        /// <para><b>An unbound delegate is silent by design</b> — <c>SpawnWave</c> and <c>RunScript</c>
        /// both answer "nothing to do", because an offline fixture must be able to step a wave without a
        /// <c>RoomVisualController</c>. That is the right shape for the type and the wrong shape for the
        /// scene, so the binding is what has to be pinned.</para>
        /// </summary>
        [Test]
        public void WaveSpawnerAndEventScripts_AreBoundByTheLandBuild()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string transition = SourceLint.ReadStripped(TransitionPath);
            string spawner = SourceLint.ReadStripped(WaveSpawnerPath);
            string security = SourceLint.ReadStripped("Systems/Security/SecurityRuntime.cs");
            string runner = SourceLint.ReadStripped("Systems/Map/Scripting/ScriptRunner.cs");

            // ── Positive controls. ───────────────────────────────────────────────────────────
            Assert.That(session, Does.Contain("public Func<ProbRoomSession, int, IReadOnlyList<UnitInstance>> SpawnWave"),
                "ProbRoomSessions no longer declares SpawnWave — re-point this link.");
            Assert.That(session, Does.Contain("public Action<RoomInstance, MapObjectScriptData> RunScript"),
                "ProbRoomSessions no longer declares RunScript — re-point this link.");
            Assert.That(spawner, Does.Contain("public static IReadOnlyList<UnitInstance> Spawn("),
                "ProbWaveSpawner no longer exposes Spawn — re-point this link.");

            // ── Link 1: the land build binds both. ───────────────────────────────────────────
            string build = SourceLint.MethodBody(transition, "private void BuildProbSessions()");
            Assert.That(build, Does.Contain("SpawnWave ="),
                "BuildProbSessions leaves SpawnWave unbound, so createWave advances nwave and kolEn " +
                "while no enemy is built — a wave room that can never be cleared.");
            Assert.That(build, Does.Contain("ProbWaveSpawner.Spawn"),
                "BuildProbSessions binds SpawnWave to something other than the one spawner, which is " +
                "how the counters and the built bodies drift apart.");
            Assert.That(build, Does.Contain("RunScript ="),
                "BuildProbSessions leaves RunScript unbound, so all four <prob><scr> event scripts are " +
                "parsed, decided, and never started.");

            // ── Link 2: the effects reach the delegates. ─────────────────────────────────────
            string wave = SourceLint.MethodBody(session, "void ApplyWave(");
            Assert.That(wave, Does.Contain("SpawnWave?.Invoke(session, effects.SpawnWaveIndex)"),
                "ApplyWave ignores SpawnWaveIndex, so createWave's decision builds nothing.");
            Assert.That(wave, Does.Contain("effects.DisableAllWaveUnits"),
                "ApplyWave never honours DisableAllWaveUnits, so resetWave's bodies stay standing.");

            string scripts = SourceLint.MethodBody(session, "void ApplyEventScripts(");
            Assert.That(scripts, Does.Contain("RunAlarmScript"), "the alarm flag is decided and dropped");
            Assert.That(scripts, Does.Contain("RunInScript"), "the in flag is decided and dropped");
            Assert.That(scripts, Does.Contain("RunOutScript"), "the out flag is decided and dropped");
            Assert.That(scripts, Does.Contain("RunCloseScript"), "the close flag is decided and dropped");

            // ── Link 3: the two callers that are NOT on the room's object graph. ────────────
            // `Location.signal` and `Script.as:523-529` both reach the prob through the location, so
            // both resolve the registry from the scene. Each is a once-per-event call, which is why a
            // per-call resolve is the honest cost rather than a captured reference.
            string alarm = SourceLint.MethodBody(security,
                "public static void RaiseAlarm(RoomInstance room, Vector2 origin, string source = null)");
            Assert.That(alarm, Does.Contain("RoomTransitionManager.Instance?.ProbSessions?.Alarm(room)"),
                "SecurityRuntime.RaiseAlarm no longer starts the room's alarm script. AS3's " +
                "Location.signal ends with `if(prob && prob.alarmScript) prob.alarmScript.start()` " +
                "(Location.as:2916-2919) — without it director's two terminals survive the alarm.");

            string execute = SourceLint.MethodBody(runner,
                "private void Execute(RoomInstance room, ObjectInstance owner, string unitOwner,");
            Assert.That(execute, Does.Contain("BeginWave(room)"),
                "the `wave` branch does not start the wave timer.");

            // `case "wave":` cannot be asserted on the stripped source: `ReadStripped` blanks string
            // literals, so the label arrives as `case  :` and the assertion could never match. The
            // literal IS the data here, so this one read keeps its strings — the pattern
            // `KillQuestWiringLintTests.ReadKeepingStrings` uses for the same reason.
            string runnerKeepStrings = ReadKeepingStrings("Systems/Map/Scripting/ScriptRunner.cs");
            Assert.That(runnerKeepStrings, Does.Contain("case \"wave\":"),
                "ScriptRunner has no `wave` branch, so the prob rooms' own " +
                "`<obj id='knop1'><scr act='wave'/></obj>` button does nothing — beginWave's only " +
                "caller in the oracle (Script.as:523-529).");
        }

        /// <summary>
        /// The three feedback calls reach a view: the banner, the corner line and the chime.
        ///
        /// <para><b>The defect this makes unrepeatable.</b> <c>ProbEffects</c> has carried
        /// <c>ShowEnterMessage</c>, <c>ShowCloseMessage</c>, <c>PlayCloseSound</c> and
        /// <c>CountdownMessage</c> since the state machine landed, and <c>Apply</c> read <b>none</b> of
        /// them — two were routed to a <c>Debug.Log</c>, the chime was commented out as "deferred" and
        /// the countdown was dropped entirely. Every state assertion was green while a sealed room said
        /// nothing, a cleared room reported nothing, and a wave room counted down in silence. A
        /// commented-out gap is not a guard: the same silence returns the moment the wiring is lost, and
        /// nothing but this fixture would notice.</para>
        ///
        /// <para><b>Each link is named</b>, because the chain is four files long and any one of them
        /// being unwired produces exactly the same symptom: nothing on screen.</para>
        /// </summary>
        [Test]
        public void Feedback_IsBoundAtTheLandBuild_AndReachesTheHud()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string feedbackPath = SourceLint.ReadStripped("Systems/Map/Generation/ProbRoomFeedback.cs");
            string transition = SourceLint.ReadStripped(TransitionPath);
            string hud = SourceLint.ReadStripped("Core/HudBootstrapper.cs");
            string toast = SourceLint.ReadStripped("UI/HUD/ScriptToastView.cs");

            // ── Positive controls on the five names this chain joins. ────────────────────────────
            Assert.That(session, Does.Contain("public Action<ProbBanner> Notify"),
                "ProbRoomSessions no longer declares the banner delegate — re-point this link.");
            Assert.That(session, Does.Contain("public Action<string, string> NotifyInfo"),
                "ProbRoomSessions no longer declares the corner-list delegate — re-point this link.");
            Assert.That(session, Does.Contain("public Action NotifyCloseSound"),
                "ProbRoomSessions no longer declares the chime delegate — re-point this link.");
            Assert.That(feedbackPath, Does.Contain("public static void ShowBanner(ProbBanner banner)"),
                "ProbRoomFeedback no longer exposes ShowBanner — re-point this link.");
            Assert.That(toast, Does.Contain("public void Show(string text, bool bottomPosition = false)"),
                "ScriptToastView no longer exposes Show — re-point this link.");
            Assert.That(hud, Does.Contain("private void BindProbRoomFeedback()"),
                "HudBootstrapper no longer has BindProbRoomFeedback — re-point this link.");

            // The banner view must forward BOTH arguments. `Show` is a one-line wrapper over the same
            // handler a scripted `mess` uses, and dropping `bottomPosition` there is invisible: the
            // banner still appears, on the wrong edge.
            string toastShow = SourceLint.MethodBody(toast,
                "public void Show(string text, bool bottomPosition = false)");
            Assert.That(toastShow, Does.Contain("new TutorialPromptMessage(null, text, true, bottomPosition)"),
                "ScriptToastView.Show does not pass its position argument through to messText's param3, " +
                "so every prob banner is drawn at the top edge regardless of what the room asked for.");

            // ── Link 1: Apply reads all four effects. ────────────────────────────────────────────
            string apply = SourceLint.MethodBody(session,
                "void Apply(ProbRoomSession session, ProbEffects effects)");

            Assert.That(apply, Does.Contain("effects.ShowEnterMessage"),
                "Apply ignores ShowEnterMessage, so entering a prob room names nothing.");
            Assert.That(apply, Does.Contain("effects.EnterMessageAtBottom"),
                "Apply drops messText's param3, so the banner is always drawn at the top edge — over " +
                "the player of a close='1' room that put it low precisely so it would not.");
            Assert.That(apply, Does.Contain("effects.ShowCloseMessage"),
                "Apply ignores ShowCloseMessage, so a cleared trial reports nothing.");
            Assert.That(apply, Does.Contain("NotifyInfo?.Invoke(CloseInfoKey"),
                "the close message no longer goes to the corner list under the closeProb key. It is " +
                "infoText('closeProb', nazv) in the oracle (Probation.as:209), not a banner.");
            Assert.That(apply, Does.Contain("effects.PlayCloseSound"),
                "Apply ignores PlayCloseSound, so Snd.ps('quest_ok') (Probation.as:210) never plays.");
            Assert.That(apply, Does.Contain("NotifyCloseSound?.Invoke()"),
                "the chime flag is read and then dropped — the read-then-ignore shape.");
            Assert.That(apply, Does.Contain("effects.CountdownMessage"),
                "Apply ignores CountdownMessage, so the wave timer counts down in silence.");
            Assert.That(apply, Does.Contain("CultureInfo.InvariantCulture"),
                "the countdown number is formatted with the ambient culture. It is a bare digit string " +
                "in the oracle (floor(t_wave/30).toString()) and must not pick up a locale.");

            // ── Link 2: the land build binds all three to the seam. ─────────────────────────────
            string build = SourceLint.MethodBody(transition, "private void BuildProbSessions()");

            Assert.That(build, Does.Contain("Notify = "),
                "BuildProbSessions leaves Notify unbound, so the room name and the countdown go nowhere.");
            Assert.That(build, Does.Contain("ProbRoomFeedback.ShowBanner"),
                "Notify is bound to something other than the seam, which is how a Debug.Log comes back.");
            Assert.That(build, Does.Contain("NotifyInfo = "),
                "BuildProbSessions leaves NotifyInfo unbound — a cleared room reports nothing.");
            Assert.That(build, Does.Contain("ProbRoomFeedback.ShowInfo"));
            Assert.That(build, Does.Contain("NotifyCloseSound = "),
                "BuildProbSessions leaves NotifyCloseSound unbound — the completion chime is silent.");
            Assert.That(build, Does.Contain("ProbRoomFeedback.AnnounceRoomClosed"));

            // ── Link 3: the HUD subscribes, and actually is asked to. ────────────────────────────
            string bind = SourceLint.MethodBody(hud, "private void BindProbRoomFeedback()");

            Assert.That(bind, Does.Contain("BannerShown += OnProbBanner"),
                "the HUD never subscribes to the banner stream, so nothing draws the room name.");
            Assert.That(bind, Does.Contain("InfoShown += OnProbInfo"),
                "the HUD never subscribes to the corner-list stream.");
            Assert.That(bind, Does.Contain("RoomClosed += OnProbRoomClosed"),
                "the HUD never subscribes to the cleared stream, so quest_ok never plays.");

            // A subscribe method nobody calls is the same silence as no subscribe method.
            string hudBuild = SourceLint.MethodBody(hud, "private void BuildHud()");
            Assert.That(hudBuild, Does.Contain("BindProbRoomFeedback()"),
                "BuildHud never calls BindProbRoomFeedback, so the three subscriptions are never made. " +
                "This is the shape that made LevelUpMessage have one publisher and zero subscribers.");

            // ── Link 4: each handler does the thing its name says. ───────────────────────────────
            string banner = SourceLint.MethodBody(hud,
                "private void OnProbBanner(PFE.Systems.Map.Generation.ProbBanner banner)");
            Assert.That(banner, Does.Contain("_toast?.Show(banner.Text, banner.AtBottom)"),
                "OnProbBanner does not draw through the banner view with both arguments — dropping " +
                "AtBottom is the wrong-edge bug, dropping the call is silence.");

            string info = SourceLint.MethodBody(hud,
                "private void OnProbInfo(string infoKey, string firstArgument)");
            Assert.That(info, Does.Contain("PickupFeedbackRules.InfoLine("),
                "OnProbInfo does not resolve the `f` table row, so the line would be the raw key.");
            Assert.That(info, Does.Contain("_infoLog?.Push("),
                "OnProbInfo resolves the line and never shows it.");

            string closed = SourceLint.MethodBody(hud, "private void OnProbRoomClosed()");
            Assert.That(closed, Does.Contain("PlayQuestComplete()"),
                "OnProbRoomClosed does not play quest_ok (Probation.as:210).");
        }

        /// <summary>
        /// The room's display name comes from the <c>map</c> table, and the lookup happens at the
        /// <b>land build</b> rather than inside <c>Register</c>.
        ///
        /// <para><b>Both halves are a lesson.</b> AS3 sets
        /// <c>this.nazv = Res.txt("m", this.id)</c> in the constructor (<c>Probation.as:71</c>), so a
        /// cleared <c>labirint</c> reads <c>Trial "Maze" completed</c>; the port handed the raw id
        /// through and every banner named the room by its internal id. And the obvious place to fix it —
        /// inside <c>Register</c> — reads <c>Resources</c>, which is an ECall: doing it there made
        /// <b>all 42 fixtures</b> in <c>ProbRoomSessionsTests</c> fail with
        /// <c>SecurityException: ECall methods must be packaged into a system module</c> outside the
        /// editor. The negative assertion below is that regression, pinned.</para>
        /// </summary>
        [Test]
        public void DisplayName_IsResolvedFromTheMapTableAtTheLandBuild()
        {
            string session = SourceLint.ReadStripped(SessionPath);
            string transition = SourceLint.ReadStripped(TransitionPath);

            // ── Positive controls. ───────────────────────────────────────────────────────────────
            Assert.That(session, Does.Contain("public static string DisplayNameOrId("),
                "ProbRoomSessions no longer exposes DisplayNameOrId — re-point this link.");
            Assert.That(session, Does.Contain("string displayName = null)"),
                "Register no longer takes a display name, so the caller cannot supply the map row.");

            // ── Link 1: the land build resolves it and passes it in. ─────────────────────────────
            string build = SourceLint.MethodBody(transition, "private void BuildProbSessions()");

            Assert.That(build, Does.Contain("DisplayNameOrId("),
                "BuildProbSessions does not resolve the room's name, so every banner reads the raw " +
                "prob id where the oracle reads the map table's row.");
            Assert.That(build, Does.Contain("PfeTextTableProvider.Shared"),
                "the resolver is called with something other than the shared document — the one table " +
                "whose content follows the selected language.");

            int resolve = build.IndexOf("DisplayNameOrId(", StringComparison.Ordinal);
            int register = build.IndexOf("sessions.Register(", StringComparison.Ordinal);
            Assert.That(register, Is.GreaterThan(resolve),
                "the name is resolved after the session is registered, so the session keeps the id.");

            // ── Link 2: the registry itself stays free of the table (the ECall regression). ──────
            string registerBody = SourceLint.MethodBody(session,
                "public ProbRoomSession Register(RoomInstance room, ProbRoomDefinition definition,");
            Assert.That(registerBody, Does.Not.Contain("PfeTextTableProvider"),
                "Register reads the localisation document again. That is a Resources ECall, and it makes " +
                "every fixture in ProbRoomSessionsTests fail with SecurityException outside the editor — " +
                "the whole point of this type is that it is constructible offline.");
            Assert.That(registerBody, Does.Not.Contain("DisplayNameOrId"),
                "Register resolves the name itself instead of storing the one it was handed.");
        }

        /// <summary>
        /// The player half of <c>@port</c> — <c>tip == "gg"</c> teleports
        /// (<c>Area.as:308-315</c>, <c>:420-428</c>).
        ///
        /// <para><b>28 authored areas in <c>RoomsProb</c> teleport the player</b>, and until this landed
        /// every one of them returned early with a comment saying so. A comment is not a guard: the
        /// early return could come back and the only symptom would be a portal that does nothing.</para>
        /// </summary>
        [Test]
        public void PlayerPort_TeleportsInsteadOfRefusing()
        {
            string trigger = SourceLint.ReadStripped(TriggerPath);
            string presenter = SourceLint.ReadStripped("Systems/Map/Rendering/AreaTriggerPresenter.cs");

            // ── Positive controls. ───────────────────────────────────────────────────────────
            Assert.That(trigger, Does.Contain("private bool TryTickPlayerAreaPort("),
                "AreaTriggerSystem no longer has a player port path — re-point this link.");
            Assert.That(presenter, Does.Contain("TryTickAreaPort(Room, TriggerObject, _portActiveLast"),
                "AreaTriggerPresenter no longer polls the port, so nothing calls either half.");

            // ── Link 1: the branch routes to the player path instead of refusing. ─────────────
            string tick = SourceLint.MethodBody(trigger,
                "public bool TryTickAreaPort(RoomInstance room, ObjectInstance trigger, bool wasActive, out bool isActive)");

            // Pinned as a `return` of the routing call, not as the absence of the old comment: the
            // stripper blanks comments AND string literals, so `Does.Not.Contain("Not ported")` could
            // never match and would pass whatever the code did. A branch that reverts to
            // `return false;` drops this exact string.
            Assert.That(tick, Does.Contain("return TryTickPlayerAreaPort("),
                "the `tip == 'gg'` branch no longer RETURNS the player path's answer. 28 authored areas " +
                "in RoomsProb teleport the player; a `return false` here is a portal that silently " +
                "does nothing, which is the state this feature removes.");
            Assert.That(tick, Does.Contain("AreaPortRules.PlayerTip"),
                "the branch no longer tests the player tip at all — re-point this link.");

            // ── Link 2: the player path does the four things that make it work. ───────────────
            string player = SourceLint.MethodBody(trigger, "private bool TryTickPlayerAreaPort(");

            Assert.That(player, Does.Contain("RoomOriginPixel(room)"),
                "the player path compares WORLD pixels against a room-local rectangle. It then works in " +
                "a room at land (0,0) and never fires anywhere else — the trap BossNecrBrain documents.");
            Assert.That(player, Does.Contain("PortDestinationPixels("),
                "the destination is not mirrored through PortDestinationPixels, so the player lands at " +
                "the vertically-flipped row (the alicorn-into-the-floor bug).");
            Assert.That(player, Does.Contain("CanTeleportTo("),
                "Area.teleport guards the landing spot with loc.collisionUnit (Area.as:421-424); without " +
                "the equivalent the player can be dropped inside a wall.");
            Assert.That(player, Does.Contain("ShouldTeleport(wasActive, isActive)"),
                "the player teleport is no longer edge-triggered, so a destination inside another port " +
                "area would re-fire every frame (Area.as:341-344).");
        }
    }
}
