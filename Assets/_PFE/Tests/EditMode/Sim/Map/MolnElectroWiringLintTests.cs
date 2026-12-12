using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Sim.Map
{
    /// <summary>
    /// Pins the wires that make the lightning plates and the electric floor observable — the half no
    /// behavioural fixture can reach offline.
    ///
    /// <para><b>Why lints.</b> Both features had every ingredient except a caller. <c>MapObjectDefinition</c>
    /// carried <c>moln</c> and <c>electro</c> in its <c>legacyAttributes</c> all along,
    /// <c>TerminalVerb.ElectroCheck</c> was registered with two unbound host delegates, and
    /// <c>RoomEnvironment</c> documented <c>wdam</c> the same way. The defects are missing or misplaced
    /// calls, and observing a call needs a room, a collider and a running engine — which throws
    /// <c>SecurityException</c> in the wall before the first assertion. Reading the shipping source is
    /// the one guard that executes everywhere.</para>
    /// </summary>
    [TestFixture]
    public sealed class MolnElectroWiringLintTests
    {
        private const string RoomInstancePath = "Systems/Map/RoomInstance.cs";
        private const string ObjectDataPath = "Systems/Map/MapObjectData.cs";
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";
        private const string SpawnerPath = "Systems/Map/Rendering/RoomUnitSpawner.cs";
        private const string VisualPath = "Systems/Map/Rendering/RoomVisualController.cs";
        private const string DoorPresenterPath = "Systems/Map/Rendering/DoorPropPresenter.cs";
        private const string DefinitionPath = "Data/Definitions/MapObjectDefinition.cs";

        /// <summary>
        /// Read one shipping file with its comments stripped but its <b>string literals kept</b>.
        ///
        /// <para><b>Why not <see cref="SourceLint.ReadStripped"/>.</b> Three of the assertions below are
        /// about attribute <i>keys</i> — <c>"moln"</c>, <c>"period"</c>, <c>"electro"</c>, <c>"phase"</c>
        /// — and <c>ReadStripped</c> blanks string literals, so an assertion on a blank file passes on
        /// any content at all. That trap has already produced one vacuous lint in this project.</para>
        /// </summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            return SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));
        }

        // ── the plate: data → tick → sweep → damage ──────────────────────────────────────────────

        /// <summary>
        /// The three readers exist and read the oracle's own attribute keys.
        ///
        /// <para><b>Read through <see cref="SourceLint.StripCommentsKeepStrings"/>, not
        /// <c>ReadStripped</c>.</b> The tokens being asserted are <i>quoted literals</i>
        /// (<c>"moln"</c>, <c>"period"</c>, <c>"electro"</c>), and <c>ReadStripped</c> blanks string
        /// literals — an assertion on a blank file passes on any content at all. That trap has already
        /// cost this project one vacuous lint.</para>
        /// </summary>
        [Test]
        public void Definition_ReadsTheThreeOracleAttributes()
        {
            string definition = ReadKeepingStrings(DefinitionPath);

            Assert.That(definition, Does.Contain("GetAttribute(\"moln\")"),
                "MapObjectDefinition no longer reads @moln, so no plate has a damage value.");
            Assert.That(definition, Does.Contain("ParseIntAttribute(\"period\", 60)"),
                "MapObjectDefinition no longer reads @period with the oracle's 60-tick default " +
                "(Box.as:78) — a plate would fire once per tick.");
            Assert.That(definition, Does.Contain("GetAttribute(\"electro\")"),
                "MapObjectDefinition no longer reads @electro, so the electric floor reads zero.");

            Assert.That(definition, Does.Contain("public float GetMolnDamage()"));
            Assert.That(definition, Does.Contain("public int GetMolnPeriod()"));
            Assert.That(definition, Does.Contain("public float GetElectroDamage()"));
        }

        /// <summary>
        /// The runtime state carries the countdown, and the definition carries the period — the split
        /// AS3 makes between <c>node.@period</c> and the placement's <c>@phase</c>.
        /// </summary>
        [Test]
        public void RuntimeState_CarriesTheCountdown()
        {
            string data = SourceLint.ReadStripped(ObjectDataPath);

            Assert.That(data, Does.Contain("public int molnTicks;"),
                "MapObjectRuntimeStateData no longer carries molnTicks, so the plate cannot count.");
        }

        /// <summary>
        /// The placement wins over the definition for <c>moln</c>, <c>period</c> and <c>electro</c>, and
        /// the phase seeds the countdown.
        ///
        /// <para><b>Order is the assertion.</b> <c>Box.as:204</c> reads the definition and <c>:361</c>
        /// re-reads the placement over it, so a port that asked the definition first and fell back to
        /// the placement would ignore every per-placement <c>period="30"</c> in the <c>moln</c> room —
        /// the room would run at the definition's 40 and the plates would no longer interleave.
        /// </para>
        /// </summary>
        [Test]
        public void Placement_OverridesTheDefinition_AndSeedsThePhase()
        {
            string room = ReadKeepingStrings(RoomInstancePath);

            string body = SourceLint.MethodBody(room, "public bool TryResolveEmitter()");

            int molnPlacement = body.IndexOf("TryGetFloatAttribute(attributes, \"moln\"", System.StringComparison.Ordinal);
            int molnDefinition = body.IndexOf("definition.GetMolnDamage()", System.StringComparison.Ordinal);
            Assert.GreaterOrEqual(molnPlacement, 0, "TryResolveEmitter no longer reads the placement's @moln");
            Assert.GreaterOrEqual(molnDefinition, 0, "TryResolveEmitter no longer falls back to the definition");
            Assert.Less(molnPlacement, molnDefinition,
                "the definition was consulted before the placement — Box.as:361 lets the placement win");

            Assert.That(body, Does.Contain("TryGetIntAttribute(attributes, \"period\""),
                "the placement's @period is ignored, so the moln room runs at the definition's rate");
            Assert.That(body, Does.Contain("TryGetIntAttribute(attributes, \"phase\""),
                "the placement's @phase is ignored — every plate in the moln room would fire on one frame");
            Assert.That(body, Does.Contain("runtimeState.molnTicks = phase;"),
                "the phase is read but never written into the countdown");
            Assert.That(body, Does.Contain("TryGetFloatAttribute(attributes, \"electro\""),
                "the placement's @electro is ignored");
        }

        /// <summary>
        /// The room steps every object's plate, in the same loop that steps the autoclose countdown,
        /// and the plate fires only on a due tick.
        /// </summary>
        [Test]
        public void Room_StepsEveryPlateInTheObjectLoop()
        {
            string room = SourceLint.ReadStripped(RoomInstancePath);

            int update = room.IndexOf("obj.Update();", System.StringComparison.Ordinal);
            int autoClose = room.IndexOf("StepAutoClose(obj);", System.StringComparison.Ordinal);
            int moln = room.IndexOf("StepMoln(obj);", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(update, 0);
            Assert.Greater(autoClose, update, "StepAutoClose is no longer in the object loop");
            Assert.Greater(moln, autoClose,
                "StepMoln is not in the per-object loop, or runs before the autoclose step — AS3 keeps " +
                "both counters inside the object's own Box.step");

            string body = SourceLint.MethodBody(room, "private void StepMoln(ObjectInstance obj)");

            Assert.That(body, Does.Contain("obj.TryResolveEmitter()"),
                "StepMoln no longer resolves the emitter, so molnDamage stays at its default of 0");
            Assert.That(body, Does.Contain("if (MolnRule.Step(ref obj.runtimeState.molnTicks, obj.molnPeriod))"),
                "StepMoln no longer advances the countdown through MolnRule.Step");
            Assert.That(body, Does.Contain("MolnHook?.Invoke(this, obj);"),
                "StepMoln advances the countdown and never fires, which is exactly the inert state this " +
                "feature removes");

            // The fire must be INSIDE the due test, not after it: a plate that discharged every tick
            // would kill anything standing on it on the first frame.
            int due = body.IndexOf("if (MolnRule.Step(", System.StringComparison.Ordinal);
            int fire = body.IndexOf("MolnHook?.Invoke(this, obj);", System.StringComparison.Ordinal);
            Assert.Less(due, fire, "MolnHook is fired outside the due-tick guard");
        }

        /// <summary>
        /// The sweep tests the oracle's rectangle and hands the damage to the unit's own entry point.
        /// </summary>
        [Test]
        public void Spawner_SweepsTheRoomsBodiesThroughTheUnitEntryPoint()
        {
            string spawner = SourceLint.ReadStripped(SpawnerPath);
            string body = SourceLint.MethodBody(spawner, "public int ApplyMolnDischarge(RoomInstance room, ObjectInstance plate)");

            Assert.That(body, Does.Contain("if (plate.molnDamage <= 0f)"),
                "ApplyMolnDischarge no longer refuses a prop with no charge");
            Assert.That(body, Does.Contain("MolnRule.Overlaps("),
                "ApplyMolnDischarge no longer uses the oracle's rectangle test");
            Assert.That(body, Does.Contain("controller.RoomLocalBoundsPixels()"),
                "ApplyMolnDischarge no longer tests the unit's BODY box — AS3 compares the plate " +
                "against X1..Y2 (Unit.as:1872-1881), not against the small feet rect");
            Assert.That(body, Does.Contain("controller.ApplyBoxLightning(plate.molnDamage)"),
                "ApplyMolnDischarge no longer routes the bolt through UnitController.ApplyBoxLightning");
            Assert.That(body, Does.Contain("ReferenceEquals(room, _room)"),
                "ApplyMolnDischarge no longer checks that the room is this spawner's own — two rooms " +
                "are alive at once during any land transition");
        }

        /// <summary>
        /// The unit's lightning entry point reports through the damage authority as <c>D_SPARK</c>, and
        /// does <b>not</b> grant contact invulnerability.
        ///
        /// <para><b>The absence is the assertion.</b> AS3's moln arm returns before
        /// <c>this.neujaz = this.neujazMax</c>, so a bolt leaves the target hittable; a port that
        /// granted the window would make the <c>moln</c> room safer than the oracle's.</para>
        /// </summary>
        [Test]
        public void Unit_LightningGoesThroughTheDamageAuthority_WithoutGrantingGrace()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string body = SourceLint.MethodBody(unit, "public virtual bool ApplyBoxLightning(float damage)");

            Assert.That(body, Does.Contain("ReportEffectDamage(damage, DamageType.Spark)"),
                "ApplyBoxLightning does not report a SPARK hit — D_SPARK is the oracle's type (Unit.as:4219)");
            Assert.That(body, Does.Contain("IsContactInvulnerable"),
                "ApplyBoxLightning ignores neujaz — AS3 tests it ABOVE the moln branch (Unit.as:4213)");
            Assert.That(body, Does.Not.Contain("GrantContactInvulnerability"),
                "ApplyBoxLightning grants contact invulnerability. The moln arm returns before " +
                "`neujaz = neujazMax`, so lightning must NOT make the target immune to the next hit.");
        }

        /// <summary>
        /// The scene binds the room's fire slot, and gates the damage on host authority while drawing
        /// the bolt on both peers.
        /// </summary>
        [Test]
        public void Visual_BindsTheSlot_AndOnlyTheHostDealsDamage()
        {
            string visual = SourceLint.ReadStripped(VisualPath);

            Assert.That(visual, Does.Contain("roomInstance.MolnHook = StepMoln;"),
                "RoomVisualController no longer binds MolnHook, so every plate ticks into nothing");

            string body = SourceLint.MethodBody(visual, "private void StepMoln(RoomInstance room, ObjectInstance plate)");

            int clientGate = body.IndexOf("SimPeerRole.Client", System.StringComparison.Ordinal);
            int sweep = body.IndexOf("ApplyMolnDischarge(room, plate)", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(clientGate, 0,
                "StepMoln no longer gates on authority, so a client would apply the plate's damage " +
                "locally on top of the host's replicated result");
            Assert.Greater(sweep, clientGate,
                "the damage sweep runs before the client gate");
        }

        // ── the field: fold → tick → shock ───────────────────────────────────────────────────────

        /// <summary>
        /// The room folds its field from closed plates, through the pure rule, and stores it.
        /// </summary>
        [Test]
        public void Room_FoldsTheFieldFromClosedPlates()
        {
            string room = SourceLint.ReadStripped(RoomInstancePath);
            string body = SourceLint.MethodBody(room, "public void RecomputeElectro()");

            Assert.That(body, Does.Contain("ElectroFieldRule.Contribution(open, obj.electroDamage)"),
                "RecomputeElectro no longer goes through the pure rule, so the open/closed polarity is " +
                "unpinned");
            Assert.That(body, Does.Contain("ElectroFieldRule.Stronger("),
                "RecomputeElectro no longer takes the maximum — plates would stack");
            Assert.That(body, Does.Contain("runtimeState.isOpen"),
                "RecomputeElectro no longer reads the plate's open state, which is the ONLY thing that " +
                "turns the floor off (Location.as:2893)");
            Assert.That(body, Does.Contain("electroDamage = field;"),
                "RecomputeElectro computes a field and never stores it");
        }

        /// <summary>
        /// The fold runs at room build, which is AS3's <c>setObjects</c> call site.
        /// </summary>
        [Test]
        public void Room_FoldsTheFieldWhenItActivates()
        {
            string room = SourceLint.ReadStripped(RoomInstancePath);
            string body = SourceLint.MethodBody(room, "public void Activate()");

            Assert.That(body, Does.Contain("RecomputeElectro();"),
                "Activate no longer folds the field, so a room entered for the first time has no " +
                "electric floor until someone presses a panel");
        }

        /// <summary>
        /// The electric tick runs <b>before</b> the wound gate, and only for the player.
        ///
        /// <para><b>Both halves matter.</b> A player standing still on a live metal plate has every
        /// status counter at rest, so a tick placed after <c>if (_status.IsIdle …) return;</c> would
        /// never run in exactly the case the floor exists for. And the oracle's check is in
        /// <c>UnitPlayer.animate()</c>, not in <c>Unit</c> — an enemy walking the same floor is not
        /// shocked in AS3 either.</para>
        /// </summary>
        [Test]
        public void Unit_TheElectricTickRunsBeforeTheWoundGate_AndOnlyForThePlayer()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string body = SourceLint.MethodBody(unit, "public void TickStatus()");

            int playerGate = body.IndexOf("if (IsPlayer)", System.StringComparison.Ordinal);
            int shockCall = body.IndexOf("TickElectricShock(room);", System.StringComparison.Ordinal);
            int idleGate = body.IndexOf("if (_status.IsIdle", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(playerGate, 0, "TickStatus no longer gates the electric floor on IsPlayer");
            Assert.Greater(shockCall, playerGate, "TickElectricShock is called outside the IsPlayer gate");
            Assert.GreaterOrEqual(idleGate, 0);
            Assert.Less(shockCall, idleGate,
                "TickElectricShock runs AFTER the idle early-out, so a player standing still on a live " +
                "metal plate is never shocked — the one case the floor exists for");
        }

        /// <summary>
        /// The shock itself: decrement, read the field, arm the cooldown <b>before</b> the damage.
        /// </summary>
        [Test]
        public void Unit_TheShockUsesTheRuleAndArmsTheCooldownFirst()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string body = SourceLint.MethodBody(unit, "void TickElectricShock(RoomInstance room)");

            Assert.That(body, Does.Contain("_electroCooldownTicks = ElectroFieldRule.Tick(_electroCooldownTicks);"),
                "TickElectricShock no longer decrements through ElectroFieldRule.Tick");
            Assert.That(body, Does.Contain("room.electroDamage"),
                "TickElectricShock no longer reads the room's folded field");
            Assert.That(body, Does.Contain("ElectroFieldRule.Shocks(IsStandingOnConductingSurface(), IsInWater, field, _electroCooldownTicks)"),
                "TickElectricShock no longer goes through the pure gate — the four grounding arms and " +
                "the cooldown test are unpinned");

            int arm = body.IndexOf("_electroCooldownTicks = ElectroFieldRule.ShockCooldownTicks;", System.StringComparison.Ordinal);
            int damage = body.IndexOf("ReportEffectDamage(field, DamageType.Spark);", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(arm, 0, "TickElectricShock no longer arms the 20-tick cooldown");
            Assert.GreaterOrEqual(damage, 0, "TickElectricShock no longer reports a SPARK hit");
            Assert.Less(arm, damage,
                "the cooldown is armed AFTER the damage, so a lethal shock can be followed by a second " +
                "one in the same frame");

            Assert.That(body, Does.Contain("EnvironmentHazardFeedback.ShowInfo("),
                "TickElectricShock no longer announces electroOn — the player is shocked with no warning");

            // The entry grace is a SEPARATE number from the shock cooldown (45 vs 20) and it is armed
            // on the announcement, not on the shock. Using the shock cooldown here would make walking
            // into a live room cost a shock on the first tick; not arming anything at all would do the
            // same. Both are one identifier away from correct, which is why it is pinned.
            Assert.That(body, Does.Contain("_electroCooldownTicks = ElectroFieldRule.EntryGraceTicks;"),
                "the entry grace is not armed — AS3's inLoc gives 45 ticks before the floor starts " +
                "hurting (UnitPlayer.as:673)");
        }

        /// <summary>
        /// The grounding probe samples the floor, not the body.
        ///
        /// <para><b>This is the mistake <c>ResolveTileGravity</c>'s sample point invites.</b> That probe
        /// reads a quarter of the body height <i>up</i> because a lift shaft's area is stamped over the
        /// air a unit occupies; copying it here would read the air the body is standing in, which is
        /// <c>mat 0</c> everywhere, and the floor would never conduct.</para>
        /// </summary>
        [Test]
        public void Unit_TheGroundingProbeSamplesBelowTheFeet()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string body = SourceLint.MethodBody(unit, "protected bool IsStandingOnConductingSurface()");

            Assert.That(body, Does.Contain("feet.y - 1f"),
                "IsStandingOnConductingSurface no longer samples below the feet, so it reads the air " +
                "the body is in rather than the floor it stands on");
            Assert.That(body, Does.Contain("if (!_isGrounded)"),
                "IsStandingOnConductingSurface no longer requires groundedness — AS3's first term is " +
                "`stay &&`, which is what lets a player jump over a live plate");
            Assert.That(body, Does.Contain("ElectroFieldRule.ConductingMaterial"),
                "IsStandingOnConductingSurface no longer compares against the named metal index");
        }

        /// <summary>
        /// The terminal's two host delegates are bound — the gap the audit named.
        /// </summary>
        [Test]
        public void Terminal_BindsBothElectroDelegates()
        {
            string door = SourceLint.ReadStripped(DoorPresenterPath);

            Assert.That(door, Does.Contain("ElectroCheck = room => room?.RecomputeElectro(),"),
                "the electro_check terminal still has no ElectroCheck delegate, so pressing an elpanel " +
                "does nothing");
            Assert.That(door, Does.Contain("ElectroDamage = room => room != null ? (int)room.electroDamage : 0,"),
                "the electro_check terminal has no ElectroDamage delegate, so it always reports " +
                "electroOff — the inverted polarity the oracle warns about");
        }

        /// <summary>
        /// The HUD resolves the hazard line through the same <c>info</c>-table helper the take path and
        /// <c>closeProb</c> use, and unsubscribes on destroy.
        /// </summary>
        [Test]
        public void Hud_ResolvesTheHazardLine_AndUnsubscribes()
        {
            string hud = SourceLint.ReadStripped("Core/HudBootstrapper.cs");

            Assert.That(hud, Does.Contain("EnvironmentHazardFeedback.InfoShown += OnEnvironmentInfo;"),
                "HudBootstrapper no longer subscribes to the environment hazard line");
            Assert.That(hud, Does.Contain("EnvironmentHazardFeedback.InfoShown -= OnEnvironmentInfo;"),
                "HudBootstrapper never unsubscribes, so a rebuilt HUD double-pushes every line");

            string body = SourceLint.MethodBody(hud, "private void OnEnvironmentInfo(string infoKey)");

            Assert.That(body, Does.Contain("PickupFeedbackRules.InfoLine("),
                "OnEnvironmentInfo no longer resolves through the shared info-table helper, so " +
                "`electroOn` would be printed as a raw key");
        }
    }
}
