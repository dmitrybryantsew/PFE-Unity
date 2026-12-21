using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Drives the armed-shooter collaborators (thread K's split of the fused
    /// <see cref="ArmedShooterBrain"/>) through a fake <see cref="IArmedShooterModuleHost"/> — no
    /// GameObject for the brain itself, no sim loop. The point of the split was that weapon
    /// engagement and locomotion are decision modules with a bounded contract; these fixtures hold
    /// that contract: the range test is a function of <c>attackerType</c> and the blackboard, the
    /// attack's guards (dead, shocked) refuse before any branch runs, the no-mount fallback keeps
    /// the burst cadence, flight arms on a target well above or after six airborne ticks and only
    /// LANDS on a push into the floor, and <c>jump()</c> arms its own cooldown even for a unit that
    /// cannot jump.
    /// </summary>
    [TestFixture]
    public sealed class ArmedShooterModuleTests
    {
        // Definitions and GameObjects both end here; DestroyImmediate takes any UnityEngine.Object,
        // and a CreateInstance'd ScriptableObject leaks like a GameObject if it is not destroyed.
        private readonly List<Object> _created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
            {
                if (created != null) Object.DestroyImmediate(created);
            }

            _created.Clear();
        }

        // ── Factory ──────────────────────────────────────────────────────────────

        [Test]
        public void Factory_ConstructsBothCollaborators()
        {
            var host = new FakeHost();

            Assert.IsInstanceOf<ArmedShooterWeaponModule>(ArmedShooterModules.CreateWeapon(host));
            Assert.IsInstanceOf<ArmedShooterLocomotionModule>(ArmedShooterModules.CreateLocomotion(host));
        }

        // ── The range test, per attackerType ─────────────────────────────────────

        [Test]
        public void RangeTest_NoTarget_IsFalse()
        {
            var host = new FakeHost { AttackerType = 2 };
            var module = new ArmedShooterWeaponModule(host);

            Assert.IsFalse(module.IsTargetInAttackRange(), "no celUnit, no attack (UnitRaider.as:1483)");
        }

        [Test]
        public void RangeTest_Contact_UsesTheOptDistWindow_ThrownIsNotRangeCapped()
        {
            var host = new FakeHost { AttackerType = 0 };
            var module = new ArmedShooterWeaponModule(host);
            host.Blackboard.TargetUnit = BareUnit();

            host.Blackboard.TargetDistance = 199f;
            host.Blackboard.TargetDeltaY = 79f;
            Assert.IsTrue(module.IsTargetInAttackRange(), "inside the 200 px contact window");

            host.Blackboard.TargetDistance = 201f;
            Assert.IsFalse(module.IsTargetInAttackRange(), "past optDistAtt (contact body reach)");

            host.Blackboard.TargetDistance = 100f;
            host.Blackboard.TargetDeltaY = 81f;
            Assert.IsFalse(module.IsTargetInAttackRange(), "too far above or below the 80 px band");

            host.AttackerType = 3;
            host.Blackboard.TargetDeltaY = 0f;
            host.Blackboard.TargetDistance = 800f;
            Assert.IsTrue(module.IsTargetInAttackRange(),
                "attackerType 3 has no range gate in AS3 (UnitRaider.as:1542-1556) — RAID-10");

            host.Blackboard.TargetUnit = null;
            Assert.IsFalse(module.IsTargetInAttackRange(), "a throw needs a live celUnit (`Boolean(celUnit)`)");
        }

        [Test]
        public void RangeTest_Melee_UsesTheWeaponSwingBox()
        {
            var host = new FakeHost { AttackerType = 1 };
            var module = new ArmedShooterWeaponModule(host);
            host.Blackboard.TargetUnit = BareUnit();

            // No mount on the fake's shooter (there is no shooter at all), so the vertical term is
            // the 60 px fallback — the test must not depend on weapon services existing.
            host.Blackboard.TargetDeltaX = 119f;
            host.Blackboard.TargetDeltaY = 59f;
            Assert.IsTrue(module.IsTargetInAttackRange(), "inside |celDX| < 120 and the fallback band");

            host.Blackboard.TargetDeltaX = 121f;
            Assert.IsFalse(module.IsTargetInAttackRange(), "past the 120 px half-width");

            host.Blackboard.TargetDeltaX = 0f;
            host.Blackboard.TargetDeltaY = 61f;
            Assert.IsFalse(module.IsTargetInAttackRange(), "past the fallback vertical band");
        }

        [Test]
        public void RangeTest_Ranged_NeedsACelGoal_NotAiDistOrLineOfSight()
        {
            var host = new FakeHost { AttackerType = 2, AiDist = 1000f };
            var module = new ArmedShooterWeaponModule(host);
            host.Blackboard.TargetUnit = BareUnit();

            host.Blackboard.TargetDistance = 1500f;
            host.Blackboard.HasLineOfSight = false;
            Assert.IsTrue(module.IsTargetInAttackRange(),
                "attackerType 2 has no dist<=aiDist and no live-LOS gate (UnitRaider.as:1507-1541) — RAID-09");

            host.Blackboard.TargetUnit = null;
            host.Blackboard.HasLastKnownTargetPosition = true;
            Assert.IsTrue(module.IsTargetInAttackRange(),
                "a last-known cel still permits firing (the celUnit == null 3 % / burst arm)");

            host.IsSniper = true;
            host.BurstCadence = 60;
            Assert.IsFalse(module.IsTargetInAttackRange(),
                "a sniper with a burst requires a live target (`!sniper || celUnit`, :1525)");

            host.IsSniper = false;
            host.Blackboard.HasLastKnownTargetPosition = false;
            host.Blackboard.HasHeardNoise = false;
            Assert.IsFalse(module.IsTargetInAttackRange(), "no cel goal at all → no firing decision");
        }

        // ── ExecuteAttack's guards ───────────────────────────────────────────────

        [Test]
        public void ExecuteAttack_DeadController_DoesNothing()
        {
            var host = new FakeHost { AttackerType = 0, FamilyState = 8, StateTimer = 35 };
            var module = new ArmedShooterWeaponModule(host);

            // Bare AddComponent, no Initialize: Stats is null, so IsAlive reads false.
            var go = new GameObject("dead_shooter");
            _created.Add(go);
            host.Controller = go.AddComponent<UnitController>();
            host.Blackboard.TargetUnit = BareUnit();

            module.ExecuteAttack();

            Assert.AreEqual(35, host.StateTimer, "a corpse does not cut the charge short");
        }

        [Test]
        public void ExecuteAttack_Shocked_DoesNothing()
        {
            var host = new FakeHost { AttackerType = 0, FamilyState = 8, StateTimer = 35 };
            var module = new ArmedShooterWeaponModule(host);
            host.Controller = BareUnit();
            host.Blackboard.TargetUnit = BareUnit();
            host.Blackboard.ShockTimerTicks = 5;

            module.ExecuteAttack();

            Assert.AreEqual(35, host.StateTimer,
                "StaggerMath.BlocksAttack (shok > 0) refuses before the contact arm (UnitRaider.as:1483)");
        }

        [Test]
        public void ExecuteAttack_RangedWithNoMount_KeepsTheWindowCadence()
        {
            var host = new FakeHost
            {
                AttackerType = 2,
                FamilyState = 3,
                BurstCadence = 30,
                BurstTimer = 0,
            };
            var module = new ArmedShooterWeaponModule(host);
            host.Controller = BareUnit();
            host.Blackboard.TargetUnit = BareUnit();

            module.ExecuteAttack();

            // The fallback re-arms to round((rand*0.4 + 0.8) * och) — 0.8..1.2 × 30 = 24..36 — and
            // only THEN fires the fabricated report, so the cadence is observable on the host.
            Assert.GreaterOrEqual(host.BurstTimer, 24, "the window never opens shorter than 0.8 × och");
            Assert.LessOrEqual(host.BurstTimer, 36, "the window never opens longer than 1.2 × och");
        }

        [Test]
        public void NoShooter_EveryWeaponSeamIsANoOp()
        {
            var host = new FakeHost { AttackerType = 2, FamilyState = 3 };
            var module = new ArmedShooterWeaponModule(host);
            host.Controller = BareUnit();
            host.Blackboard.TargetUnit = BareUnit();

            // A bare spawn whose weapon never equipped must be harmless, not an exception: every
            // seam null-guards the missing controller/mount.
            Assert.DoesNotThrow(() =>
            {
                module.ReleaseTriggers();
                module.TickAim();
                module.TickSecondary();
            });
        }

        // ── Flight ───────────────────────────────────────────────────────────────

        [Test]
        public void Flight_NotAFlyer_NeverArms()
        {
            var host = new FakeHost { IsFlyer = false };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 200f;

            module.TickFlight();

            Assert.IsFalse(module.IsFlying, "a raider does not grow wings because the player jumped");
        }

        [Test]
        public void Flight_TargetWellAbove_ArmsImmediately()
        {
            var host = new FakeHost { IsFlyer = true };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit(); // airborne by default: _isGrounded starts false
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 100f; // celDY < -80 in the oracle's Y-down (UnitRaider.as:938)

            module.TickFlight();

            Assert.IsTrue(module.IsFlying, "the target is more than 80 px above — fly (:938)");
        }

        [Test]
        public void Flight_SevenAirborneTicks_ArmFlight()
        {
            var host = new FakeHost { IsFlyer = true };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit(); // airborne, no goal

            for (int i = 0; i < 6; i++)
            {
                module.TickFlight();
            }

            Assert.IsFalse(module.IsFlying,
                "t_fall > 6 is the arm (:955-966) — six ticks is not yet more than six");

            module.TickFlight();

            Assert.IsTrue(module.IsFlying, "the seventh consecutive airborne tick arms it");
        }

        [Test]
        public void Flight_GroundedWithoutPressingDown_NeverLands()
        {
            var host = new FakeHost { IsFlyer = true };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 100f;

            module.TickFlight();
            Assert.IsTrue(module.IsFlying, "precondition: flight armed");

            // The landing rule counts frames in which a DOWNWARD move is blocked by the floor
            // (`turnY < 0`, :1313-1331) — mere contact is not enough, or a griffin would dismount
            // the instant it touched down and stand still for the rest of the fight. The bare
            // controller's velocity is zero: contact without a push.
            host.Controller.SetGrounded(true);
            for (int i = 0; i < 25; i++)
            {
                module.TickFlight();
            }

            Assert.IsTrue(module.IsFlying,
                "twenty-five resting ticks are not twenty pressing ticks — still flying");
        }

        // ── Jump ─────────────────────────────────────────────────────────────────

        [Test]
        public void TickJump_AirborneUnit_NeverJumps()
        {
            var host = new FakeHost { FamilyState = 3, StateTimer = 1 };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit(); // airborne
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 200f;

            module.TickJump(0);

            Assert.AreEqual(0, host.Jumps.Count, "jump()'s if(stay) gate (Unit.as:1890)");
        }

        [Test]
        public void JumpScaled_ArmsTheCooldown_EvenWhenTheUnitCannotJump()
        {
            var host = new FakeHost();
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit(); // the bare definition's JumpForce is 0 — bigrobot's case

            module.JumpScaled(1f);

            // `aiJump = floor(30 + random*50)` is the FIRST line of jump() (:574-601), before the
            // if(stay) that applies the impulse — so a jump attempted with no jump force still costs
            // the cooldown, and a falling raider cannot re-arm every tick.
            Assert.GreaterOrEqual(host.JumpCooldownTicks, 30, "the oracle's floor (aiJump 30..79)");
            Assert.LessOrEqual(host.JumpCooldownTicks, 79, "the oracle's ceiling");
            Assert.AreEqual(0, host.Jumps.Count, "jumpdy <= 0 refuses the impulse (Unit.as:1890)");
        }

        // ── The velocity assignment ──────────────────────────────────────────────

        [Test]
        public void SetHorizontalVelocity_NoMotor_FallsBackToADesiredSpeed()
        {
            var host = new FakeHost();
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();

            module.SetHorizontalVelocity(-8f);

            Assert.AreEqual(1, host.HorizontalSpeeds.Count, "the motor-less path still gets the intent");
            Assert.AreEqual(-8f, host.HorizontalSpeeds[0]);
        }

        [Test]
        public void SetHorizontalVelocity_WithMotor_AssignsThroughAddForce()
        {
            var motor = new FakeMotor(new Vector2(3f, 0f));
            var host = new FakeHost { Motor = motor };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();

            module.SetHorizontalVelocity(-8f);

            // dx = v is expressed as dx += (v − dx): the AddForce carries the DIFFERENCE, so the
            // state-4 flinch leaves at −2·runSpeed instantly instead of decelerating for a frame.
            Assert.AreEqual(1, motor.Forces.Count);
            Assert.AreEqual(-11f, motor.Forces[0].x, "v − dx = −8 − 3");
            Assert.AreEqual(-8f, motor.DesiredSpeeds[0], "and the desired speed is set beside it");
        }

        // ── Ground reactions ─────────────────────────────────────────────────────

        [Test]
        public void HandleChaseObstacles_NoTileQuery_ReturnsTheDirectionUnchanged()
        {
            var host = new FakeHost();
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();

            Assert.AreEqual(1, module.HandleChaseObstacles(1), "no room, no reaction");
            Assert.AreEqual(-1, module.HandleChaseObstacles(-1));
        }

        [Test]
        public void DropThrough_CombatStateWithTargetBelow_Drops()
        {
            var host = new FakeHost { FamilyState = 3 };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 100f;

            module.TickDropThrough();

            Assert.AreEqual(1, host.DropThrough.Count);
            Assert.IsTrue(host.DropThrough[0], "target 100 px below, not near the floor: drop");
        }

        [Test]
        public void DropThrough_NonCombatState_ReleasesTheLevel()
        {
            var host = new FakeHost { FamilyState = 1 };
            var module = new ArmedShooterLocomotionModule(host);
            host.Controller = BareUnit();
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.TargetDeltaY = 100f;

            module.TickDropThrough();

            Assert.AreEqual(1, host.DropThrough.Count);
            Assert.IsFalse(host.DropThrough[0],
                "SetDropThroughPlatforms is a level — the non-combat answer must be asserted, not skipped");
        }

        // ── Fixtures ─────────────────────────────────────────────────────────────

        private UnitController BareUnit()
        {
            // Initialized the way the spawner initializes a unit: the AddComponent itself is bare,
            // but a controller without stats reads IsAlive as FALSE (UnitStats is null).
            var go = new GameObject("module_unit");
            _created.Add(go);
            UnitController controller = go.AddComponent<UnitController>();
            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            _created.Add(def);
            controller.Initialize(def, new UnitStats(100f, 0f));
            return controller;
        }

        /// <summary>The recording host — every effect a module can have lands in a list or flag, so
        /// the assertions above read behavior, not implementation.</summary>
        private sealed class FakeHost : IArmedShooterModuleHost
        {
            public UnitController Controller { get; set; }
            public ArmedShooterController Shooter { get; set; }
            public EnemyBlackboard Blackboard { get; } = new EnemyBlackboard();
            public IMovementMotor Motor { get; set; }
            public ITileQueryService TileQuery { get; set; }
            public bool IsFrozen { get; set; }

            public int FamilyState { get; set; }
            public int StateTimer { get; set; }
            public int MoveDirection { get; set; }
            public int JumpCooldownTicks { get; set; }
            public int BurstTimer { get; set; }
            public int BurstCadence { get; set; }
            public int AttackerType { get; set; }

            public float AiDist { get; set; } = 1000f;
            public float StalkDistance { get; set; } = 500f;
            public bool IsFlyer { get; set; }
            public bool IsSniper { get; set; }

            public readonly List<float> HorizontalSpeeds = new List<float>();
            public readonly List<float> VerticalSpeeds = new List<float>();
            public readonly List<int> Facings = new List<int>();
            public readonly List<bool> DropThrough = new List<bool>();
            public readonly List<float> Jumps = new List<float>();

            public bool Headroom { get; set; } = true;
            public Vector2 EyePixels { get; set; }
            public bool HasGoal { get; set; }
            public Vector2 GoalPx { get; set; }
            public bool GoalIsLiveTarget { get; set; }

            public void MoveHorizontal(float speedPixelsPerFrame) => HorizontalSpeeds.Add(speedPixelsPerFrame);
            public void ApplyFacing(int direction) => Facings.Add(direction);
            public void SetVerticalSpeed(float speedPixelsPerFrame) => VerticalSpeeds.Add(speedPixelsPerFrame);
            public void SetDropThroughPlatforms(bool shouldDrop) => DropThrough.Add(shouldDrop);
            public bool HasJumpHeadroom() => Headroom;
            public void JumpVertical(float upwardForcePixelsPerFrame) => Jumps.Add(upwardForcePixelsPerFrame);
            public Vector2 GetEyePositionPixels() => EyePixels;

            public bool TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget)
            {
                goalPx = GoalPx;
                isLiveTarget = GoalIsLiveTarget;
                return HasGoal;
            }
        }

        /// <summary>The motor seam, faked: state is a constructor argument, every write is recorded.</summary>
        private sealed class FakeMotor : IMovementMotor
        {
            public FakeMotor(Vector2 velocity)
            {
                State = new MovementMotorState(
                    false, false, false, false, false, false, false, false,
                    velocity, Vector2.zero, 1);
            }

            public readonly List<Vector2> Forces = new List<Vector2>();
            public readonly List<float> DesiredSpeeds = new List<float>();

            public MovementMotorState State { get; }
            public RoomInstance CurrentRoom => null;

            public void SetDesiredHorizontalSpeed(float speed) => DesiredSpeeds.Add(speed);
            public void AddForce(Vector2 force) => Forces.Add(force);

            public void SetDesiredVerticalSpeed(float speed) { }
            public void SetAccelerationMultiplier(float multiplier) { }
            public void SetLadderInput(float verticalInput, bool wantsToClimb) { }
            public void SetDropThroughPlatforms(bool shouldDrop) { }
            public void SetCrouching(bool isCrouching) { }
            public void SetUpHeld(bool upHeld) { }
            public void Jump(float force) { }
            public void Dash(Vector2 direction, float speed, float duration) { }
            public void SetGravityScale(float scale) { }
            public void AddVerticalImpulse(float impulsePixelsPerFrame) { }
            public bool CanTeleportTo(float targetPixelX, float targetPixelY, float halfWidth, float halfHeight) => false;
            public void TeleportTo(float targetPixelX, float targetPixelY) { }
            public void SetUnityPosition(Vector3 worldPos) { }
            public void RepositionForRoom(RoomInstance room, Vector3 worldPos) { }
        }
    }
}
