using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Drives the flyer-family modules (thread K's split of the fused <c>FlyerBrain</c> switch)
    /// through a fake <see cref="IFlyerModuleHost"/> — no GameObject for the brain itself, no sim
    /// loop. The point of the split was that a family is a decision module with a bounded contract;
    /// these fixtures hold that contract: the bloat decides only when its cadence expires and caps
    /// its speed from the ladder state, the bat promotes on sight immediately (not at the next
    /// expiry) and its dive ignores the shock gate, the nest probes on a cadence and prunes dead
    /// children, and the phoenix only ever stands still.
    /// </summary>
    [TestFixture]
    public sealed class FlyerKindModuleTests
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
        public void Factory_MapsEveryKind()
        {
            var host = new FakeHost();

            Assert.IsInstanceOf<BloatFlyerModule>(FlyerKindModules.Create(FlyerKind.Bloat, host));
            Assert.IsInstanceOf<BatFlyerModule>(FlyerKindModules.Create(FlyerKind.Bat, host));
            Assert.IsInstanceOf<EmitterFlyerModule>(FlyerKindModules.Create(FlyerKind.Emitter, host));
            Assert.IsInstanceOf<PhoenixFlyerModule>(FlyerKindModules.Create(FlyerKind.Phoenix, host));
        }

        [Test]
        public void Factory_UnknownKind_FallsBackToParkedPhoenix()
        {
            // The fused switch's default arm: `UnitPhoenix.control()` stands still, and a bad kind
            // string is a content bug that reads as "inert prop" — a safe failure, not an exception
            // out of the tick.
            Assert.IsInstanceOf<PhoenixFlyerModule>(
                FlyerKindModules.Create((FlyerKind)99, new FakeHost()));
        }

        [Test]
        public void Modules_ExposeTheirKind()
        {
            var host = new FakeHost();
            Assert.AreEqual(FlyerKind.Bloat, new BloatFlyerModule(host).Kind);
            Assert.AreEqual(FlyerKind.Bat, new BatFlyerModule(host).Kind);
            Assert.AreEqual(FlyerKind.Emitter, new EmitterFlyerModule(host).Kind);
            Assert.AreEqual(FlyerKind.Phoenix, new PhoenixFlyerModule(host).Kind);
        }

        // ── Bloat ────────────────────────────────────────────────────────────────

        [Test]
        public void Bloat_DecidesOnlyWhenItsCadenceExpires()
        {
            var host = new FakeHost();
            var module = new BloatFlyerModule(host);

            host.DecisionTimer = 100;
            module.Tick(0);
            Assert.AreEqual(0, host.Steps.Count, "a live cadence never re-rolls");

            host.DecisionTimer = 0;
            module.Tick(1);
            Assert.AreEqual(1, host.Steps.Count, "the expiry draws one idle decision (UnitBloat.as:220-252)");
        }

        [Test]
        public void Bloat_SpeedCapFollowsTheLadderState()
        {
            var host = new FakeHost { MaxSpeed = 5f, RunSpeed = 10f, DecisionTimer = 100 };

            var module = new BloatFlyerModule(host);
            host.FamilyState = FlyerControlMath.BloatCharge;
            module.Tick(0);
            Assert.AreEqual(10f, host.SpeedCap, "charge runs at runSpeed");

            host.FamilyState = FlyerControlMath.BloatDrift;
            module.Tick(1);
            Assert.AreEqual(2.5f, host.SpeedCap, "drift is half the walk speed (BloatDriftSpeedFactor)");
        }

        [Test]
        public void Bloat_ActiveTarget_TakesContactEveryTick()
        {
            var host = new FakeHost { DecisionTimer = 100, IsActive = true };
            var module = new BloatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;

            module.Tick(0);

            Assert.AreEqual(1, host.ContactScales.Count, "attKorp every tick (UnitBloat.as:306)");
            Assert.AreEqual(1f, host.ContactScales[0]);
        }

        [Test]
        public void Bloat_Inactive_TargetsNothing()
        {
            var host = new FakeHost { DecisionTimer = 100, IsActive = false };
            var module = new BloatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;

            module.Tick(0);

            Assert.AreEqual(0, host.ContactScales.Count, "the enemyAct gate blocks the contact");
            Assert.AreEqual(0, host.Spits, "and the spit");
        }

        [Test]
        public void Bloat_RangeIsTheAttackRange()
        {
            var host = new FakeHost();
            var module = new BloatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;

            host.LastDecisionDistance = FlyerControlMath.BloatAttackRangePixels - 1f;
            Assert.IsTrue(module.IsTargetInAttackRange());

            host.LastDecisionDistance = FlyerControlMath.BloatAttackRangePixels + 1f;
            Assert.IsFalse(module.IsTargetInAttackRange());
        }

        // ── Bat ──────────────────────────────────────────────────────────────────

        [Test]
        public void Bat_SightPromotesImmediately_NotAtTheNextExpiry()
        {
            var host = new FakeHost { DecisionTimer = 199, IsActive = true };
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.FamilyState = FlyerControlMath.BatWander;

            module.Tick(0); // tickIndex % 10 == 0 — the awareness cadence runs

            Assert.AreEqual(FlyerControlMath.BatChase, host.FamilyState,
                "a healthy bat jumps straight to 3 on sight (UnitBat.as:193-196)");
            Assert.AreEqual(FlyerControlMath.BatAwarenessOnSight, module.Awareness);
            Assert.AreEqual(0, host.Steps.Count, "the 199-tick expiry was not consumed by the promotion");
        }

        [Test]
        public void Bat_WoundedPromotesToPursue()
        {
            var host = new FakeHost { DecisionTimer = 199, IsWounded = true };
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.FamilyState = FlyerControlMath.BatWander;

            module.Tick(0);

            Assert.AreEqual(FlyerControlMath.BatPursue, host.FamilyState,
                "hp < maxhp promotes to 4, not 3");
        }

        [Test]
        public void Bat_OffCadence_KeepsLadderAndParksThrust()
        {
            var host = new FakeHost { DecisionTimer = 100 };
            var module = new BatFlyerModule(host);
            host.FamilyState = FlyerControlMath.BatIdle;

            module.Tick(1); // not % 10 — no awareness pass

            Assert.AreEqual(FlyerControlMath.BatIdle, host.FamilyState);
            Assert.AreEqual(1, host.Flies.Count);
            Assert.AreEqual(Vector2.zero, host.Flies[0],
                "state 0 adds no thrust; the brake is what stops the unit");
        }

        [Test]
        public void Bat_StallBecomesDive_WithoutDrawing()
        {
            var host = new FakeHost { DecisionTimer = 0, IsActive = true };
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.FamilyState = FlyerControlMath.BatStall;

            module.Tick(1); // off the awareness cadence; the expiry ladder runs

            Assert.AreEqual(1, host.Steps.Count);
            Assert.AreEqual(FlyerControlMath.BatDive, host.Steps[0].State,
                "`else if(aiState == 5) { aiState = 6; aiTCh = 20; }` (UnitBat.as:135-139)");
            Assert.AreEqual(FlyerControlMath.BatStallTicks, host.Steps[0].Timer);
            Assert.AreEqual(1, host.ContactScales.Count);
            Assert.AreEqual(2f, host.ContactScales[0], "the dive hits at 2× (UnitBat.as:287)");
        }

        [Test]
        public void Bat_Dive_IgnoresTheShockGate()
        {
            var host = new FakeHost { DecisionTimer = 100, IsActive = true };
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.Blackboard.ShockTimerTicks = 5;
            host.FamilyState = FlyerControlMath.BatDive;

            module.Tick(1);

            Assert.AreEqual(1, host.ContactScales.Count,
                "`if(attKorp(celUnit,2) && !celUnit.invulner)` — no shok test in the oracle's dive");
            Assert.AreEqual(2f, host.ContactScales[0]);
        }

        [Test]
        public void Bat_Pursue_LandsContactEveryTick_WhenNotStaggered()
        {
            var host = new FakeHost { DecisionTimer = 100, IsActive = true };
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.FamilyState = FlyerControlMath.BatPursue;

            module.Tick(1);
            module.Tick(2);

            Assert.AreEqual(2, host.ContactScales.Count, "state 4 lands a contact every tick");

            host.Blackboard.ShockTimerTicks = 3;
            module.Tick(3);
            Assert.AreEqual(2, host.ContactScales.Count, "a staggered pursuer holds off");
        }

        [Test]
        public void Bat_RangeIsTheStallRange()
        {
            var host = new FakeHost();
            var module = new BatFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;

            host.LastDecisionDistance = FlyerControlMath.BatStallRangePixels - 1f;
            Assert.IsTrue(module.IsTargetInAttackRange());

            host.LastDecisionDistance = FlyerControlMath.BatStallRangePixels + 1f;
            Assert.IsFalse(module.IsTargetInAttackRange());
        }

        // ── Emitter ──────────────────────────────────────────────────────────────

        [Test]
        public void Emitter_ProbeSetsTheCadenceAndState()
        {
            var host = new FakeHost { DecisionTimer = 0, RunsCadence = true };
            var module = new EmitterFlyerModule(host);

            module.Tick(0);
            Assert.AreEqual(FlyerControlMath.EmitterProbeTicks, host.DecisionTimer,
                "the probe reloads aiTCh with 10 (UnitBloatEmitter.as:117-121)");
            Assert.AreEqual(1, host.FamilyState, "no target — the nest idles at 1");

            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.DecisionTimer = 0;
            module.Tick(1);
            Assert.AreEqual(2, host.FamilyState, "findCel() committed — the nest goes to 2");
        }

        [Test]
        public void Emitter_EmitsOnlyWhenCommittedAndReloads()
        {
            var host = new FakeHost { DecisionTimer = 0, RunsCadence = true, IsActive = true };
            var module = new EmitterFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.ChildToEmit = BareTarget();

            module.Tick(0);
            Assert.AreEqual(1, host.EmitCalls, "state 2 and an empty nursery emit at once");
            Assert.AreEqual(1, module.ChildCount, "the emitted child registers in kolChild");

            module.Tick(1);
            Assert.AreEqual(1, host.EmitCalls, "emit_t = 100 reloads — no second spawn");
            Assert.AreEqual(1, module.ChildCount);
        }

        [Test]
        public void Emitter_PrunesChildrenByLiveness()
        {
            var host = new FakeHost { DecisionTimer = 0, RunsCadence = true, IsActive = true };
            var module = new EmitterFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            UnitController child = BareTarget();
            host.ChildToEmit = child;

            module.Tick(0);
            Assert.AreEqual(1, module.ChildCount);

            // The nest has no per-child death callback — a dead UnitController IS the information.
            Object.DestroyImmediate(child.gameObject);

            module.Tick(1); // emit_t still counting down — only the prune can run
            Assert.AreEqual(0, module.ChildCount, "a dead child drops out of kolChild");
            Assert.AreEqual(1, host.EmitCalls, "pruning is not an emit");
        }

        [Test]
        public void Emitter_ContactsOnlyWhenActive()
        {
            var host = new FakeHost { DecisionTimer = 100, IsActive = false };
            var module = new EmitterFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;

            module.Tick(0);
            Assert.AreEqual(0, host.ContactScales.Count);

            host.IsActive = true;
            module.Tick(1);
            Assert.AreEqual(1, host.ContactScales.Count);
        }

        // ── Phoenix ──────────────────────────────────────────────────────────────

        [Test]
        public void Phoenix_StandsStill_AndNeverAttacks()
        {
            var host = new FakeHost();
            var module = new PhoenixFlyerModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.HasTarget = true;
            host.LastDecisionDistance = 1f;

            module.Tick(0);

            Assert.AreEqual(1, host.StopMovementCalls, "UnitPhoenix.control() parks the tamed prop");
            Assert.IsFalse(module.IsTargetInAttackRange());
            module.ExecuteAttackAction();
            Assert.AreEqual(0, host.ContactScales.Count);
        }

        // ── Fixtures ─────────────────────────────────────────────────────────────────

        private UnitController BareTarget()
        {
            // Initialized the way the spawner initializes a unit: the AddComponent itself is bare,
            // but a controller without stats reads IsAlive as FALSE (UnitStats is null).
            var go = new GameObject("module_target");
            _created.Add(go);
            UnitController controller = go.AddComponent<UnitController>();
            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            _created.Add(def);
            controller.Initialize(def, new UnitStats(100f, 0f));
            return controller;
        }

        /// <summary>The recording host — every effect a module can have lands in a list or flag, so
        /// the assertions above read behavior, not implementation. ApplyStep mirrors the brain's
        /// copy-on-apply so ladder fixtures can read FamilyState/DecisionTimer directly.</summary>
        private sealed class FakeHost : IFlyerModuleHost
        {
            public UnitController Controller { get; set; }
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

            public readonly List<FlyerStep> Steps = new List<FlyerStep>();
            public readonly List<Vector2> Flies = new List<Vector2>();
            public readonly List<int> Facings = new List<int>();
            public readonly List<float> ContactScales = new List<float>();
            public readonly List<Vector2> Velocities = new List<Vector2>();
            public readonly List<UnitController> WeaponTargets = new List<UnitController>();
            public int StopMovementCalls { get; private set; }
            public int Spits { get; private set; }
            public int EmitCalls { get; private set; }
            public UnitController ChildToEmit { get; set; }

            public float BloatAttackRange { get; set; } = FlyerControlMath.BloatAttackRangePixels;
            public float BloatCommitChance { get; set; } = FlyerControlMath.BloatCommitChance;
            public float ShootChance { get; set; } = FlyerControlMath.BloatShootChance;
            public bool HasRangedWeapon { get; set; }
            public bool BloatGryz { get; set; }
            public bool ContactAttackLands { get; set; } = true;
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

            public void ApplyStep(in FlyerStep step)
            {
                Steps.Add(step);
                FamilyState = step.State;
                DecisionTimer = step.Timer;
                if (step.RedrawDirection)
                {
                    SteerX = step.DirX;
                    SteerY = step.DirY;
                }

                if (step.Facing != 0)
                {
                    Facings.Add(step.Facing);
                }
            }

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
            public void StopMovement() => StopMovementCalls++;
            public void TryContactAttack(UnitController target, float damageScale) => ContactScales.Add(damageScale);
            public bool TryContactAttackLanded(UnitController target, float damageScale)
            {
                ContactScales.Add(damageScale);
                return ContactAttackLands;
            }

            public bool TryFireBloatWeapon(UnitController target)
            {
                WeaponTargets.Add(target);
                return true;
            }

            public void SetVelocity(float velocityX, float velocityY) => Velocities.Add(new Vector2(velocityX, velocityY));

            public void Spit() => Spits++;
            public UnitController EmitChild() { EmitCalls++; return ChildToEmit; }
        }
    }
}
