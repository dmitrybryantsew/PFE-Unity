using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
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

            public void Spit() { }

            public UnitController EmitChild() => null;
        }
    }
}
