using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Sim.Units;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// Pure tests for the flyer family's collision feedback and construction-time tuning — AS3
    /// <c>turnX</c>/<c>turnY</c> (<c>Unit.as:2064-2082</c>, <c>:2404-2467</c>,
    /// <c>UnitBloat.as:265-275</c>, <c>UnitBat.as:229-248</c>) and the constructor jitter
    /// (<c>UnitBloat.as:64</c>, <c>UnitBat.as:44</c>).
    ///
    /// <para><b>Why these are pure.</b> The reversal arithmetic used to be reachable only through a
    /// <c>MonoBehaviour</c> tick that also called <c>UnityEngine.Random</c> and constructed
    /// GameObjects, neither of which runs in the offline harness. The arithmetic lives in
    /// <see cref="FlyerControlMath"/> and the modules' wiring is exercised through a plain fake host
    /// — so "a bat bounces off the ceiling and roosts" is an assertion instead of a claim. The bat
    /// fixture deliberately drives states that add no thrust: the thrust path draws
    /// <c>Random.value</c>, which is an ECall and cannot run here.</para>
    /// </summary>
    public class FlyerControlMathTests
    {
        // ── Bloat: UnitBloat.as:265-275 ──────────────────────────────────────────────────────────

        [Test]
        public void Bloat_LeftWallHit_TurnsTheDriftRight_AndFacesTheWallTurn()
        {
            FlyerTurnResponse turn = FlyerControlMath.BloatTurn(
                turnX: 1, turnY: 0, aiDx: -0.7f, aiDy: 0.7f);

            Assert.AreEqual(1, turn.Facing, "`storona = turnX`");
            Assert.AreEqual(0.7f, turn.DirX, 1e-6f, "`aiDx = Math.abs(aiDx) * turnX`");
            Assert.AreEqual(0.7f, turn.DirY, 1e-6f, "a wall hit never touches aiDy");
            Assert.IsFalse(turn.ClearVelocity);
            Assert.IsFalse(turn.Roost);
        }

        [Test]
        public void Bloat_RightWallHit_TurnsTheDriftLeft()
        {
            FlyerTurnResponse turn = FlyerControlMath.BloatTurn(
                turnX: -1, turnY: 0, aiDx: 0.7f, aiDy: -0.7f);

            Assert.AreEqual(-1, turn.Facing);
            Assert.AreEqual(-0.7f, turn.DirX, 1e-6f);
            Assert.AreEqual(-0.7f, turn.DirY, 1e-6f);
        }

        [Test]
        public void Bloat_FloorAndCeiling_ReverseTheVerticalComponentInAs3Space()
        {
            // Floor: AS3 turnY = -1, so aiDy (down-positive) becomes negative = upward.
            FlyerTurnResponse floor = FlyerControlMath.BloatTurn(
                turnX: 0, turnY: -1, aiDx: 0.7f, aiDy: 0.7f);

            Assert.AreEqual(-0.7f, floor.DirY, 1e-6f);
            Assert.AreEqual(0.7f, floor.DirX, 1e-6f);
            Assert.AreEqual(0, floor.Facing, "a vertical hit does not turn the sprite");

            // Ceiling: turnY = 1, aiDy becomes positive = downward.
            FlyerTurnResponse ceiling = FlyerControlMath.BloatTurn(
                turnX: 0, turnY: 1, aiDx: -0.7f, aiDy: -0.7f);

            Assert.AreEqual(0.7f, ceiling.DirY, 1e-6f);
            Assert.AreEqual(-0.7f, ceiling.DirX, 1e-6f);
        }

        [Test]
        public void Bloat_NoContact_LeavesTheVectorAlone()
        {
            FlyerTurnResponse turn = FlyerControlMath.BloatTurn(
                turnX: 0, turnY: 0, aiDx: -0.7f, aiDy: 0.7f);

            Assert.AreEqual(0, turn.Facing);
            Assert.AreEqual(-0.7f, turn.DirX, 1e-6f);
            Assert.AreEqual(0.7f, turn.DirY, 1e-6f);
        }

        // ── Bat: UnitBat.as:229-248 ─────────────────────────────────────────────────────────────

        [Test]
        public void Bat_WanderingIntoTheCeiling_RoostsInsteadOfBouncing()
        {
            FlyerTurnResponse turn = FlyerControlMath.BatTurn(
                turnX: 0, turnY: 1, aiDx: 0.7f, aiDy: -0.7f, aiState: FlyerControlMath.BatWander);

            Assert.IsTrue(turn.Roost, "`turnY == 1 && aiState == 1` is the roost arm");
            Assert.IsTrue(turn.ClearVelocity, "`dx = aiDx = 0; dy = aiDy = 0`");
            Assert.AreEqual(0f, turn.DirX);
            Assert.AreEqual(0f, turn.DirY);
            Assert.AreEqual(0, turn.Facing);
        }

        [Test]
        public void Bat_NonWanderingCeilingHit_BouncesDownish()
        {
            // aiState 0 is not the roost arm: turnY = 1 makes the AS3 down-positive aiDy positive.
            FlyerTurnResponse turn = FlyerControlMath.BatTurn(
                turnX: 0, turnY: 1, aiDx: 0.3f, aiDy: -0.7f, aiState: FlyerControlMath.BatIdle);

            Assert.IsFalse(turn.Roost);
            Assert.IsFalse(turn.ClearVelocity);
            Assert.AreEqual(0.7f, turn.DirY, 1e-6f);
        }

        [Test]
        public void Bat_FloorHit_TurnsUpward()
        {
            FlyerTurnResponse turn = FlyerControlMath.BatTurn(
                turnX: 0, turnY: -1, aiDx: 0.3f, aiDy: 0.7f, aiState: FlyerControlMath.BatWander);

            Assert.IsFalse(turn.Roost, "only a ceiling hit roosts");
            Assert.AreEqual(-0.7f, turn.DirY, 1e-6f);
        }

        [Test]
        public void Bat_WallHit_TurnsTheSteeringAndTheFacing()
        {
            FlyerTurnResponse turn = FlyerControlMath.BatTurn(
                turnX: -1, turnY: 0, aiDx: 0.5f, aiDy: 0.2f, aiState: FlyerControlMath.BatChase);

            Assert.AreEqual(-1, turn.Facing);
            Assert.AreEqual(-0.5f, turn.DirX, 1e-6f);
            Assert.AreEqual(0.2f, turn.DirY, 1e-6f);
            Assert.IsFalse(turn.Roost);
        }

        // ── Module wiring: the latches are consumed and applied ─────────────────────────────────

        [Test]
        public void BloatModule_ConsumesTheLeftWallLatch_AndTurnsTheDrift()
        {
            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BloatDrift,
                SteerX = -0.7f,
                SteerY = 0.7f,
                PendingTurnX = 1,
            };

            var module = new BloatFlyerModule(host);
            ApplyTurnFeedback(module);

            Assert.AreEqual(0.7f, host.SteerX, 1e-6f, "aiDx = |aiDx| * turnX");
            Assert.AreEqual(0.7f, host.SteerY, 1e-6f);
            Assert.AreEqual(1, host.Facings[host.Facings.Count - 1], "storona = turnX");
            Assert.AreEqual(0, host.PendingTurnX);
        }

        [Test]
        public void BloatModule_ConsumesTheFloorLatch_AndTurnsTheDriftUp()
        {
            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BloatDrift,
                SteerX = 0.7f,
                SteerY = 0.7f,
                PendingTurnY = -1,
            };

            var module = new BloatFlyerModule(host);
            ApplyTurnFeedback(module);

            Assert.AreEqual(-0.7f, host.SteerY, 1e-6f, "floor is turnY = -1 in AS3's down-positive space");
            Assert.AreEqual(0.7f, host.SteerX, 1e-6f);
            Assert.AreEqual(0, host.Facings.Count, "a vertical hit does not turn the sprite");
            Assert.AreEqual(0, host.PendingTurnY);
        }

        [Test]
        public void BatModule_ConsumesTheCeilingLatch_AndGoesToBatIdle()
        {
            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BatWander,
                SteerX = 0.3f,
                SteerY = -0.7f,
                PendingTurnY = 1,
            };

            var module = new BatFlyerModule(host);
            ApplyTurnFeedback(module);

            Assert.AreEqual(FlyerControlMath.BatIdle, host.FamilyState, "aiState = 0 on the roost");
            Assert.AreEqual(0, module.Awareness, "aiSpok = 0 on the roost");
            Assert.AreEqual(1, host.ClearVelocityCalls);
            Assert.AreEqual(0f, host.SteerX);
            Assert.AreEqual(0f, host.SteerY);
            Assert.AreEqual(0, host.PendingTurnY, "the latch is consumed exactly once");
            Assert.AreEqual(0, host.Flies.Count, "the turn step adds no thrust of its own");
        }

        [Test]
        public void BatModule_ConsumesTheFloorLatch_AndReversesTheVerticalSteer()
        {
            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BatIdle,
                SteerX = 0.3f,
                SteerY = 0.7f,
                PendingTurnY = -1,
            };

            var module = new BatFlyerModule(host);
            ApplyTurnFeedback(module);

            Assert.AreEqual(-0.7f, host.SteerY, 1e-6f);
            Assert.AreEqual(0.3f, host.SteerX, 1e-6f);
            Assert.AreEqual(0, host.ClearVelocityCalls, "a floor bounce does not roost");
            Assert.AreEqual(0, host.PendingTurnY);
        }

        [Test]
        public void BatModule_ConsumesTheWallLatch_AndFacesIntoTheTurn()
        {
            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BatIdle,
                SteerX = 0.5f,
                SteerY = 0.2f,
                PendingTurnX = -1,
            };

            var module = new BatFlyerModule(host);
            ApplyTurnFeedback(module);

            Assert.AreEqual(-0.5f, host.SteerX, 1e-6f);
            Assert.AreEqual(-1, host.Facings[host.Facings.Count - 1]);
            Assert.AreEqual(0, host.PendingTurnX);
        }

        /// <summary>
        /// Runs the bat's turn step in isolation. <c>Tick</c> cannot be called offline: its attack
        /// step compares a <c>UnitController</c> reference against <c>null</c>, which invokes
        /// <c>UnityEngine.Object.operator==</c> — an ECall this harness refuses. The step itself is
        /// free of engine calls, so reflection keeps the assertion on the production code rather than
        /// on a re-implementation of it; <c>FlyerKindModuleWiringLintTests</c> pins the name and its
        /// position at the top of <c>Tick</c>.
        /// </summary>
        private static void ApplyTurnFeedback(object module)
        {
            MethodInfo method = module.GetType().GetMethod(
                "ApplyTurnFeedback", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, module.GetType().Name + ".ApplyTurnFeedback is the step under test");
            method.Invoke(module, null);
        }

        // ── Constructor jitter: UnitBloat.as:64 / UnitBat.as:44 ─────────────────────────────────

        [Test]
        public void BloatJitter_IsPlusMinusTenPercent()
        {
            Assert.AreEqual(4.5f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bloat, 5f, 0f), 1e-6f);
            Assert.AreEqual(5f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bloat, 5f, 0.5f), 1e-6f);
            Assert.AreEqual(5.5f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bloat, 5f, 0.999f), 4e-3f);
        }

        [Test]
        public void BatJitter_IsAdditivePlusMinusOne()
        {
            Assert.AreEqual(4f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bat, 5f, 0f), 1e-6f);
            Assert.AreEqual(5f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bat, 5f, 0.5f), 1e-6f);
            Assert.AreEqual(5.98f, FlyerControlMath.JitteredMaxSpeed(FlyerKind.Bat, 5f, 0.99f), 1e-5f);
        }

        [Test]
        public void RunSpeed_IsAuthoredOrTwiceTheJitteredWalk()
        {
            Assert.AreEqual(10f, FlyerControlMath.ResolveRunSpeed(0f, 5f), 1e-6f);
            Assert.AreEqual(9.6f, FlyerControlMath.ResolveRunSpeed(0f, 4.8f), 1e-6f);
            Assert.AreEqual(8f, FlyerControlMath.ResolveRunSpeed(8f, 4.8f), 1e-6f);
        }

        /// <summary>
        /// The tuning method's idempotency: the same definition may not re-jitter (which is what used
        /// to reset <c>_maxSpeed</c> while <c>_runSpeed</c> stayed jittered), a changed definition may.
        /// </summary>
        [Test]
        public void RejitterGuard_KeepsTheConstructorJitterAcrossRepeatTuning()
        {
            Assert.IsTrue(FlyerControlMath.ShouldRejitter(false, null, "bloat0"),
                "the first tuning call always jitters");
            Assert.IsFalse(FlyerControlMath.ShouldRejitter(true, "bloat0", "bloat0"),
                "Awake → Initialize → OnDefinitionAssigned must not reset the walk speed");
            Assert.IsTrue(FlyerControlMath.ShouldRejitter(true, "bloat0", "bloat1"),
                "a different body is a different constructor fact");
            Assert.IsTrue(FlyerControlMath.ShouldRejitter(true, "bloat0", null));
        }

        // ── Commit 4: emitter, bloat weapons/emit/gryz, stun, flying, music, hero gate ────────────

        [Test]
        public void Eant_ResolvesToEmitter_AndEmitsAntsFortyPixelsUp()
        {
            Assert.AreEqual(FlyerKind.Emitter, UnitArchetypeRules.FlyerKindFor("eant"),
                "UnitBloatEmitter.as:23-27 — eant is the ant nest, never a bloat");
            Assert.IsTrue(UnitArchetypeRules.IsAntEmitter("eant"));
            Assert.IsFalse(UnitArchetypeRules.IsAntEmitter("ebloat"));

            Assert.AreEqual(FlyerControlMath.EmitterAntEmitId, FlyerControlMath.EmitterEmitIdFor("eant"));
            Assert.AreEqual(FlyerControlMath.EmitterBloatEmitId, FlyerControlMath.EmitterEmitIdFor("ebloat"));
            Assert.AreEqual(0.40f, FlyerControlMath.EmitterChildYOffsetUnits("eant"), 1e-6f,
                "UnitBloatEmitter.as:78 — AS3 Y - 40 px is +0.40 Unity units (Y up)");
            Assert.AreEqual(0f, FlyerControlMath.EmitterChildYOffsetUnits("ebloat"), 1e-6f);
            Assert.AreEqual(0.40f, FlyerControlMath.EmitterAntSpawnOffsetUnits, 1e-6f);
        }

        [Test]
        public void BloatShootChance_ComesFromTheRow_AndHeroTierOneOverridesToPointThree()
        {
            Assert.AreEqual(0.1f, FlyerControlMath.BloatShootChanceFor(0.1f, heroTier: 0), 1e-6f);
            Assert.AreEqual(0.05f, FlyerControlMath.BloatShootChanceFor(0.05f, heroTier: 2), 1e-6f,
                "only hero tier 1 overrides shootCh");
            Assert.AreEqual(0.3f, FlyerControlMath.BloatShootChanceFor(0.1f, heroTier: 1), 1e-6f,
                "UnitBloat.as:118-121 — setHero(1) sets shootCh = 0.3");
        }

        [Test]
        public void BloatWeaponGate_RequiresActiveTargetNoShockStalkAndARealWeapon()
        {
            // Weaponed, stalking, no shock, roll under shootCh -> fires.
            Assert.IsTrue(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.05f, shootChance: 0.1f));
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.10f, shootChance: 0.1f), "isrnd is strict `<`");
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatCharge, active: true, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.01f, shootChance: 0.1f), "only aiState == 1 fires");
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: true, shockTicks: 5,
                hasRangedWeapon: true, roll: 0.01f, shootChance: 0.1f), "shok > 0 gates the arm");
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: false, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.01f, shootChance: 0.1f), "enemyAct gate");
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: false, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.01f, shootChance: 0.1f), "no celUnit");
            Assert.IsFalse(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: false, roll: 0.001f, shootChance: 1f),
                "weaponless bloats must never fire");
            Assert.IsTrue(FlyerControlMath.BloatShouldFire(
                FlyerControlMath.BloatStalk, active: true, hasTarget: true, shockTicks: 0,
                hasRangedWeapon: true, roll: 0.29f, shootChance: 0.3f),
                "hero tier 1 uses the 0.3 shootCh");
        }

        [Test]
        public void BloatContactGate_AlsoObeysActiveTargetAndShock()
        {
            Assert.IsTrue(FlyerControlMath.BloatCanAct(true, true, 0));
            Assert.IsFalse(FlyerControlMath.BloatCanAct(true, true, 1), "shok <= 0");
            Assert.IsFalse(FlyerControlMath.BloatCanAct(false, true, 0));
            Assert.IsFalse(FlyerControlMath.BloatCanAct(true, false, 0));
        }

        [Test]
        public void BloatDecision_UsesImportedAttackRangeAndCommitChance()
        {
            FlyerStep defaultRange = FlyerControlMath.BloatDecideWithTarget(
                distance: 500f, targetDeltaX: 500f, targetDeltaY: 0f, committed: true, timerRoll: 0);
            Assert.AreEqual(FlyerControlMath.BloatStalk, defaultRange.State,
                "attRasst defaults to 400 — 500 px does not commit");

            FlyerStep customRange = FlyerControlMath.BloatDecideWithTarget(
                distance: 500f, targetDeltaX: 500f, targetDeltaY: 0f, committed: true, timerRoll: 0,
                attackRange: 700f);
            Assert.AreEqual(FlyerControlMath.BloatCharge, customRange.State,
                "bloat6/bloat4/bloat7 author attr='700'");

            Assert.IsTrue(FlyerControlMath.BloatShouldCommit(399f, 400f, 0.39f, 0.4f));
            Assert.IsFalse(FlyerControlMath.BloatShouldCommit(400f, 400f, 0.39f, 0.4f), "strict <");
            Assert.IsFalse(FlyerControlMath.BloatShouldCommit(399f, 400f, 0.4f, 0.4f));
            Assert.IsTrue(FlyerControlMath.BloatShouldCommit(699f, 700f, 0.79f, 0.8f));
            Assert.IsTrue(FlyerControlMath.BloatShouldCommit(699f, 700f, 0.99f, 1f), "bloat6 attch='1'");
        }

        [Test]
        public void BulbBloat_AlwaysEmitsBloat0_TwoOrFourOnHero()
        {
            Assert.AreEqual("bloat0", FlyerControlMath.BloatBulbEmitUnitId,
                "UnitBloat.as:156 — emit() creates cid \"0\"");
            Assert.AreEqual(2, FlyerControlMath.BloatDeathEmitCount(isEmit: true, heroTier: 0));
            Assert.AreEqual(4, FlyerControlMath.BloatDeathEmitCount(isEmit: true, heroTier: 1),
                "UnitBloat.as:180-184 — hero adds two more");
            Assert.AreEqual(4, FlyerControlMath.BloatDeathEmitCount(isEmit: true, heroTier: 4));
            Assert.AreEqual(0, FlyerControlMath.BloatDeathEmitCount(isEmit: false, heroTier: 1),
                "only the bulb flag emits");
            Assert.AreEqual(4, FlyerControlMath.BloatCapParticleCount(0f));
            Assert.AreEqual(6, FlyerControlMath.BloatCapParticleCount(0.99f),
                "UnitBloat.as:162 — floor(random * 3 + 4) spans 4..6");
        }

        [Test]
        public void GryzLatch_LatchesOnContact_PullsToTargetCentre_AndReleases()
        {
            var latch = new FlyerControlMath.BloatGryzLatch();
            Assert.IsFalse(latch.Latch(contactLanded: false, gryzEnabled: true));
            Assert.IsFalse(latch.Latch(contactLanded: true, gryzEnabled: false),
                "a bloat without <un gryz> never latches");
            Assert.IsTrue(latch.Latch(contactLanded: true, gryzEnabled: true));

            bool pulling = latch.Step(
                hasTarget: true, targetAlive: true, levitated: false, knockedBack: false,
                selfFeetX: 100f, selfFeetY: 100f, selfHeightPx: 30f,
                targetFeetX: 150f, targetFeetY: 150f, targetHeightPx: 30f,
                out float vx, out float vy);
            Assert.IsTrue(pulling);
            Assert.AreEqual(50f, vx, 1e-5f, "dx = celUnit.X - X");
            Assert.AreEqual(50f, vy, 1e-5f,
                "dy = target centre - self centre in up-positive port space (UnitBloat.as:289)");

            // Target above: self feet 100, height 30 (centre 115); target feet 200, height 50 (centre 225).
            Assert.IsTrue(latch.Step(
                true, true, false, false,
                100f, 100f, 30f, 100f, 200f, 50f, out vx, out vy));
            Assert.AreEqual(0f, vx, 1e-5f);
            Assert.AreEqual(110f, vy, 1e-5f);

            // Exactly 100 px stays latched; past 100 px releases.
            Assert.IsTrue(latch.Step(true, true, false, false,
                100f, 100f, 30f, 200f, 100f, 30f, out _, out _), "10000 is not > 10000");
            Assert.IsFalse(latch.Step(true, true, false, false,
                100f, 100f, 30f, 201f, 100f, 30f, out _, out _),
                "distance squared > 10000 releases (UnitBloat.as:282)");
            Assert.IsFalse(latch.IsLatched);
        }

        [Test]
        public void GryzLatch_ReleasesOnKnockbackLevitationDeadAndMissingTarget()
        {
            var latch = new FlyerControlMath.BloatGryzLatch();
            latch.Latch(true, true);
            Assert.IsFalse(latch.Step(true, true, false, knockedBack: true,
                0f, 0f, 30f, 10f, 0f, 30f, out _, out _), "otbros releases isGryz (UnitBloat.as:145-152)");
            Assert.IsFalse(latch.IsLatched);

            latch.Latch(true, true);
            Assert.IsFalse(latch.Step(true, true, levitated: true, false,
                0f, 0f, 30f, 10f, 0f, 30f, out _, out _), "levit releases (UnitBloat.as:261-264)");
            Assert.IsFalse(latch.IsLatched);

            latch.Latch(true, true);
            Assert.IsFalse(latch.Step(hasTarget: true, targetAlive: false, false, false,
                0f, 0f, 30f, 10f, 0f, 30f, out _, out _));
            Assert.IsFalse(latch.IsLatched);

            latch.Latch(true, true);
            Assert.IsFalse(latch.Step(hasTarget: false, targetAlive: false, false, false,
                0f, 0f, 30f, 0f, 0f, 0f, out _, out _));
            Assert.IsFalse(latch.IsLatched);
        }

        [Test]
        public void StunGate_HaltsBloatBatPhoenix_ButNotTheEmitter()
        {
            Assert.IsTrue(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Bloat, stunned: true));
            Assert.IsTrue(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Bat, stunned: true));
            Assert.IsTrue(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Phoenix, stunned: true));
            Assert.IsFalse(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Emitter, stunned: true),
                "UnitBloatEmitter.as:111-146 has no if(stun) gate");
            Assert.IsFalse(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Bloat, stunned: false));

            Assert.IsFalse(FlyerControlMath.FlyerCadenceAdvances(frozen: false, stunHalts: true),
                "a stunned bloat does not decrement aiTCh");
            Assert.IsFalse(FlyerControlMath.FlyerCadenceAdvances(frozen: true, stunHalts: false));
            Assert.IsTrue(FlyerControlMath.FlyerCadenceAdvances(frozen: false, stunHalts: false));
            Assert.IsTrue(FlyerControlMath.FlyerCadenceAdvances(frozen: false, stunHalts: false) &&
                          FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Emitter, true) == false);
        }

        [Test]
        public void IsFlying_ReturnsFalseOnceDead_AndForNonFlyingKinds()
        {
            Assert.IsTrue(FlyerControlMath.IsFlying(alive: true, FlyerKind.Bloat));
            Assert.IsTrue(FlyerControlMath.IsFlying(alive: true, FlyerKind.Bat));
            Assert.IsFalse(FlyerControlMath.IsFlying(alive: false, FlyerKind.Bloat),
                "Unit.die() clears isFly (Unit.as:4326) — dead bloats fall");
            Assert.IsFalse(FlyerControlMath.IsFlying(alive: false, FlyerKind.Bat),
                "dead bloodwings fall instead of hovering");
            Assert.IsFalse(FlyerControlMath.IsFlying(alive: true, FlyerKind.Phoenix));
            Assert.IsFalse(FlyerControlMath.IsFlying(alive: true, FlyerKind.Emitter));
        }

        [Test]
        public void CombatMusicAwareness_FollowsFlyerStateTransitions_AndUsesAs3Priority()
        {
            EnemyAIState bloatIdle = FlyerControlMath.FlyerPortStateFor(FlyerKind.Bloat, FlyerControlMath.BloatDrift);
            EnemyAIState bloatStalk = FlyerControlMath.FlyerPortStateFor(FlyerKind.Bloat, FlyerControlMath.BloatStalk);
            EnemyAIState bloatCharge = FlyerControlMath.FlyerPortStateFor(FlyerKind.Bloat, FlyerControlMath.BloatCharge);
            Assert.AreEqual(EnemyAIState.Idle, bloatIdle);
            Assert.AreEqual(EnemyAIState.Alert, bloatStalk);
            Assert.AreEqual(EnemyAIState.CombatChase, bloatCharge);

            Assert.IsFalse(FlyerControlMath.IsFlyerCombatMusicAware(bloatIdle),
                "drift/unaware leaves the boss_2 claim released");
            Assert.IsTrue(FlyerControlMath.IsFlyerCombatMusicAware(bloatStalk),
                "Unit.setCel(player) starts combat music as soon as the bloat acquires a target");
            Assert.IsTrue(FlyerControlMath.IsFlyerCombatMusicAware(bloatCharge));
            Assert.IsFalse(FlyerControlMath.IsFlyerCombatMusicAware(
                FlyerControlMath.FlyerPortStateFor(FlyerKind.Bat, FlyerControlMath.BatWander)));
            Assert.IsTrue(FlyerControlMath.IsFlyerCombatMusicAware(
                FlyerControlMath.FlyerPortStateFor(FlyerKind.Bat, FlyerControlMath.BatPursue)));

            Assert.AreEqual(150, EnemyController.StandardCombatMusicPriority, "Unit.as:4717");
            Assert.AreEqual(10000, EnemyController.BossCombatMusicPriority);
            Assert.AreEqual(150, EnemyController.CombatMusicPriorityFor(boss: false));
            Assert.AreEqual(10000, EnemyController.CombatMusicPriorityFor(boss: true));
        }

        [Test]
        public void HitShock_MatchesStaggerMath_AndTinyHitsGrantNoStagger()
        {
            Assert.AreEqual(0, FlyerControlMath.FlyerHitShockTicks(18f, 100f, 0f),
                "raw below 4.5 -> no stagger (Unit.as:3705)");
            Assert.AreEqual(5, FlyerControlMath.FlyerHitShockTicks(19f, 100f, 0f));
            Assert.AreEqual(7, FlyerControlMath.FlyerHitShockTicks(14f, 50f, 0f));
            Assert.AreEqual(StaggerMath.MaxTicks,
                FlyerControlMath.FlyerHitShockTicks(100f, 100f, 1f));
            Assert.AreEqual(20, FlyerControlMath.RaiseHitShockTicks(20, 10),
                "raise only, never shorten (Unit.as:3709-3712)");
            Assert.AreEqual(20, FlyerControlMath.RaiseHitShockTicks(20, 20));
        }

        [Test]
        public void CanCarryHero_RefusesBloat0AndBloat10_AllowsBloat1To6()
        {
            Assert.IsFalse(UnitController.CanCarryHero(null));
            Assert.IsFalse(UnitController.CanCarryHero(DefWithHero(null)),
                "bloat0 allocates no <param hero> (mHero=false)");
            Assert.IsFalse(UnitController.CanCarryHero(DefWithHero(string.Empty)),
                "bloat10 allocates no <param hero> (mHero=false)");

            for (int i = 1; i <= 6; i++)
            {
                Assert.IsTrue(UnitController.CanCarryHero(DefWithHero("bloat")),
                    $"bloat{i} authors <param hero='bloat'> and must stay promotable");
            }
        }

        private static UnitDefinition DefWithHero(string heroType)
        {
            var def = (UnitDefinition)FormatterServices.GetUninitializedObject(typeof(UnitDefinition));
            def.heroType = heroType;
            return def;
        }

        // ── Commit 5: bat alarm/awareness/perception/dive/hero, phoenix fall/tame ────────────────

        [Test]
        public void BatAlarm_PromotesIdleBatToLastKnown_WithAwareness29_AndShouts250()
        {
            Assert.AreEqual(29, FlyerControlMath.BatAlarmAwareness, "UnitBat.as:110 — maxSpok - 1");
            Assert.AreEqual(250f, FlyerControlMath.BatAlarmRadiusPixels, "UnitBat.as:112 — budilo(250)");

            var host = new FakeHost { FamilyState = FlyerControlMath.BatWander };
            var module = new BatFlyerModule(host);

            module.OnAlarm(120f, 80f);

            Assert.AreEqual(29, module.Awareness, "aiSpok = maxSpok - 1");
            Assert.AreEqual(FlyerControlMath.BatMoveToLastKnown, host.FamilyState, "aiState = 2");
            Assert.AreEqual(new Vector2(120f, 80f), host.Blackboard.LastKnownTargetPosition);
            Assert.IsTrue(host.Blackboard.HasLastKnownTargetPosition);
            Assert.AreEqual(1, host.BudiloRadii.Count);
            Assert.AreEqual(250f, host.BudiloRadii[0], 1e-4f, "bat shouts in 250 px, not 500");
        }

        [Test]
        public void BatAlarm_IsIgnoredWhenAlreadyAware()
        {
            Assert.IsTrue(FlyerControlMath.BatCanBeAlarmed(FlyerControlMath.BatWander));
            Assert.IsFalse(FlyerControlMath.BatCanBeAlarmed(FlyerControlMath.BatMoveToLastKnown));

            var host = new FakeHost { FamilyState = FlyerControlMath.BatChase };
            var module = new BatFlyerModule(host);

            module.OnAlarm(10f, 20f);

            Assert.AreEqual(0, module.Awareness);
            Assert.AreEqual(FlyerControlMath.BatChase, host.FamilyState, "stays in state 3");
            Assert.AreEqual(0, host.BudiloRadii.Count);
            Assert.IsFalse(host.Blackboard.HasLastKnownTargetPosition);
        }

        [Test]
        public void BatAwareness_SkipsDuringDive_AndSteersTowardLastKnownInStateTwo()
        {
            Assert.IsFalse(FlyerControlMath.BatAwarenessRuns(FlyerControlMath.BatDive),
                "UnitBat.as:188 — the findCel block is gated on aiState < 6");
            Assert.IsTrue(FlyerControlMath.BatAwarenessRuns(FlyerControlMath.BatMoveToLastKnown));

            var diveHost = new FakeHost
            {
                FamilyState = FlyerControlMath.BatDive,
                SteerX = -0.5f,
                SteerY = 0.2f,
                LastDecisionDistance = 10f,
            };
            diveHost.Blackboard.HasLastKnownTargetPosition = true;
            diveHost.Blackboard.LastKnownTargetPosition = new Vector2(500f, 300f);
            diveHost.PositionPixels = new Vector2(100f, 100f);
            var diveModule = new BatFlyerModule(diveHost);

            InvokeAwareness(diveModule, 0);

            Assert.AreEqual(-0.5f, diveHost.SteerX, 1e-6f, "mid-dive steering is untouched");
            Assert.AreEqual(0.2f, diveHost.SteerY, 1e-6f);
            Assert.AreEqual(10f, diveHost.LastDecisionDistance, 1e-6f);
            Assert.AreEqual(FlyerControlMath.BatDive, diveHost.FamilyState);

            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BatMoveToLastKnown,
                PositionPixels = new Vector2(100f, 100f),
            };
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.LastKnownTargetPosition = new Vector2(400f, 300f);
            var module = new BatFlyerModule(host);

            InvokeAwareness(module, 0);

            float expectedDist = Mathf.Sqrt(300f * 300f + 200f * 200f);
            Assert.AreEqual(300f / expectedDist, host.SteerX, 1e-4f);
            Assert.AreEqual(-200f / expectedDist, host.SteerY, 1e-4f,
                "AS3 Y is down-positive: a target 200 px above is aiDy = -200");
            Assert.AreEqual(expectedDist, host.LastDecisionDistance, 1e-2f, "aiRasst");
            Assert.AreEqual(1, host.Facings[host.Facings.Count - 1], "facing follows aiDx");
        }

        [Test]
        public void BatIdle_ModulatesVisionToPointFour_AndEarToPointSix()
        {
            Assert.AreEqual(0.4f, FlyerControlMath.BatVisionScale(FlyerControlMath.BatIdle), 1e-6f);
            Assert.AreEqual(0.6f, FlyerControlMath.BatEarScale(FlyerControlMath.BatIdle), 1e-6f);
            Assert.AreEqual(1f, FlyerControlMath.BatVisionScale(FlyerControlMath.BatWander), 1e-6f);
            Assert.AreEqual(1f, FlyerControlMath.BatEarScale(FlyerControlMath.BatDive), 1e-6f);

            var idle = new EnemySensors
            {
                VisionRangePixels = 1000f,
                VisionPower = 1f,
                VisionMultiplier = 1f,
                LocationVisiMult = 1f,
                Ear = 1f,
                EarMultiplier = 1f,
                VisionScale = FlyerControlMath.BatVisionScale(FlyerControlMath.BatIdle),
                EarScale = FlyerControlMath.BatEarScale(FlyerControlMath.BatIdle),
            };
            var alert = new EnemySensors
            {
                VisionRangePixels = 1000f,
                VisionPower = 1f,
                VisionMultiplier = 1f,
                LocationVisiMult = 1f,
                Ear = 1f,
                EarMultiplier = 1f,
                VisionScale = FlyerControlMath.BatVisionScale(FlyerControlMath.BatWander),
                EarScale = FlyerControlMath.BatEarScale(FlyerControlMath.BatWander),
            };

            Assert.AreEqual(400f, idle.NeutralSightRangePixels, 1e-3f, "1000 px × 0.4 while idle");
            Assert.AreEqual(1000f, alert.NeutralSightRangePixels, 1e-3f, "restored to 1.0 once aware");
            Assert.AreEqual(NoiseMath.HearingRadius(100, 0.6f, 1f), idle.HearingRadiusPixels(100), 1e-3f);
            Assert.AreEqual(NoiseMath.HearingRadius(100, 1f, 1f), alert.HearingRadiusPixels(100), 1e-3f);
        }

        [Test]
        public void BatDive_ThrustHasZeroJitter_AndHeroTierOneRunSpeedIsTwoPointFiveWalk()
        {
            Vector2 dive = FlyerControlMath.BatThrust(
                FlyerControlMath.BatDive, steerX: 0.5f, steerY: 0.3f, accel: 2f,
                jitterX: 0.99f, jitterY: -0.99f);
            Assert.AreEqual(0.5f * 2f * 3f, dive.x, 1e-5f, "the dive ignores the jitter arguments");
            Assert.AreEqual(-(0.3f * 2f * 3f), dive.y, 1e-5f);

            var host = new FakeHost
            {
                FamilyState = FlyerControlMath.BatDive,
                SteerX = 0.5f,
                SteerY = 0.3f,
                Accel = 2f,
                DecisionTimer = 100,
                IsActive = false,
            };
            var module = new BatFlyerModule(host);

            module.Tick(1);

            Assert.AreEqual(1, host.Flies.Count);
            Assert.AreEqual(3f, host.Flies[0].x, 1e-4f, "aiDx * accel * 3, no Math.random jitter");
            Assert.AreEqual(-1.8f, host.Flies[0].y, 1e-4f);

            Assert.AreEqual(2.5f, FlyerControlMath.BatHeroRunSpeedFactor, 1e-6f, "UnitBat.as:58");
            Assert.AreEqual(12.5f, FlyerControlMath.BatHeroRunSpeed(5f), 1e-5f, "maxSpeed * 2.5");
            Assert.AreEqual(1.2f, FlyerControlMath.BatHeroVisualScale, 1e-6f, "UnitBat.as:57");
        }

        [Test]
        public void DeadBat_AnimStateIsAlwaysDie_EvenWhenGrounded()
        {
            Assert.AreEqual("die", FlyerControlMath.DeadFlyerAnimState(FlyerKind.Bat, grounded: true),
                "bloodwing has no fall row (UnitBat.as:74-81)");
            Assert.AreEqual("die", FlyerControlMath.DeadFlyerAnimState(FlyerKind.Bat, grounded: false));
            Assert.AreEqual("fall", FlyerControlMath.DeadFlyerAnimState(FlyerKind.Bloat, grounded: true));
            Assert.AreEqual("die", FlyerControlMath.DeadFlyerAnimState(FlyerKind.Bloat, grounded: false));
        }

        [Test]
        public void HeroTintMultipliers_MapTheFourAs3HeroTransforms()
        {
            Assert.AreEqual(new Vector3(1f, 0.8f, 0.8f), FlyerControlMath.HeroTintMultiplier(1));
            Assert.AreEqual(new Vector3(0.8f, 1f, 1f), FlyerControlMath.HeroTintMultiplier(2));
            Assert.AreEqual(new Vector3(1f, 0.8f, 1f), FlyerControlMath.HeroTintMultiplier(3));
            Assert.AreEqual(new Vector3(0.8f, 1f, 0.8f), FlyerControlMath.HeroTintMultiplier(4));
            Assert.AreEqual(Vector3.one, FlyerControlMath.HeroTintMultiplier(0));
        }

        [Test]
        public void Phoenix_FallDeathRule_AndTameFacing()
        {
            Assert.AreEqual(3, FlyerControlMath.PhoenixFallTicks);
            Assert.IsFalse(FlyerControlMath.PhoenixHasFallen(2, 0f));
            Assert.IsTrue(FlyerControlMath.PhoenixHasFallen(3, 0f), "t_fall >= 3");
            Assert.IsFalse(FlyerControlMath.PhoenixHasFallen(0, 1f), "|dx| == 1 is not > 1");
            Assert.IsTrue(FlyerControlMath.PhoenixHasFallen(0, 1.01f), "dx > 1");
            Assert.IsTrue(FlyerControlMath.PhoenixHasFallen(0, -1.01f), "dx < -1");

            Assert.AreEqual(-1, FlyerControlMath.PhoenixTameFacing(phoenixX: 200f, playerX: 100f),
                "storona = X > gg.X ? -1 : 1");
            Assert.AreEqual(1, FlyerControlMath.PhoenixTameFacing(phoenixX: 100f, playerX: 100f));
            Assert.AreEqual(1, FlyerControlMath.PhoenixTameFacing(phoenixX: 50f, playerX: 100f));

            Assert.IsFalse(FlyerControlMath.PhoenixSetNullDies(4), "UnitPhoenix.as:97 — tame >= 5 dies");
            Assert.IsTrue(FlyerControlMath.PhoenixSetNullDies(5));
            Assert.IsTrue(FlyerControlMath.PhoenixSetNullDies(6));
        }

        [Test]
        public void BatSetNull_ClearsAwareness_AndRearmsTheTimerInFiveToFourteen()
        {
            var host = new FakeHost { FamilyState = FlyerControlMath.BatWander };
            var module = new BatFlyerModule(host);
            module.OnAlarm(10f, 10f);
            Assert.AreEqual(FlyerControlMath.BatAlarmAwareness, module.Awareness);

            module.OnSetNull(full: true);

            Assert.AreEqual(0, module.Awareness, "UnitBat.as:67 — aiSpok = 0");
            Assert.AreEqual(5, FlyerControlMath.SetNullTimerTicks(0), "UnitBat.as:68 — floor(random*10)+5");
            Assert.AreEqual(14, FlyerControlMath.SetNullTimerTicks(9));
        }

        [Test]
        public void PhoenixModule_DiesAfterThreeUngroundedTicks_OrWhenSlidingOverOne()
        {
            var host = new FakeHost { IsGrounded = false };
            var module = new PhoenixFlyerModule(host);

            module.Tick(0);
            Assert.AreEqual(1, module.FallTicks);
            Assert.AreEqual(0, host.KillPhoenixCalls);
            module.Tick(1);
            Assert.AreEqual(2, module.FallTicks);
            Assert.AreEqual(0, host.KillPhoenixCalls);
            module.Tick(2);
            Assert.AreEqual(1, host.KillPhoenixCalls, "UnitPhoenix.as:151 — t_fall >= 3 dies");

            var slideHost = new FakeHost { IsGrounded = true, VelocityXPixelsPerFrame = 1.5f };
            var slideModule = new PhoenixFlyerModule(slideHost);
            slideModule.Tick(0);
            Assert.AreEqual(1, slideHost.KillPhoenixCalls, "|dx| > 1 dies even while grounded");

            var calmHost = new FakeHost { IsGrounded = true, VelocityXPixelsPerFrame = 0f };
            var calmModule = new PhoenixFlyerModule(calmHost);
            calmModule.Tick(0);
            Assert.AreEqual(0, calmHost.KillPhoenixCalls);
            Assert.AreEqual(0, calmModule.FallTicks);
        }

        [Test]
        public void PhoenixModule_LatchesQuestOk_SoTameQuestIsIssuedOnce()
        {
            var host = new FakeHost { IsGrounded = true, IsPhoenixInteractTargeted = true };
            var module = new PhoenixFlyerModule(host);

            module.Tick(0);
            module.Tick(1);
            module.Tick(2);

            Assert.IsTrue(module.QuestOk);
            Assert.IsTrue(host.PhoenixQuestShown);
            Assert.AreEqual(1, host.BeginPhoenixQuestCalls, "UnitPhoenix.as:155-160 — questOk latches");
            Assert.IsTrue(FlyerControlMath.FlyerStunHaltsTick(FlyerKind.Phoenix, true),
                "phoenix still obeys the stun gate");
        }

        private static void InvokeAwareness(object module, int tickIndex)
        {
            MethodInfo method = module.GetType().GetMethod(
                "UpdateAwareness", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, module.GetType().Name + ".UpdateAwareness is the step under test");
            method.Invoke(module, new object[] { tickIndex });
        }

        // ── Fixture ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A recording host with no <see cref="UnitController"/> and no GameObject — the same shape
        /// <c>FlyerKindModuleTests</c> uses, reduced to what the bat's turn path touches. It is
        /// deliberately ECall-free so these tests execute in the offline harness.
        /// </summary>
        private sealed class FakeHost : IFlyerModuleHost
        {
            public UnitController Controller => null;
            public EnemyBlackboard Blackboard { get; } = new EnemyBlackboard();
            public bool IsFrozen { get; set; }
            public bool IsActive { get; set; } = true;
            public bool RunsCadence { get; set; } = true;
            public bool IsWounded { get; set; }
            public int FamilyState { get; set; }
            public int DecisionTimer { get; set; }
            public float SteerX { get; set; }
            public float SteerY { get; set; }
            public float LastDecisionDistance { get; set; }
            public float MaxSpeed { get; set; } = 5f;
            public float RunSpeed { get; set; } = 10f;
            public float Accel { get; set; } = 2f;
            public float SpeedCap { get; set; } = 5f;
            public float BloatAttackRange { get; set; } = FlyerControlMath.BloatAttackRangePixels;
            public float BloatCommitChance { get; set; } = FlyerControlMath.BloatCommitChance;
            public float ShootChance { get; set; } = FlyerControlMath.BloatShootChance;
            public bool HasRangedWeapon { get; set; }
            public bool BloatGryz { get; set; }
            public bool IsLevitated { get; set; }
            public bool IsThrown { get; set; }
            public Vector2 PositionPixels { get; set; }
            public bool HasTarget { get; set; }
            public float ContactDamage { get; set; } = 10f;
            public bool IsGrounded { get; set; } = true;
            public float VelocityXPixelsPerFrame { get; set; }
            public bool IsPhoenixInteractTargeted { get; set; }
            public bool PhoenixQuestShown { get; private set; }
            public int BeginPhoenixQuestCalls { get; private set; }
            public int KillPhoenixCalls { get; private set; }
            public readonly List<float> BudiloRadii = new List<float>();

            public void Budilo(float radius) => BudiloRadii.Add(radius);
            public void KillPhoenix() => KillPhoenixCalls++;
            public void BeginPhoenixQuest()
            {
                BeginPhoenixQuestCalls++;
                PhoenixQuestShown = true;
            }

            public int PendingTurnX { get; set; }
            public int PendingTurnY { get; set; }
            public int ClearVelocityCalls { get; private set; }

            public readonly List<Vector2> Flies = new List<Vector2>();
            public readonly List<int> Facings = new List<int>();

            public void ApplyStep(in FlyerStep step) => FamilyState = step.State;

            public void Fly(float thrustX, float thrustY) => Flies.Add(new Vector2(thrustX, thrustY));

            public int ConsumeTurnX()
            {
                int turn = PendingTurnX;
                PendingTurnX = 0;
                return turn;
            }

            public int ConsumeTurnY()
            {
                int turn = PendingTurnY;
                PendingTurnY = 0;
                return turn;
            }

            public void ClearVelocity() => ClearVelocityCalls++;

            public void ApplyFacing(int direction) => Facings.Add(direction);

            public void StopMovement() { }

            public void TryContactAttack(UnitController target, float damageScale) { }

            public bool TryContactAttackLanded(UnitController target, float damageScale) => true;

            public bool TryFireBloatWeapon(UnitController target) => true;

            public void SetVelocity(float velocityX, float velocityY) { }

            public void Spit() { }

            public UnitController EmitChild() => null;
        }
    }
}
