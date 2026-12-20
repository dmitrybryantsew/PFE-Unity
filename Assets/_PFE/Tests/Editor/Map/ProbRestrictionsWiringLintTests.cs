using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Pins the wiring of the three challenge-room restrictions the audit found <b>parsed but not
    /// enforced</b>: <c>portoff</c> (teleportation), <c>petoff</c> (the companion) and <c>prob_help</c>
    /// (the rule terminal).
    ///
    /// <para><b>Why a lint.</b> Every link here crosses a <c>MonoBehaviour</c> — <c>PlayerLocomotionController</c>,
    /// <c>PlayerTelekinesisController</c>, <c>PetBrain</c>, <c>RoomVisualController</c>,
    /// <c>RoomTransitionManager</c> — and arranging any of them outside the editor throws
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before the first
    /// assertion. The state of the art before this fixture was worse than untested: the flags were
    /// <i>read</i> (or not) in places no test could see, and the audit found each of them by reading the
    /// source by hand.</para>
    ///
    /// <para><b>Each test is one restriction, and each assertion is one link.</b> A positive control on
    /// the destination name comes first, so a rename cannot turn a guard into a check of a dead
    /// identifier.</para>
    /// </summary>
    [TestFixture]
    public sealed class ProbRestrictionsWiringLintTests
    {
        private const string EnvironmentPath = "Systems/Map/RoomEnvironment.cs";
        private const string TemplatePath = "Data/Definitions/Map/RoomTemplate.cs";
        private const string ConverterPath = "Systems/Map/DataMigration/AS3ToUnityConverter.cs";
        private const string GeneratorPath = "Systems/Map/RoomGenerator.cs";
        private const string BuilderPath = "Systems/Map/Generation/ProbRoomBuilder.cs";
        private const string WorldBuilderPath = "Systems/Map/WorldBuilder.cs";
        private const string LocomotionPath = "Entities/Player/PlayerLocomotionController.cs";
        private const string TelekinesisPath = "Entities/Player/PlayerTelekinesisController.cs";
        private const string PlayerPath = "Entities/Player/PlayerController.cs";
        private const string PetBrainPath = "Entities/Pets/PetBrain.cs";
        private const string PetCompanionPath = "Entities/Pets/PetCompanion.cs";
        private const string TerminalPath = "Systems/Map/Actions/TerminalActions.cs";
        private const string ProbHostPath = "Systems/Map/Actions/IProbRoomHost.cs";
        private const string TransitionPath = "Systems/Map/Streaming/RoomTransitionManager.cs";
        private const string DoorPath = "Systems/Map/Rendering/DoorPropPresenter.cs";
        private const string TriggerPath = "Systems/Map/Scripting/AreaTriggerSystem.cs";
        private const string ProbStatePath = "Systems/Map/Generation/ProbationState.cs";

        /// <summary>Comment-free source that keeps string literals, for the <c>"portoff"</c>/<c>"petoff"</c>
        /// attribute names — which <see cref="SourceLint.ReadStripped"/> blanks.</summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Assert.IsTrue(System.IO.File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            string text = SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));
            Assert.That(text, Does.Not.Contain("///"), "the comment stripper did not strip");
            return text;
        }

        /// <summary>
        /// <c>portoff</c>: parsed, carried onto the room, and enforced by both of the oracle's readers —
        /// the cast and the telekinesis line of sight.
        /// </summary>
        [Test]
        public void PortOff_IsParsedCarriedAndEnforced()
        {
            string environment = SourceLint.ReadStripped(EnvironmentPath);
            string template = SourceLint.ReadStripped(TemplatePath);
            string converter = ReadKeepingStrings(ConverterPath);
            string generator = SourceLint.ReadStripped(GeneratorPath);
            string locomotion = SourceLint.ReadStripped(LocomotionPath);
            string telekinesis = SourceLint.ReadStripped(TelekinesisPath);

            // ── Positive controls. ───────────────────────────────────────────────────────────────
            Assert.That(environment, Does.Contain("public bool teleportOff"),
                "RoomEnvironment no longer carries the portoff flag — re-point this link.");
            Assert.That(template, Does.Contain("public bool teleportOff"),
                "RoomEnvironmentData no longer carries the portoff flag — re-point this link.");

            // ── Parsed from the room's options, and carried onto the runtime room. ───────────────
            Assert.That(converter, Does.Contain("env.teleportOff = ResolveFlag"),
                "The converter no longer reads `portoff`, so no room can ever forbid teleporting.");
            Assert.That(converter, Does.Contain("\"portoff\""),
                "The converter no longer names the `portoff` attribute.");
            Assert.That(generator, Does.Contain("teleportOff = template.environment.teleportOff"),
                "RoomGenerator does not copy the authored flag onto the room, so the template's value " +
                "stops at the template and every reader below sees the permissive default.");

            // ── Reader 1: the cast (UnitPlayer.as:2168). ─────────────────────────────────────────
            string teleport = SourceLint.MethodBody(
                locomotion, "private void TryConsumeTeleport(MovementMotorState state)");

            int gate = teleport.IndexOf("teleportOff", StringComparison.Ordinal);
            int move = teleport.IndexOf("_motor.TeleportTo(", StringComparison.Ordinal);

            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "TryConsumeTeleport does not consult teleportOff, so Q teleports in a portoff room — " +
                "which is 25 of the 66 challenge rooms.");
            Assert.That(move, Is.GreaterThanOrEqualTo(0),
                "TryConsumeTeleport no longer calls TeleportTo — re-point this link.");
            Assert.That(gate, Is.LessThan(move),
                "The portoff gate sits AFTER the teleport, so it guards nothing.");

            // ── Reader 2: telekinesis line of sight (UnitPlayer.as:1792). ───────────────────────
            Assert.That(telekinesis, Does.Contain("room.environment.teleportOff"),
                "The telekinesis line-of-sight test no longer honours `portoff`. AS3's condition is " +
                "`(pers.telemaster == 0 || !loc.portOn) && !loc.isLine(...)`, so a portoff room binds " +
                "the grab to line of sight even for a maxed telemaster.");
        }

        /// <summary>
        /// <c>petoff</c>: three sources, one flag, and the three consumers that make it mean something.
        /// </summary>
        [Test]
        public void PetOff_IsCarriedFromAllThreeSources_AndEnforced()
        {
            string environment = SourceLint.ReadStripped(EnvironmentPath);
            string converter = ReadKeepingStrings(ConverterPath);
            string generator = SourceLint.ReadStripped(GeneratorPath);
            string worldBuilder = SourceLint.ReadStripped(WorldBuilderPath);
            string builder = SourceLint.ReadStripped(BuilderPath);
            string player = SourceLint.ReadStripped(PlayerPath);
            string brain = SourceLint.ReadStripped(PetBrainPath);
            string companion = SourceLint.ReadStripped(PetCompanionPath);

            Assert.That(environment, Does.Contain("public bool petsOff"),
                "RoomEnvironment no longer carries the pet flag — re-point this link.");

            // Source 1: the room's own `<options petoff>`.
            Assert.That(converter, Does.Contain("env.petsOff = ResolveFlag"),
                "The converter no longer reads `petoff`.");
            Assert.That(generator, Does.Contain("petsOff = template.environment.petsOff"),
                "RoomGenerator does not copy the authored pet flag onto the room.");

            // Source 2: a conf-2 land's cells below row 1 (Land.as:568-571).
            Assert.That(worldBuilder, Does.Contain("if (!cell.PetOn"),
                "WorldBuilder no longer applies LandLayoutPlan.PetOn, so a conf-2 land lets the pet into " +
                "every room below the top two rows. The flag is planned and had no consumer, which is " +
                "exactly the shape this lint exists to prevent recurring.");

            // Source 3: every challenge room that is not a boss room (Probation.as:100-103).
            string build = SourceLint.MethodBody(
                builder, "public static RoomInstance Build(RoomGenerator generator, RoomTemplate template, string probId,");

            Assert.That(build, Does.Contain("if (!isBoss"),
                "ProbRoomBuilder no longer applies `tip != 2`, so the companion follows the player into " +
                "32 of the 66 challenge rooms — the restriction Probation.as:100-103 exists to impose.");

            // Consumer 1: the single binding of the provider.
            Assert.That(player, Does.Contain("_petCompanion.PetsAllowedProvider = room =>"),
                "PlayerController no longer binds PetsAllowedProvider, so every room answers `true` and " +
                "every consumer below is dead code with a green test.");

            // Consumer 2: the pet does not tick in such a room (UnitPet.as:129-134).
            string brainTick = SourceLint.MethodBody(brain, "public override void SimTick(int tickIndex)");

            int petGate = brainTick.IndexOf("petsOff", StringComparison.Ordinal);
            int control = brainTick.IndexOf("PetControl(", StringComparison.Ordinal);

            Assert.That(petGate, Is.GreaterThanOrEqualTo(0),
                "PetBrain.SimTick does not consult petsOff, so a pet keeps fighting inside a challenge " +
                "room that forbids it. AS3's UnitPet.step is `if(World.w.loc.petOn) super.step()`.");
            Assert.That(control, Is.GreaterThanOrEqualTo(0),
                "PetBrain.SimTick no longer calls PetControl — re-point this link.");
            Assert.That(petGate, Is.LessThan(control),
                "The petOn gate sits AFTER PetControl, so the pet has already acted.");

            // Consumer 3: the pet that is already out is hidden, not dismissed (UnitPlayer.as:634).
            string companionTick = SourceLint.MethodBody(companion, "public void SimTick(int tickIndex)");
            Assert.That(companionTick, Does.Contain("pet.SetBodyVisible(petsAllowedHere"),
                "PetCompanion.SimTick no longer hides the pet in a room that forbids it. AS3's inLoc " +
                "sets `visible = petOn && sost < 3`, so the companion must vanish without being " +
                "dismissed — leaving the room brings it back.");
        }

        /// <summary>
        /// P0-1/P0-2/P1 wiring: room-rebuild HP preservation, the level-up + stat-refresh hooks, the
        /// radiation pet heal, runtime `stay` perches, NPC pet gate, PipBuck pet surfaces and the
        /// potion/radcookie hooks.
        /// </summary>
        [Test]
        public void PetFixes_AreWiredAndNotPlaceholderGaps()
        {
            string controller = ReadKeepingStrings("Entities/Pets/PetController.cs");
            string companion = ReadKeepingStrings(PetCompanionPath);
            string brain = ReadKeepingStrings(PetBrainPath);
            string player = ReadKeepingStrings(PlayerPath);
            string radiation = SourceLint.ReadStripped("Entities/Player/PlayerRadiationTicker.cs");
            string npc = ReadKeepingStrings("Entities/Units/UnitNPCController.cs");
            string bootstrapper = SourceLint.ReadStripped("UI/PipBuck/PipBuckBootstrapper.cs");
            string statSource = SourceLint.ReadStripped("UI/PipBuck/PlayerPipStatSource.cs");
            string inventory = ReadKeepingStrings("Systems/Inventory/PlayerInventory.cs");

            Assert.That(controller, Does.Contain("public void Call(bool allowResurrect = true)"),
                "PetController.Call must gate the resurrect arm for the room-rebuild path.");
            Assert.That(controller, Does.Contain("ResumeAfterRoomChange"),
                "PetController must expose the non-resurrecting room-rebuild resume.");
            Assert.That(companion, Does.Contain("pet.ResumeAfterRoomChange()"),
                "PetCompanion.EnsureSpawned must resume a rebuilt pet instead of calling Call().");
            Assert.That(companion, Does.Contain("EnsureSpawned(kind, rebuildIfOut: false)"),
                "CallPet must not double-invoke Call() on a fresh summon.");

            Assert.That(player, Does.Contain("_characterStats.onLevelUp += OnCharacterLevelUp"),
                "PlayerController must subscribe onLevelUp for pet rescale + free revive.");
            Assert.That(companion, Does.Contain("RefreshActivePet()"),
                "PetCompanion.OnPlayerLevelUp / stat recalc must refresh the live pet.");

            Assert.That(radiation, Does.Contain("HealFromRadiationAmount(result.PetHeal)"),
                "PlayerRadiationTicker must feed the phoenix radiation heal (UnitPlayer.as:943).");

            string perch = SourceLint.MethodBody(brain, "bool TryFindPerch(RoomInstance room, float roomHeightPixels, float flyX, float flyY,");
            Assert.That(perch, Does.Not.Contain("GetAttribute(\"stay\")"),
                "Perch must use runtime Box.stay, not an authored attribute.");
            Assert.That(perch, Does.Contain("dynamicState.stay"),
                "Perch must read ObjectInstance.runtimeState.dynamicState.stay.");

            Assert.That(brain, Does.Contain("TurretIsTargetable"),
                "PetBrain.FindTarget must skip idle turrets (UnitPet.as:389).");
            Assert.That(brain, Does.Contain("GetVulnerability"),
                "PetBrain.FindTarget must read the real weapon-damage vulnerability.");
            Assert.That(brain, Does.Contain("Armour.energyRating"),
                "PetBrain.FindTarget must use the target's magic/energy armour (optEnW).");
            Assert.That(brain, Does.Contain("SetIgnoreTileCollisionForStep(!_mater)"),
                "PetBrain.ApplyThrust must gate tile collision on mater.");
            Assert.That(controller, Does.Contain("ApplyFlightBrakeCore"),
                "PetController must override the generic flyer brake for pets.");
            Assert.That(brain, Does.Contain("public bool Goto("), "PetBrain must port UnitPet.goto.");
            Assert.That(brain, Does.Contain("public bool Atk("), "PetBrain must port UnitPet.atk.");
            Assert.That(player, Does.Contain("PollPetCommand(controlActive)"),
                "PlayerController must poll the U pet key.");

            Assert.That(npc, Does.Not.Contain("hasPet: _ => false"),
                "UnitNPCController must no longer hardcode hasPet false.");
            Assert.That(npc, Does.Contain("player.Pets.HasPet(petId)"),
                "UnitNPCController must read the live PetCompanion for <dial pet=...>.");

            Assert.That(bootstrapper, Does.Contain("PetProvider = ResolvePetCondition"),
                "PipBuck status row 6 must bind PetProvider.");
            Assert.That(statSource, Does.Not.Contain("vitals.HasPhoenix = false"),
                "PlayerPipStatSource must not hardcode HasPhoenix false.");

            Assert.That(inventory, Does.Contain("heal == \"pet\""),
                "UsePotion must implement the radcookie heal=\"pet\" guard.");
            Assert.That(inventory, Does.Contain("companion.HealPet("),
                "UsePotion must apply the @hpet pet heal.");
        }

        /// <summary>
        /// <c>prob_help</c>: the terminal branch, the host, the page composer, and <b>both</b>
        /// dispatchers.
        /// </summary>
        [Test]
        public void ProbHelp_IsRegistered_Composed_AndReachableFromBothDispatchers()
        {
            string terminals = ReadKeepingStrings(TerminalPath);
            string probHost = SourceLint.ReadStripped(ProbHostPath);
            string transition = SourceLint.ReadStripped(TransitionPath);
            string door = SourceLint.ReadStripped(DoorPath);
            string trigger = SourceLint.ReadStripped(TriggerPath);
            string probState = SourceLint.ReadStripped(ProbStatePath);

            // ── The branch is registered, not a gap. ─────────────────────────────────────────────
            Assert.That(terminals, Does.Contain("new TerminalAction(\"prob_help\""),
                "`prob_help` is no longer registered as a TerminalAction, so a termh terminal falls " +
                "through to the tagged broadcast and prints nothing — 34 of the 66 rooms have one.");
            Assert.That(terminals, Does.Not.Contain("RegisterGap(dispatcher, host, \"prob_help\""),
                "`prob_help` is registered as a GAP again, which is the exact state the audit found.");

            // ── The page composer exists and is the one the host calls. ──────────────────────────
            Assert.That(probState, Does.Contain("public static string Compose("),
                "ProbHelpText.Compose is gone — re-point this link.");

            Assert.That(probHost, Does.Contain("bool ShowHelp(RoomInstance room);"),
                "IProbRoomHost no longer declares ShowHelp(RoomInstance), so the terminal branch has " +
                "nothing to call. The room argument is the multiplayer contract: a peer in another " +
                "challenge room must get that room's page.");

            // ── The host composes from the ROOM and shows it as the information panel. ───────────
            string showHelp = SourceLint.MethodBody(transition, "public bool ShowHelp(RoomInstance room)");

            Assert.That(showHelp, Does.Contain("ProbHelpText.Compose("),
                "RoomTransitionManager.ShowHelp does not use the page composer, so the restrictions it " +
                "lists are assembled somewhere else and can disagree with the ones enforced.");
            Assert.That(showHelp, Does.Contain("ShowRawDialogue("),
                "ShowHelp composes the page and never shows it — the read-then-ignore shape.");
            Assert.That(showHelp, Does.Contain(", 1, false, true)"),
                "The page is no longer shown as the INFORMATION panel (mod 1) with wait. AS3's " +
                "`gui.informText` is that panel, not the dialogue window.");

            // ── Both dispatchers bind the terminal host. ─────────────────────────────────────────
            Assert.That(door, Does.Contain("ShowProbHelp = room =>"),
                "DoorPropPresenter no longer binds ShowProbHelp, so the terminal branch reports a " +
                "missing capability and stops.");
            Assert.That(trigger, Does.Contain("terminalHost: PFE.Systems.Map.Rendering.DoorPropPresenter.CreateTerminalHost()"),
                "AreaTriggerSystem's dispatcher has no terminal host, so a termh reached through an " +
                "area trigger falls through to the broadcast. That was the second half of this gap.");
        }
    }
}
