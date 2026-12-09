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
