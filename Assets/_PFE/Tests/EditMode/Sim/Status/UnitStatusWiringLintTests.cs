using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Sim.Status
{
    /// <summary>
    /// Pins the <b>wires</b> that make the wound/stun counters observable — the half no behavioural
    /// test can reach in this project's offline harness.
    ///
    /// <para><b>Why lints.</b> Every defect this fixture guards against is a missing or misplaced call,
    /// not a wrong formula: the tick exists but nothing calls it, the producer exists but records the
    /// code as unmapped, the strip is fed a literal zero. Those need a <c>GameObject</c>, a room and a
    /// component graph to observe, and outside the editor that throws
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before the first
    /// assertion. Reading the shipping source is the one form of guard that executes everywhere.
    /// <see cref="SourceLint.ReadStripped"/> removes comments <i>and</i> string literals first, so a
    /// wire cannot be "kept" by a comment that names it — the failure mode that makes a source lint
    /// green and meaningless.</para>
    /// </summary>
    [TestFixture]
    public sealed class UnitStatusWiringLintTests
    {
        private const string ProducerPath = "Systems/Combat/OnHitEffectProducers.cs";
        private const string DamageSystemPath = "Systems/Combat/DamageSystem.cs";
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";
        private const string StripViewPath = "UI/HUD/StatusEffectStripView.cs";
        private const string MedSourcePath = "UI/PipBuck/PipMedSource.cs";
        private const string InventoryPath = "Systems/Inventory/PlayerInventory.cs";
        private const string CharacterStatsPath = "Systems/RPG/CharacterStats.cs";
        private const string HealthBarViewPath = "UI/HUD/HealthBarView.cs";
        private const string HudViewModelPath = "UI/HUD/HUDViewModel.cs";
        private const string HudBootstrapperPath = "Core/HudBootstrapper.cs";
        private const string EnemyBrainPath = "Entities/Enemies/Core/EnemyBrain.cs";
        private const string NpcBrainPath = "Entities/Enemies/Core/UnitNpcBrain.cs";

        private static int CountOf(string source, string needle)
        {
            int count = 0;
            int at = 0;
            while ((at = source.IndexOf(needle, at, System.StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += needle.Length;
            }

            return count;
        }

        // ── The producer ──────────────────────────────────────────────────────

        /// <summary>
        /// <c>poison</c>, <c>cut</c> and <c>stun</c> must reach the counters. Before this landed all
        /// three fell into a shared <c>RecordUnmappedName("dopEffect:" + dopEffect)</c> arm, so a
        /// venom round and a club both did nothing but increment a diagnostic.
        /// </summary>
        [Test]
        public void Producer_TheThreePlainCounterArmsAccumulate()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProducerPath), "private static void ApplyWeaponDop(");

            Assert.That(body, Does.Contain("receiver.AccumulateWound(UnitStatusKind.Poison, dopDamage)"),
                "the poison arm no longer accumulates onto the counter");
            Assert.That(body, Does.Contain("receiver.AccumulateWound(UnitStatusKind.Cut, dopDamage)"),
                "the cut arm no longer accumulates onto the counter");
            Assert.That(body, Does.Contain("receiver.SetStun(UnitStatusMath.StunFramesFor(dopDamage))"),
                "the stun arm no longer assigns the frame counter");
        }

        /// <summary>
        /// Exactly one <c>RecordUnmappedName</c> must remain in the dop mapping — the <c>default</c>
        /// arm, which is the only honest place for it. A second one means a wound code is being
        /// reported instead of applied again.
        /// </summary>
        [Test]
        public void Producer_OnlyTheUnknownCodeIsStillReportedAsUnmapped()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProducerPath), "private static void ApplyWeaponDop(");

            Assert.That(CountOf(body, "RecordUnmappedName"), Is.EqualTo(1),
                "one `RecordUnmappedName` (the default arm) is correct; more means a wound code is " +
                "back to being reported rather than applied");
        }

        /// <summary>
        /// The three guards are asymmetric in the oracle, and the producer must call the asymmetry
        /// rather than approximate it.
        /// </summary>
        [Test]
        public void Producer_EachArmCallsItsOwnGuard()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProducerPath), "private static void ApplyWeaponDop(");

            Assert.That(body, Does.Contain("UnitStatusMath.CanReceivePoison("));
            Assert.That(body, Does.Contain("UnitStatusMath.CanReceiveCut("));
            Assert.That(body, Does.Contain("UnitStatusMath.CanReceiveStun("));
        }

        /// <summary>
        /// The electrical arm is the only producer of <c>stun</c> that fires in this build's data, so it
        /// must exist and must raise rather than assign.
        /// </summary>
        [Test]
        public void Producer_TheElectricalArmRaisesTheRobotStun()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProducerPath), "private static void ApplyElectricalStun(");

            Assert.That(body, Does.Contain("UnitStatusMath.CanReceiveElectricalStun("));
            Assert.That(body, Does.Contain("receiver.RaiseStun(UnitStatusMath.RobotStunFrames)"),
                "the electrical arm must RAISE the counter, not assign it");
        }

        // ── The tick ──────────────────────────────────────────────────────────

        /// <summary>
        /// The counters must be advanced from the unit's own step, immediately after the effect set —
        /// AS3's order in <c>Unit.step</c> (<c>:3144-3206</c>). A tick wired only into one driver would
        /// run on the wrong clock for half the population; wiring it into neither is what the port did
        /// before, and it read as "the wound heals itself".
        /// </summary>
        [Test]
        public void Tick_RunsOnTheSharedStepBodyAfterTheEffectSet()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "internal void RunPreMoveLifecyclePasses(");

            int effects = body.IndexOf("TickEffects();", System.StringComparison.Ordinal);
            int status = body.IndexOf("TickStatus();", System.StringComparison.Ordinal);

            Assert.That(effects, Is.GreaterThanOrEqualTo(0), "TickEffects left the shared step body");
            Assert.That(status, Is.GreaterThanOrEqualTo(0), "the wound tick is not called at all");
            Assert.That(effects, Is.LessThan(status),
                "the wound tick must run AFTER the effect set, which is the oracle's order");
        }

        /// <summary>
        /// Both wound arms must go through the damage authority. Writing HP directly would drop
        /// vulnerability, armour, the floating number and the death check — the same defect
        /// <c>EffectPayloads.ApplyDamage</c> documents for a burn.
        /// </summary>
        [Test]
        public void Tick_BothWoundsGoThroughTheDamageAuthority()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "public void TickStatus()");

            Assert.That(body, Does.Contain("ReportEffectDamage(result.BleedDamage, DamageType.Bleed)"));
            Assert.That(body, Does.Contain("ReportEffectDamage(result.PoisonDamage, DamageType.Poison)"));
        }

        /// <summary>
        /// The stun counter must be cleared on death (<c>Unit.as:4373</c>), or a corpse keeps emitting
        /// sparks and its AI keeps being locked.
        /// </summary>
        [Test]
        public void Tick_DeathClearsTheCounters()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "protected virtual void OnDeath()");

            Assert.That(body, Does.Contain("ClearStatus();"));
        }

        // ── The water arm ─────────────────────────────────────────────────────

        /// <summary>
        /// The hazard's two halves must come from the unit's <b>own</b> body and its <b>own</b> room.
        /// Reading the player's submersion from a global, or the hazard from the current land, would
        /// drown a peer standing on dry ground because somebody else is swimming.
        ///
        /// <para><b>The room read is pinned as the whole ternary, not as the field name.</b>
        /// <c>"environment.waterDamage"</c> is a <i>prefix</i> of
        /// <c>"environment.waterDamageType"</c>, so a <c>Does.Contain</c> on the short form is
        /// satisfied by the damage-type read alone — which is exactly how a mutant that replaced the
        /// whole expression with <c>0f</c> survived this assertion on the first run.</para>
        /// </summary>
        [Test]
        public void Water_TheTickReadsThisUnitsSubmersionAndThisUnitsRoom()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "public void TickStatus()");

            Assert.That(body, Does.Contain("RoomInstance room = Room;"),
                "the hazard must come from this unit's room, not from a global");
            Assert.That(body, Does.Contain("bool inWater = IsInWater;"),
                "submersion must be this body's own physics answer");
            Assert.That(body, Does.Contain("? environment.waterDamage : 0f"),
                "the room's wdam is not read at all");
            Assert.That(body, Does.Contain("InWater = inWater,"), "the submersion is not passed to the tick");
            Assert.That(body, Does.Contain("WaterDamage = waterDamage,"), "the room's wdam is not passed to the tick");
        }

        /// <summary>
        /// The early-out is <c>IsIdle &amp;&amp; !WaterApplies(...)</c>. A bare <c>IsIdle</c> would make a
        /// player standing in lava with no wound read as idle — the exact shape of the original defect,
        /// where <c>wdam</c> was parsed and read by nobody.
        /// </summary>
        [Test]
        public void Water_TheIdleFastPathDoesNotSwallowTheHazard()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "public void TickStatus()");

            int guard = body.IndexOf("_status.IsIdle", System.StringComparison.Ordinal);
            Assert.That(guard, Is.GreaterThanOrEqualTo(0), "the fast path is gone — say so deliberately, not by accident");

            int water = body.IndexOf("UnitStatusMath.WaterApplies(inWater, waterDamage)", guard,
                System.StringComparison.Ordinal);
            Assert.That(water, Is.GreaterThan(guard),
                "the fast path must also ask whether the hazard applies, or lava does nothing to an unwounded unit");

            int coolDown = body.IndexOf("UnitStatusMath.CoolDown(", System.StringComparison.Ordinal);
            Assert.That(coolDown, Is.GreaterThan(water),
                "the early-out must still run the countdown down — AS3 decrements t_hp outside the gate, " +
                "and freezing it makes the next wound wait out a stale remainder");
        }

        /// <summary>
        /// The hazard must be applied through the damage authority, with the room's own damage type.
        /// Writing HP directly would drop vulnerability, armour, the floating number and the death
        /// check; hard-coding the type would make a <c>wtipdam="19"</c> room hurt like venom.
        /// </summary>
        [Test]
        public void Water_TheHazardGoesThroughTheDamageAuthorityWithTheRoomsType()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "public void TickStatus()");

            Assert.That(body, Does.Contain("ReportEffectDamage(result.WaterDamage,"),
                "the water arm no longer goes through the damage authority");
            Assert.That(body, Does.Contain("UnitStatusMath.WaterDamageType(environment.waterDamageType)"),
                "the damage type must be the room's loc.wtipdam, converted in one named place");
        }

        /// <summary>
        /// AS3's order inside the block is cut, poison, poison-emitter, water (<c>:3166-3187</c>). The
        /// order is observable when an earlier arm kills, so it is pinned rather than left to review.
        /// </summary>
        [Test]
        public void Water_TheArmRunsAfterTheWoundsAndBeforeTheStunSpark()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitControllerPath), "public void TickStatus()");

            int bleed = body.IndexOf("ReportEffectDamage(result.BleedDamage", System.StringComparison.Ordinal);
            int poison = body.IndexOf("ReportEffectDamage(result.PoisonDamage", System.StringComparison.Ordinal);
            int water = body.IndexOf("ReportEffectDamage(result.WaterDamage", System.StringComparison.Ordinal);
            int stun = body.IndexOf("if (result.StunTick)", System.StringComparison.Ordinal);

            Assert.That(bleed, Is.GreaterThanOrEqualTo(0));
            Assert.That(poison, Is.GreaterThan(bleed), "the oracle damages cut before poison");
            Assert.That(water, Is.GreaterThan(poison), "the water arm is the third of the three");
            Assert.That(stun, Is.GreaterThan(water), "the stun spark is emitted after all three arms");
        }

        /// <summary>
        /// The room's <c>wtipdam</c> default must stay <b>7</b> (<c>D_VENOM</c>), and the field must be
        /// initialised from the named constant rather than a repeated literal — otherwise the two can
        /// drift and the "why venom?" note in <c>UnitStatusMath.WaterDamageType</c> stops being true.
        ///
        /// <para>This lives here rather than in the pure fixture because <c>RoomEnvironment</c> is a
        /// <c>PFE.View</c> type and the pure fixture is compiled without that assembly.</para>
        /// </summary>
        [Test]
        public void Water_TheRoomDefaultTypeIsTheVenomSlot()
        {
            string source = SourceLint.ReadStripped("Systems/Map/RoomEnvironment.cs");

            Assert.That(source, Does.Contain("public const int DefaultWaterDamageType = 7;"),
                "the oracle's default (Location.as:163) is 7 — D_VENOM");
            Assert.That(source, Does.Contain("public int waterDamageType = DefaultWaterDamageType;"),
                "the field must initialise from the constant, not repeat the literal");
        }

        /// <summary>
        /// The hazard's damage value must reach the room from the AS3 option, or the tick reads a zero
        /// in every room and the arm silently does nothing — the exact state this task closed.
        ///
        /// <para><b>Read with strings kept.</b> The two option names ARE string literals
        /// (<c>"wdam"</c>, <c>"wtipdam"</c>), and <see cref="SourceLint.ReadStripped"/> blanks them, so
        /// a stripped read would make these assertions pass against any file at all. The names are
        /// pinned here on purpose: a rename of the AS3 attribute is the failure mode.</para>
        /// </summary>
        [Test]
        public void Water_TheConverterStillParsesBothOptions()
        {
            string source = SourceLint.StripCommentsKeepStrings(
                System.IO.File.ReadAllText(System.IO.Path.Combine(
                    SourceLint.ProjectRoot(), "Assets/_PFE/Systems/Map/DataMigration/AS3ToUnityConverter.cs")));

            string body = SourceLint.MethodBody(source, "private RoomEnvironmentData ParseEnvironment(");

            Assert.That(body, Does.Contain("\"wdam\""), "wdam is no longer parsed");
            Assert.That(body, Does.Contain("\"wtipdam\""), "wtipdam is no longer parsed");
            Assert.That(body, Does.Contain("env.waterDamage = wd"));
            Assert.That(body, Does.Contain("env.waterDamageType = wtd"));
        }

        // ── The stun draw ─────────────────────────────────────────────────────

        /// <summary>
        /// The stun branch's <c>Math.random() &lt; param1 / maxhp</c> belongs to the caller, and the
        /// caller must also report <c>sost == 1</c> separately — the oracle consumes the draw before it
        /// tests liveness.
        /// </summary>
        [Test]
        public void DamageSystem_TakesTheStunDrawAndReportsLiveness()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DamageSystemPath), "private void ApplyOnHitEffects(");

            Assert.That(body, Does.Contain("stunRollPassed: stunRolled"),
                "the stun roll is not passed to the producer, so the branch can never fire");
            Assert.That(body, Does.Contain("targetIsAlive: target.IsAlive"),
                "`sost == 1` is not reported, so a corpse can be stunned");
            Assert.That(body, Does.Contain("robotStunRolled: robotStunRolled"),
                "the electrical stun roll is not passed, so an EMP can never knock out a robot");
            Assert.That(body, Does.Contain("rng.NextFloat()"),
                "the stun draw must come from the shared RNG stream");
        }

        /// <summary>
        /// The three rolls must be taken in the oracle's order: electrical stun (<c>:3751</c>), then
        /// contusion (<c>:3763</c>), then <c>dopCh</c> (<c>:3771</c>). A different order consumes the
        /// same number of draws in a different sequence, which desynchronises every later hit in the
        /// tick — the failure mode the file's own remarks describe.
        /// </summary>
        [Test]
        public void DamageSystem_TakesTheThreeRollsInTheOracleOrder()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DamageSystemPath), "private void ApplyOnHitEffects(");

            int electrical = body.IndexOf("robotStunRolled = rng.NextFloat()", System.StringComparison.Ordinal);
            int contusion = body.IndexOf("contusionRolled = rng.NextFloat()", System.StringComparison.Ordinal);
            int dop = body.IndexOf("dopChancePassed = ", System.StringComparison.Ordinal);

            Assert.That(electrical, Is.GreaterThanOrEqualTo(0), "the electrical roll is gone");
            Assert.That(contusion, Is.GreaterThan(electrical), "contusion must come after the electrical roll");
            Assert.That(dop, Is.GreaterThan(contusion), "dopCh must be drawn last of the three");
        }

        // ── The HUD strip ─────────────────────────────────────────────────────

        /// <summary>
        /// <c>GUI.setEffects</c> reads <c>gg.cut</c> and <c>gg.poison</c> for its first two slots
        /// (<c>GUI.as:1174-1189</c>). The view passed literal zeroes until the counters existed.
        /// </summary>
        [Test]
        public void Strip_FeedsTheRealCounters()
        {
            string source = SourceLint.ReadStripped(StripViewPath);

            Assert.That(source, Does.Contain("StatusEffectStripRules.Build(_viewModel.Cut, _viewModel.Poison"),
                "the effect strip is back to drawing no wound slot");
        }

        // ── The clinic ────────────────────────────────────────────────────────

        /// <summary>
        /// <c>PipPageMed.itemClick</c>'s wound and poison arms heal and then charge, and the arm
        /// <b>returns</b> — the rad arm's fall-through bug, reproduced for a different target if this
        /// one is allowed to fall through to the organ tail.
        /// </summary>
        [Test]
        public void Clinic_TheWoundArmHealsChargesAndReturns()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MedSourcePath), "public bool TryApply(in PipMedPlan plan)");

            int arm = body.IndexOf("PipMedTarget.Cut", System.StringComparison.Ordinal);
            Assert.That(arm, Is.GreaterThanOrEqualTo(0), "the Cut/Poison arm is gone");

            int next = body.IndexOf("PipMedTarget.Hp", arm, System.StringComparison.Ordinal);
            Assert.That(next, Is.GreaterThan(arm), "the arm no longer sits before the HP arm");

            string woundArm = body.Substring(arm, next - arm);

            Assert.That(woundArm, Does.Contain("HealWound("), "the arm heals nothing");
            Assert.That(woundArm, Does.Contain("TryCharge("), "the arm charges nothing");
            Assert.That(woundArm, Does.Contain("return true;"), "the arm falls through to the organ tail");

            int charge = woundArm.IndexOf("TryCharge(", System.StringComparison.Ordinal);
            int heal = woundArm.IndexOf("HealWound(", System.StringComparison.Ordinal);
            Assert.That(charge, Is.LessThan(heal),
                "a refused charge must not heal — the oracle charges before it applies");
        }

        // ── The bandage ───────────────────────────────────────────────────────

        /// <summary>
        /// <c>Invent.as:423-429</c> — <c>@hpoison</c> then <c>@hcut</c>, in that order, both raw (not
        /// scaled by <c>healMult</c>).
        /// </summary>
        [Test]
        public void Inventory_ThePotionCuresBothWounds()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(InventoryPath), "private bool UsePotion(");

            int poison = body.IndexOf("UnitStatusKind.Poison, hpoison", System.StringComparison.Ordinal);
            int cut = body.IndexOf("UnitStatusKind.Cut, hcut", System.StringComparison.Ordinal);

            Assert.That(poison, Is.GreaterThanOrEqualTo(0), "@hpoison is no longer applied");
            Assert.That(cut, Is.GreaterThanOrEqualTo(0), "@hcut is no longer applied");
            Assert.That(poison, Is.LessThan(cut), "the oracle heals poison before cut");
        }

        // ── The timed half of a potion ────────────────────────────────────────

        /// <summary>
        /// <c>Invent.as:408-409</c> — <c>gg.heal(hhp, 0, false)</c> then <c>gg.heal(hhplong, 1, false)</c>.
        /// The second call is <b>not</b> a heal: it is <c>this.healhp += param1</c>
        /// (<c>UnitPlayer.as:3169</c>), a bank the player drains at <c>healMult / 5 * metaMult</c> per
        /// frame. The port summed both into one <c>Heal()</c>, which paid a whole potion out in a single
        /// frame and threw away whatever did not fit under the health ceiling.
        ///
        /// <para><b>Why a lint and not a behavioural test.</b> Reaching <c>UsePotion</c> needs a
        /// <c>PlayerInventory</c>, a <c>CharacterStats</c> and a <c>UnitController</c> — a component graph
        /// that throws <c>SecurityException</c> outside the editor, which is the same reason every other
        /// fixture in this class reads source. The arithmetic itself is pinned behaviourally in
        /// <c>HealOverTimeRulesTests</c>; this test guards the <i>wire</i> between the two.</para>
        /// </summary>
        [Test]
        public void Inventory_TheLongHalfOfAPotionIsBankedNotPaid()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(InventoryPath), "private bool UsePotion(");

            Assert.That(body, Does.Contain("healHp += hhplong"),
                "@hhplong is no longer banked — the timed half of every potion is gone again");
            Assert.That(body, Does.Not.Contain("Heal(hhp + hhplong)"),
                "@hhplong is being summed into the instant heal again, which is the defect this pins");
            Assert.That(body, Does.Contain("Heal(hhp)"),
                "@hhp is no longer paid out at once");

            // `heal(hhp, 0)` is called before `heal(hhplong, 1)` in the oracle. The order is not
            // cosmetic: banking first and paying second would still heal the same total, but it would
            // make the instant half subject to a bank that is emptied this same frame.
            int paid = body.IndexOf("Heal(hhp)", System.StringComparison.Ordinal);
            int banked = body.IndexOf("healHp += hhplong", System.StringComparison.Ordinal);
            Assert.That(paid, Is.LessThan(banked), "the oracle pays the instant half before it banks");
        }

        /// <summary>
        /// <c>UnitPlayer.as:953-990</c> — <c>actions()</c> runs the banked pool, then the implant's
        /// regeneration, then the Alicorn Armor, and the third is an <c>if</c> rather than an
        /// <c>else</c>. All three write <c>hp</c> in the same frame.
        ///
        /// <para><b>The early return this pins against.</b> The Alicorn branch used to come first and
        /// <c>return</c>, so an alicorn-form player got neither the implant's regeneration nor — once
        /// the bank existed — the timed half of any potion they drank. A future reordering that puts the
        /// <c>return</c> back would be invisible in a playtest until someone drank a potion in alicorn
        /// form.</para>
        /// </summary>
        [Test]
        public void Stats_TheTickDrainsTheBankBeforeItRegenerates()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(CharacterStatsPath), "public void TickHealthRegen(");

            int bank = body.IndexOf("HealOverTimeRules.Step(", System.StringComparison.Ordinal);
            int regen = body.IndexOf("HealthRegenRules.Step(", System.StringComparison.Ordinal);
            int alicorn = body.IndexOf("AlicornArmorRules.RegenStep(", System.StringComparison.Ordinal);

            Assert.That(bank, Is.GreaterThanOrEqualTo(0),
                "TickHealthRegen no longer drains the potion bank");
            Assert.That(regen, Is.GreaterThanOrEqualTo(0),
                "TickHealthRegen no longer runs the implant's regeneration");
            Assert.That(alicorn, Is.GreaterThanOrEqualTo(0),
                "TickHealthRegen no longer runs the Alicorn regeneration");

            Assert.That(bank, Is.LessThan(regen), "the bank must drain before regen, as in actions()");
            Assert.That(regen, Is.LessThan(alicorn), "the Alicorn block is last in actions()");

            // The bank's own two writes: the pool goes back, the health goes through Heal() so the
            // radiation ceiling (`maxhp - rad`) applies exactly as the oracle's inline clamp does.
            Assert.That(body, Does.Contain("healHp = step.Pool"), "the drained bank is never written back");
            Assert.That(body, Does.Contain("unit.Heal(step.Heal)"),
                "the banked health is never applied to the unit");

            // Every `return;` must sit BEFORE the bank drains, and the Alicorn gate must sit after it.
            //
            // This is what closes the early-exit hole rather than merely reordering it: an
            // `if (IsAlicornForm) return;` placed at the top of the method would leave the three calls
            // in the right ORDER and still skip two of them — the exact historical bug, reintroduced in
            // a shape the index comparison above cannot see. `actions()` has no returns at all; the ones
            // here are the port's stand-ins for "no unit" and "a corpse never ticks".
            int at = 0;
            while ((at = body.IndexOf("return;", at, System.StringComparison.Ordinal)) >= 0)
            {
                Assert.That(at, Is.LessThan(bank),
                    "a return after the bank drains skips regeneration and the Alicorn block — " +
                    "anything below it is a block of actions() that silently stops running");
                at += "return;".Length;
            }

            int alicornGate = body.IndexOf("IsAlicornForm", System.StringComparison.Ordinal);
            Assert.That(alicornGate, Is.GreaterThan(bank),
                "the Alicorn gate is above the bank drain — it can short-circuit the potion's timed half " +
                "and the implant's regeneration, which is the defect this test was written for");
        }

        // ── The auto-selectors and the ghost bar ─────────────────────────────

        /// <summary>
        /// <c>Invent.as:433</c> — <c>pers.heal(pot.@horgan, norgan)</c>. The singular <c>@horgan</c>
        /// takes the <b>caller's</b> organ index; only the plural <c>@horgans</c> is hard-coded to 4
        /// (<c>:437</c>). Passing 4 for both — what the port used to do — turns every
        /// <c>firstaid</c>/<c>doctor</c>/<c>surgeon</c> into a full-body kit and makes <c>getMed</c>'s
        /// selection pointless, because the organ it chose is not the organ that gets healed.
        /// </summary>
        [Test]
        public void Inventory_TheOrganStimHealsTheNamedOrgan()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(InventoryPath), "private bool UsePotion(");

            Assert.That(body, Does.Contain("HealOrgan(horgan, organIndex)"),
                "@horgan no longer honours the caller's organ index");
            Assert.That(body, Does.Not.Contain("HealOrgan(horgan, 4)"),
                "@horgan is healed as all-organs again — getMed's choice is discarded");
            Assert.That(body, Does.Contain("HealOrgan(horgans, 4)"),
                "@horgans must stay all-organs; it is the one that IS hard-coded in the oracle");
        }

        /// <summary>
        /// <c>Pers.as:1846-1860</c> — <c>heal(amount, 0)</c> means "the most damaged organ", with the
        /// legs-first, then head, then torso ladder and its strict comparisons (so ties fall to the
        /// torso). Every <c>usePotion</c> call that names no organ passes 0, so without this arm a
        /// stimpak heals nothing at all — the port's previous answer was to heal all three, which is
        /// the opposite error.
        /// </summary>
        [Test]
        public void Stats_TheOrganLadderTreatsZeroAsMostWounded()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(CharacterStatsPath), "public void HealOrgan(");

            Assert.That(body, Does.Contain("organType == 0"),
                "HealOrgan no longer resolves 0 to a specific organ");

            // The ladder's three comparisons, in the oracle's order. `legsHp < headHp && legsHp <
            // torsHp` first, then `headHp < torsHp`, else the torso — a reordering changes which organ
            // wins a tie, which is exactly the kind of edit that looks like a cleanup.
            int legs = body.IndexOf("legsHp < headHp", System.StringComparison.Ordinal);
            int head = body.IndexOf("headHp < torsHp", System.StringComparison.Ordinal);

            Assert.That(legs, Is.GreaterThanOrEqualTo(0), "the legs comparison is gone");
            Assert.That(head, Is.GreaterThanOrEqualTo(0), "the head comparison is gone");
            Assert.That(legs, Is.LessThan(head), "the organ ladder is out of the oracle's order");
        }

        /// <summary>
        /// The pending-heal ghost — AS3 <c>vis.hpBar.healhp</c> (<c>GUI.as:940</c>). Three parts have to
        /// agree or the segment is invisible, and none of them can be observed offline: the ViewModel
        /// must compute the fraction from <c>healHp</c>, the view must subscribe to it, and the runtime
        /// HUD builder must actually create and hand over the image.
        ///
        /// <para><b>Why a lint.</b> This is the same shape as every other fixture in this class: the
        /// behaviour needs a canvas, a player and a frame loop. A missing subscription would present as
        /// "the ghost bar just never appears", which no assertion in this project could catch and which
        /// reads like a styling choice rather than a bug.</para>
        /// </summary>
        [Test]
        public void Hud_ThePendingHealReachesAGhostSegment()
        {
            string viewModel = SourceLint.ReadStripped(HudViewModelPath);
            Assert.That(viewModel, Does.Contain("characterStats.healHp"),
                "the ViewModel no longer reads the potion bank, so the ghost would always be empty");

            string view = SourceLint.ReadStripped(HealthBarViewPath);

            // `.Subscribe(` is part of the needle, not just the property name: the guarded `if` above
            // the subscription mentions `PendingHealPercent` too, so a name-only assertion passes on a
            // view that never subscribes — which is exactly the mutant this line was written after
            // surviving.
            Assert.That(view, Does.Contain("PendingHealPercent.Subscribe("),
                "HealthBarView no longer subscribes to the ghost's fraction");

            string paint = SourceLint.MethodBody(view, "private void ApplyPendingHeal(");
            Assert.That(paint, Does.Contain("anchorMax"),
                "the ghost is no longer driven by anchors — a sprite-less Filled image ignores fillAmount");

            string builder = SourceLint.ReadStripped(HudBootstrapperPath);
            Assert.That(builder, Does.Contain("SetPendingHealImage("),
                "the HUD builder no longer hands the ghost image to the view");

            // The ghost must be created BEFORE the fill so the fill draws over it; otherwise the ghost
            // covers the paid health and the bar reads as "you already have all of it".
            //
            // Pinned through the local variable declarations, not through the images' names: the names
            // are string literals and ReadStripped blanks them, so a `Does.Contain("Pending Heal")`
            // would fail on correct code (and, worse, pass on a comment).
            int ghost = builder.IndexOf("var ghost = CreateImage(", System.StringComparison.Ordinal);
            int fill = builder.IndexOf("var fill = CreateImage(", System.StringComparison.Ordinal);

            Assert.That(ghost, Is.GreaterThanOrEqualTo(0), "the ghost image is gone from the builder");
            Assert.That(fill, Is.GreaterThanOrEqualTo(0), "the fill image is gone from the builder");
            Assert.That(ghost, Is.LessThan(fill),
                "the ghost is created after the fill, so it draws on top of the paid health");
        }

        // ── The AI lock ───────────────────────────────────────────────────────

        /// <summary>
        /// AS3's <c>if(stun) { aiState = 0; aiTCh = 3; walk = 0; }</c> opens every archetype's
        /// <c>control()</c>. The port has two shared entries into the AI — the base tick and the NPC
        /// tick — and both need it, because the NPC brain replaces the state machine and never calls
        /// <c>base.SimTick</c>.
        /// </summary>
        [Test]
        public void Brains_TheStunLockIsOnBothAiEntryPoints()
        {
            Assert.That(SourceLint.ReadStripped(EnemyBrainPath), Does.Contain("_controller.IsStunned"),
                "the base brain no longer honours a stun");
            Assert.That(SourceLint.ReadStripped(NpcBrainPath), Does.Contain("_controller.IsStunned"),
                "the NPC brain no longer honours a stun — it does not call base.SimTick");
        }
    }
}
