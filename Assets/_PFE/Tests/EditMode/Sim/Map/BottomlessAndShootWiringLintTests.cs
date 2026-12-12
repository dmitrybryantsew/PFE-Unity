using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Sim.Map
{
    /// <summary>
    /// Pins the wires for the last two gaps the challenge-room audit found: the <b>bottomless room</b>
    /// (<c>Location.bezdna</c>) and the turret's <b><c>shoot</c></b> verb.
    ///
    /// <para><b>Why lints and not behavioural fixtures.</b> Both defects are a missing or misplaced
    /// <i>call</i>: <c>LandLayoutPlanner</c> had planned <c>Bezdna</c> per cell since the procedural
    /// layout landed and nothing consumed it, and <c>ObjectInteractionBroadcast.UnitVerbs</c> was
    /// documented as the turret's verb path while every production construction site passed
    /// <c>null</c>. Observing either call needs a room, a collider, a spawner and a running engine —
    /// which throws <c>SecurityException</c> in the wall before the first assertion. Reading the
    /// shipping source is the one guard that executes everywhere.</para>
    ///
    /// <para><b>Quoted tokens go through <see cref="SourceLint.StripCommentsKeepStrings"/>.</b>
    /// <c>ReadStripped</c> blanks string literals, so an assertion on <c>"bezdna"</c> or
    /// <c>"shoot"</c> would pass on a file with those tokens deleted. That trap has already cost this
    /// project one vacuous lint; see <c>MolnElectroWiringLintTests.ReadKeepingStrings</c>.</para>
    /// </summary>
    [TestFixture]
    public sealed class BottomlessAndShootWiringLintTests
    {
        private const string RoomEnvironmentPath = "Systems/Map/RoomEnvironment.cs";
        private const string TemplatePath = "Data/Definitions/Map/RoomTemplate.cs";
        private const string ConverterPath = "Systems/Map/DataMigration/AS3ToUnityConverter.cs";
        private const string GeneratorPath = "Systems/Map/RoomGenerator.cs";
        private const string WorldBuilderPath = "Systems/Map/WorldBuilder.cs";
        private const string PhysicsLayerPath = "Systems/Map/RoomObjectPhysicsLayer.cs";
        private const string RoomInstancePath = "Systems/Map/RoomInstance.cs";
        private const string SnapshotPath = "Systems/Map/Serialization/RoomStateSnapshot.cs";
        private const string TrapControllerPath = "Entities/Enemies/Archetypes/Trap/TrapController.cs";
        private const string TrapBrainPath = "Entities/Enemies/Archetypes/Trap/TrapBrain.cs";
        private const string TurretModulePath = "Entities/Enemies/Archetypes/Trap/TurretTrapModule.cs";
        private const string ModuleInterfacePath = "Entities/Enemies/Archetypes/Trap/ITrapKindModule.cs";
        private const string VocabularyPath = "Systems/Map/Scripting/ScriptVocabulary.cs";
        private const string DispatcherPath = "Systems/Map/Actions/ObjectActionDispatcher.cs";
        private const string AreaTriggerPath = "Systems/Map/Scripting/AreaTriggerSystem.cs";

        /// <summary>Read one shipping file with comments stripped and string literals kept — see the
        /// fixture doc for why <c>ReadStripped</c> cannot be used on quoted tokens.</summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            return SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));
        }

        /// <summary>
        /// Collapse CRLF to LF so a multi-line assertion is about the CODE and not about which file
        /// happens to be checked out with which terminator. Five of this project's sources are CRLF and
        /// the rest are LF, and a lint that silently matched only one of the two is the "green because
        /// it never ran" failure this project keeps finding.
        /// </summary>
        private static string Normalise(string text)
        {
            return text.Replace("\r\n", "\n");
        }

        // ══ bezdna: data → template → runtime → the prop step ═══════════════════════════════════

        /// <summary>
        /// The flag exists on <b>both</b> environment classes. There are two on purpose — the template
        /// is the serialized asset, the runtime class is what the simulation reads — and a field on
        /// only one of them is the exact shape that made <c>portoff</c> and <c>petoff</c> inert until
        /// their own audit.
        /// </summary>
        [Test]
        public void BothEnvironmentClassesCarryTheFlag()
        {
            // Pinned as the whole declaration, not as `public bool bezdna`: a rename to `bezdnaX`
            // contains the shorter prefix, so a prefix assertion stays green on a renamed field. That
            // is the same "matches a substring of the real thing" hole the project's `MethodBody`
            // guidance warns about.
            Assert.That(ReadKeepingStrings(RoomEnvironmentPath), Does.Contain("public bool bezdna = false;"),
                "RoomEnvironment lost bezdna, so nothing in the simulation can ask whether the room is " +
                "bottomless (Location.as:143).");
            Assert.That(ReadKeepingStrings(TemplatePath), Does.Contain("public bool bezdna = false;"),
                "RoomEnvironmentData lost bezdna, so the importer has nowhere to put the authored " +
                "option (Location.as:430-432).");
        }

        /// <summary>
        /// The importer reads the option <b>from the room only</b>. <c>Location.as:376-387</c> seeds
        /// twelve fields from the land's <c>&lt;act&gt;</c> and <c>bezdna</c> is not one of them, so a
        /// land-level fallback would make every room in such a land bottomless — a bug that would look
        /// like "props randomly disappear".
        /// </summary>
        [Test]
        public void ConverterReadsTheOptionFromTheRoomOnly()
        {
            string converter = ReadKeepingStrings(ConverterPath);

            Assert.That(converter, Does.Contain("env.bezdna = ResolveFlag(as3Room, null, \"bezdna\")"),
                "the importer no longer reads <options bezdna=\"1\"> off the room's own options with a " +
                "null inherited table (Location.as:430-432 — the land does not seed this one).");
        }

        /// <summary>
        /// The template → runtime copy. Without this line the flag stops at the asset and the
        /// simulation reads the default, which is the same failure <c>onRoomImoport.md</c> records for
        /// <c>backwall</c>.
        /// </summary>
        [Test]
        public void GeneratorCarriesTheFlagOntoTheRuntimeRoom()
        {
            string generator = SourceLint.ReadStripped(GeneratorPath);

            Assert.That(generator, Does.Contain("bezdna = template.environment.bezdna"),
                "RoomGenerator no longer copies bezdna onto RoomEnvironment, so an authored bottomless " +
                "room clamps its props to the floor like any other.");
        }

        /// <summary>
        /// The second source, and the one that needs no re-import: conf 3's pass column is marked
        /// bottomless by code (<c>Land.as:254</c>), so it has to be applied per cell.
        /// </summary>
        [Test]
        public void WorldBuilderAppliesThePlannedCellFlag()
        {
            string worldBuilder = SourceLint.ReadStripped(WorldBuilderPath);

            Assert.That(worldBuilder, Does.Contain("if (cell.Bezdna && room.environment != null)"),
                "WorldBuilder no longer applies LandLayoutPlan.Bezdna, so conf 3's pass shaft is a " +
                "dead end for anything shoved into it (Land.as:254).");
            Assert.That(worldBuilder, Does.Contain("room.environment.bezdna = true"),
                "WorldBuilder tests the cell flag but never writes the room's, so the shaft still " +
                "clamps.");
        }

        /// <summary>
        /// The consumer. Three facts, and each is a different way to get it wrong: the rule must be
        /// consulted, it must be consulted <b>only while falling</b> (AS3's <c>if(dy &gt; 0)</c>), and
        /// the prop must actually be taken out of the world rather than merely stopped.
        /// </summary>
        [Test]
        public void PropStepConsultsTheRuleOnlyWhileFalling()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PhysicsLayerPath),
                "void TryMoveAxis(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state, Vector2 delta, bool verticalAxis)");

            Assert.That(body, Does.Contain("BottomlessRule.FallsOut(candidatePosition.y, IsBottomless(room))"),
                "TryMoveAxis no longer asks BottomlessRule with the candidate's bottom edge and the " +
                "room's own flag, so a bottomless room behaves like any other (Box.as:1057).");

            // The gate, as the two contiguous lines it is. `delta.y < 0f` also appears in the SHELF
            // branch above (`verticalAxis && delta.y < 0f && !state.isHeldByTelekinesis && ...`), so
            // asserting the fragment alone stays green when this branch loses its gate — which is
            // exactly the mutation that turns a horizontal shove into an escape.
            Assert.That(Normalise(body),
                Does.Contain("delta.y < 0f &&\n                BottomlessRule.FallsOut("),
                "the escape test is no longer gated on a DOWNWARD vertical step. AS3 reaches it only " +
                "inside `if(dy > 0)` (Box.as:1042), so an ungated test eats a prop the moment it is " +
                "shoved horizontally along the bottom of a bottomless room.");
            Assert.That(body, Does.Contain("verticalAxis && delta.y < 0f &&"),
                "the escape branch lost its vertical-axis gate entirely.");
            Assert.That(body, Does.Contain("obj.fellOutOfWorld = true"),
                "the prop is not marked as fallen, so nothing can ever put it back.");
            Assert.That(body, Does.Contain("obj.isActive = false"),
                "the prop is not taken out of the world: it stays drawn on the room's bottom edge and " +
                "stays a shelf for other props (Box.as:1061 `invis = true`).");
        }

        /// <summary>
        /// The room query itself. A helper that stopped reading the room's flag would make every room
        /// bottomless (or none), and both read as "props behave oddly" rather than as a missing wire.
        /// </summary>
        [Test]
        public void BottomlessQueryReadsTheRoomFlag()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PhysicsLayerPath), "static bool IsBottomless(RoomInstance room)");

            Assert.That(body, Does.Contain("room.environment.bezdna"),
                "IsBottomless no longer reads room.environment.bezdna, so the flag the importer and " +
                "WorldBuilder write reaches nothing.");
        }

        /// <summary>
        /// The floor clamp is the rule's, not a literal. The first draft of this port clamped to
        /// <c>0f</c> — one full tile below the surface AS3 stands a prop on — which only shows in a
        /// room whose bottom row has a hole in it.
        /// </summary>
        [Test]
        public void RoomBoundsClampUsesTheRulesFloor()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PhysicsLayerPath),
                "Vector2 ClampToRoomBounds(RoomInstance room, ObjectInstance obj, Vector2 candidatePosition)");

            Assert.That(body, Does.Contain("BottomlessRule.FloorClampY("),
                "ClampToRoomBounds no longer uses BottomlessRule.FloorClampY, so a prop in a room " +
                "with a hole in its bottom row sinks a tile too deep (Box.as:1053-1056).");
        }

        /// <summary>
        /// The restore pass, and that it is actually called. <c>RestoreFallenProps</c> existing but
        /// unreferenced would be the same "producer with no consumer" shape the audit keeps finding.
        /// </summary>
        [Test]
        public void ActivateRestoresFallenProps()
        {
            string room = SourceLint.ReadStripped(RoomInstancePath);

            string activate = SourceLint.MethodBody(room, "public void Activate()");
            Assert.That(activate, Does.Contain("RestoreFallenProps()"),
                "RoomInstance.Activate no longer restores fallen props, so a crate shoved out of a " +
                "shaft is gone for the rest of the run (Box.setNull(true), Box.as:483-491).");

            string restore = SourceLint.MethodBody(room, "public void RestoreFallenProps()");
            Assert.That(restore, Does.Contain("obj.fellOutOfWorld = false"),
                "RestoreFallenProps does not clear the marker, so the prop is restored every visit " +
                "for ever and `isActive` is written twice.");
            Assert.That(restore, Does.Contain("obj.position = obj.spawnPosition"),
                "RestoreFallenProps does not put the prop back at its authored spot: it would " +
                "re-activate on the room's bottom edge and fall straight out again " +
                "(Box.as:487 `X = this.begX; Y = this.begY`).");
        }

        /// <summary>
        /// The authored position is captured at the one funnel every add path goes through. Captured
        /// anywhere else, a new population path would leave <c>spawnPosition</c> at the origin and the
        /// restore would teleport the prop to the room's corner.
        /// </summary>
        [Test]
        public void AddObjectCapturesTheAuthoredPosition()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(RoomInstancePath), "public void AddObject(ObjectInstance obj)");

            Assert.That(body, Does.Contain("obj.spawnPosition = obj.position"),
                "RoomInstance.AddObject no longer records the authored position (AS3 `begX/begY`), so " +
                "RestoreFallenProps has nowhere to put a prop back.");
        }

        /// <summary>
        /// The save round-trip. A prop that fell out is inactive, and <c>isActive</c> is serialized —
        /// so without these three fields a save written inside a bottomless room loses the marker and
        /// the prop stays gone for ever.
        /// </summary>
        [Test]
        public void SnapshotRoundTripsTheFallStateAndTheAuthoredPosition()
        {
            string snapshot = SourceLint.ReadStripped(SnapshotPath);

            // Whole declarations, not prefixes: `public bool fellOutOfWorldX` contains
            // `public bool fellOutOfWorld`, so a prefix assertion survives a rename.
            Assert.That(snapshot, Does.Contain("public bool fellOutOfWorld;"),
                "ObjectStateSnapshot no longer carries fellOutOfWorld.");
            Assert.That(snapshot, Does.Contain("public float spawnX;"),
                "ObjectStateSnapshot no longer carries the authored X.");
            Assert.That(snapshot, Does.Contain("fellOutOfWorld = obj.fellOutOfWorld"),
                "CreateFrom does not write fellOutOfWorld, so the saved marker is always false.");
            Assert.That(snapshot, Does.Contain("fellOutOfWorld = fellOutOfWorld"),
                "ToObjectInstance does not restore fellOutOfWorld, so a loaded prop is inactive with " +
                "no marker and RestoreFallenProps skips it for ever.");
            Assert.That(snapshot, Does.Contain("spawnX = obj.spawnPosition.x"),
                "CreateFrom does not save the authored position, so a loaded prop restores to the " +
                "origin.");
            Assert.That(snapshot, Does.Contain("spawnPosition = new Vector2(spawnX, spawnY)"),
                "ToObjectInstance does not restore the authored position.");
        }

        // ══ shoot: script → controller → brain → module → mount ══════════════════════════════════

        /// <summary>
        /// The verb is a member of the interface and defaults to "not mine", so a non-turret family
        /// falls through to the ordinary no-such-verb path instead of silently firing.
        /// </summary>
        [Test]
        public void ModuleInterfaceDeclaresTryShootAndDefaultsToFalse()
        {
            string module = SourceLint.ReadStripped(ModuleInterfacePath);

            Assert.That(module, Does.Contain("bool TryShoot();"),
                "ITrapKindModule no longer declares TryShoot, so `shoot` has no family to land on.");
            Assert.That(module, Does.Contain("public virtual bool TryShoot() => false;"),
                "the base no longer defaults TryShoot to false, so a bear trap or a damager would " +
                "claim the `shoot` verb (UnitTurret.as:470 is the only `shoot` branch in the oracle).");
        }

        /// <summary>
        /// The turret's arm: a <b>one-tick pulse</b>, not a held trigger.
        ///
        /// <para><b>Why the negative assertion.</b> <c>SetFiring(true)</c> looks like the obvious
        /// spelling and is wrong twice over: <c>TurretTrapModule.Tick</c> opens with
        /// <c>mount.SetFiring(false)</c>, so the pulse would usually be cleared before the mount was
        /// advanced; and where it survived it would hold the trigger down, turning one scripted shot
        /// into a burst. <c>EnemyWeaponMount.FireOnce</c> exists precisely to be a separate latch.</para>
        /// </summary>
        [Test]
        public void TurretModulePulsesTheTriggerOnce()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(TurretModulePath), "public override bool TryShoot()");

            Assert.That(body, Does.Contain("mount.FireOnce()"),
                "TurretTrapModule.TryShoot no longer pulls the mount's one-tick trigger, so the " +
                "scripted shot fires nothing (UnitTurret.as:472 `currentWeapon.attack()`).");
            Assert.That(body, Does.Not.Contain("SetFiring"),
                "TurretTrapModule.TryShoot uses SetFiring instead of FireOnce: the tick's own " +
                "SetFiring(false) would clear it, and a burst weapon would keep firing after one " +
                "scripted shot.");
            Assert.That(body, Does.Contain("Host.ExecuteAttackAction()"),
                "the no-mount fallback is gone: a turret whose weapon services never arrived would " +
                "silently ignore the script instead of landing the direct hit the tick's own " +
                "fallback lands.");
        }

        /// <summary>
        /// The brain forwards, gated on the kind — the same shape as <c>ActivateDamager</c>, which is
        /// the precedent for a family-specific script verb.
        /// </summary>
        [Test]
        public void BrainForwardsAndGatesOnTheTurretKind()
        {
            string brain = SourceLint.ReadStripped(TrapBrainPath);

            string body = SourceLint.MethodBody(brain, "public bool ShootTurret()");
            Assert.That(body, Does.Contain("_kind != TrapKind.Turret"),
                "TrapBrain.ShootTurret no longer gates on the turret kind, so any trap a script " +
                "addresses `shoot` to would answer it.");
            Assert.That(body, Does.Contain("_module.TryShoot()"),
                "TrapBrain.ShootTurret no longer forwards to the family module, so the decision lives " +
                "in two places.");
        }

        /// <summary>
        /// The controller's override, and its host-write guard.
        ///
        /// <para><b>The guard is not decoration.</b> <c>UnitController.Command</c> opens with
        /// <c>HostWriteGuard.Check</c>; this override returns before reaching it, so a missing check
        /// would let a client latch a trigger on a mirrored mount the host never fired.</para>
        /// </summary>
        [Test]
        public void TurretControllerHandlesTheVerbOnTheHost()
        {
            // TWO classes in this file override `Command` with the same signature — TrapController's
            // `dam` arm and TurretController's `shoot` arm — and `SourceLint.MethodBody` matches the
            // FIRST one, so it would hand back the `dam` body. Slicing the file at `class
            // TurretController` is what makes these assertions about the right class rather than about
            // "somewhere in a 700-line file".
            // Slicing needs the file with its string literals INTACT — the token being asserted below
            // is `"shoot"`, and `ReadStripped` blanks literals, which is the vacuous-lint trap this
            // fixture's header warns about.
            string file = ReadKeepingStrings(TrapControllerPath);
            int turretClass = file.IndexOf("class TurretController", System.StringComparison.Ordinal);

            Assert.That(turretClass, Is.GreaterThan(0), "TrapController.cs no longer declares TurretController.");

            string turret = file.Substring(turretClass);
            string body = SourceLint.MethodBody(turret, "public override bool Command(string verb, string value)");

            Assert.That(body, Does.Contain("\"shoot\""),
                "TurretController no longer matches the `shoot` verb, so a room script's " +
                "`act=\"shoot\"` falls through to the base and is reported as unknown.");
            Assert.That(body, Does.Contain("Brain.Kind == TrapKind.Turret"),
                "the `shoot` arm is not gated on the turret kind — one controller serves the whole " +
                "trap family (see TrapController.Command's `dam` arm).");
            Assert.That(body, Does.Contain("Brain.ShootTurret()"),
                "the `shoot` arm does not reach TrapBrain.ShootTurret.");
            Assert.That(body, Does.Contain("HostWriteGuard.Check("),
                "TurretController.Command no longer guards its host-authoritative write. The base " +
                "UnitController.Command opens with the same check, and this override returns before " +
                "reaching it, so a client could latch a trigger the host never fired.");
            Assert.That(body, Does.Contain("return base.Command(verb, value)"),
                "the override no longer falls through to the base for every other verb, so " +
                "`activate` and `fraction` stop working on a turret.");
        }

        /// <summary>
        /// The vocabulary lists the verb. Not a gate — the <c>@targ</c> dispatch happens before any
        /// vocabulary lookup — but this list is what a reader consults to answer "does the port have
        /// `shoot`", and it is where the audit found the gap.
        /// </summary>
        [Test]
        public void VocabularyListsShoot()
        {
            string vocabulary = ReadKeepingStrings(VocabularyPath);

            int start = vocabulary.IndexOf("ObjectCommands", System.StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0), "ScriptVocabulary.ObjectCommands is gone.");

            int end = vocabulary.IndexOf("};", start, System.StringComparison.Ordinal);
            Assert.That(end, Is.GreaterThan(start), "ObjectCommands has no closing brace.");

            string list = vocabulary.Substring(start, end - start);
            Assert.That(list, Does.Contain("\"shoot\""),
                "ScriptVocabulary.ObjectCommands no longer lists `shoot`, so the audit trail says the " +
                "port has no such verb.");
        }

        /// <summary>
        /// The broadcast's unit half is wired. <c>CreateFull</c> used to pass <c>unitVerbs: null</c>
        /// unconditionally, which made <c>ObjectInteractionBroadcast.SendToUnit</c> report "no unit-verb
        /// sink is wired" for every unit an <c>allid</c> tag matched — the four <c>UnitTurret.command</c>
        /// verbs and the two <c>Unit.command</c> ones were unreachable by broadcast.
        /// </summary>
        [Test]
        public void BroadcastUnitVerbsAreWired()
        {
            string dispatcher = SourceLint.ReadStripped(DispatcherPath);

            Assert.That(dispatcher, Does.Contain("Action<RoomInstance, UnitInstance, string, string> unitVerbs = null"),
                "ObjectActionDispatcher.CreateFull no longer takes a unit-verb sink.");
            Assert.That(dispatcher, Does.Contain("unitVerbs: unitVerbs"),
                "CreateFull still passes a hard-coded null to ObjectInteractionBroadcast, so the unit " +
                "half of an `allact` broadcast stays dead.");

            string areaTrigger = SourceLint.ReadStripped(AreaTriggerPath);
            Assert.That(areaTrigger, Does.Contain("unitVerbs: (room, unit, verb, param) =>"),
                "AreaTriggerSystem no longer supplies the unit-verb sink, and it is the only caller " +
                "that owns the room's live units.");
            // The CALL WITH ITS ARGUMENTS, not the bare method name: this type implements
            // `IUnitCommandHost` itself, so `UnitCommand(` also appears in its own declaration and a
            // bare-name assertion stays green when the forwarding call is renamed.
            Assert.That(areaTrigger, Does.Contain("_unitHost.UnitCommand(room, key, verb, param);"),
                "the supplied sink does not forward to the IUnitCommandHost the script runner uses, " +
                "so a broadcast verb would bypass the uid/code lookup.");
        }
    }
}
