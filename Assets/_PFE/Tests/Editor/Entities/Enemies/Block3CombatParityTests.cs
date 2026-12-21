using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Weapons;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// A live <see cref="ArmedShooterBrain"/> with its protected state opened for the Block 3
    /// combat-parity fixtures (the same shape as <c>Block2ProbeBrain</c>).
    /// </summary>
    public sealed class Block3ProbeBrain : ArmedShooterBrain
    {
        public float LastCommandedSpeed;
        public int HorizontalCommands;
        public int ShoutCalls;

        protected override void MoveHorizontal(float speedPixelsPerFrame)
        {
            LastCommandedSpeed = speedPixelsPerFrame;
            HorizontalCommands++;
            base.MoveHorizontal(speedPixelsPerFrame);
        }

        protected override void Budilo(float radius = NoiseMath.DefaultAlarmRadius)
        {
            ShoutCalls++;
            base.Budilo(radius);
        }

        public int FamilyStateValue { get => _familyState; set => _familyState = value; }
        public int AttackerTypeValue { get => _attackerType; set => _attackerType = value; }
        public int AiSpok { get => _aiSpok; set => _aiSpok = value; }
        public int MaxSpok => _maxSpok;
        public int StateTimer { get => _aiTCh; set => _aiTCh = value; }
        public float RunSpeed => _runSpeed;
        public float WalkSpeed => _walkSpeed;
        public bool BudgetExhausted => ChaseBudgetExhausted;

        public string ResolveAnimNow() => ResolveAnimState();
        public void TickChaseBody(int tickIndex) => TickCombatChase(tickIndex);
        public void TickAlertBody(int tickIndex) => TickAlert(tickIndex);
        public void LevitateWake() => StepLevitationWake();
    }

    /// <summary>A live unit whose contact-hit attempts are counted instead of applied.</summary>
    public sealed class Block3RecordingUnit : UnitController
    {
        public int ContactAttempts;
        public float LastContactScale;

        public override bool TryContactAttack(UnitController target, float damageScale = 1f)
        {
            ContactAttempts++;
            LastContactScale = damageScale;
            return false;
        }
    }

    /// <summary>
    /// A test armed shooter whose weapon table is a single injected definition, and whose contact
    /// hit attempts are counted (so the body sub-hit tests can see them without a DamageSystem).
    /// </summary>
    public sealed class Block3TestShooterController : ArmedShooterController
    {
        public WeaponDefinition TestWeapon;
        public int ContactAttempts;
        public float LastContactScale;

        public override bool TryContactAttack(UnitController target, float damageScale = 1f)
        {
            ContactAttempts++;
            LastContactScale = damageScale;
            return false;
        }

        protected override bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
        {
            if (TestWeapon != null && string.Equals(weaponId, TestWeapon.weaponId, StringComparison.Ordinal))
            {
                definition = TestWeapon;
                return true;
            }

            definition = null;
            return false;
        }
    }

    /// <summary>The recording host for the armed-shooter module fixtures.</summary>
    internal sealed class Block3FakeHost : IArmedShooterModuleHost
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

        public void MoveHorizontal(float speedPixelsPerFrame) { }
        public void ApplyFacing(int direction) { }
        public void SetVerticalSpeed(float speedPixelsPerFrame) { }
        public void SetDropThroughPlatforms(bool shouldDrop) { }
        public bool HasJumpHeadroom() => true;
        public void JumpVertical(float upwardForcePixelsPerFrame) { }
        public Vector2 GetEyePositionPixels() => Vector2.zero;

        public bool TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget)
        {
            goalPx = Blackboard.LastKnownTargetPosition;
            isLiveTarget = Blackboard.TargetUnit != null;
            return Blackboard.TargetUnit != null
                || Blackboard.HasLastKnownTargetPosition
                || Blackboard.HasHeardNoise;
        }
    }

    /// <summary>
    /// Block 3 of the raider/slaver combat-parity pass: enemy weaponSkill, ranged/thrown range
    /// gates, damage stagger + per-branch <c>shok</c>, levitation suppression/wake, the melee hold
    /// band and the ×1.5 contact chase speed (RAID-04/09/10/11/14/15/17, SLAV-05/06/09/20#3).
    /// </summary>
    [TestFixture]
    public sealed class Block3CombatParityTests
    {
        private readonly List<UnityEngine.Object> _created = new List<UnityEngine.Object>();

        [TearDown]
        public void TearDown()
        {
            for (int i = 0; i < _created.Count; i++)
            {
                if (_created[i] != null) UnityEngine.Object.DestroyImmediate(_created[i]);
            }

            _created.Clear();
        }

        private T Track<T>(T obj) where T : UnityEngine.Object
        {
            _created.Add(obj);
            return obj;
        }

        private Block3RecordingUnit NewRecordingUnit(string name, float maxHp = 100f, float levitAttack = 1f)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "block3_target";
            def.parentId = "raider";
            def.fraction = FactionType.Raider;
            def.levitAttack = levitAttack;

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var unit = go.AddComponent<Block3RecordingUnit>();
            unit.Initialize(def, new UnitStats(maxHp, 0f));
            return unit;
        }

        private WeaponDefinition NewRangedWeapon(string id = "block3_gun")
        {
            WeaponDefinition w = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            w.weaponId = id;
            w.weaponType = WeaponType.Guns;
            w.baseDamage = 10f;
            w.rapid = 10f;
            w.maxDurability = 150;
            w.magazineSize = 10;
            w.ammoPerShot = 1;
            w.reloadTime = 1f;
            w.skillLevel = 2;
            w.weaponLevel = 0;
            return w;
        }

        private WeaponDefinition NewThrownWeapon(string id = "block3_grenade")
        {
            WeaponDefinition w = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            w.weaponId = id;
            w.weaponType = WeaponType.Thrown;
            w.baseDamage = 10f;
            w.explosionDamage = 10f;
            w.rapid = 10f;
            w.maxDurability = 100;
            w.magazineSize = 4;
            w.ammoPerShot = 1;
            w.reloadTime = 1f;
            w.skillLevel = 5;
            w.weaponLevel = 0;
            return w;
        }

        private Block3TestShooterController NewShooter(
            string name, WeaponDefinition weapon, float skill = 1f, float levitAttack = 1f,
            bool stable = true, bool equip = true)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "raider5";
            def.parentId = "raider";
            def.fraction = FactionType.Raider;
            def.skill = skill;
            def.levitAttack = levitAttack;
            def.isStable = stable;
            def.runMultiplier = 2f;
            def.moveSpeed = 4f;
            if (weapon != null)
            {
                def.weapons = new[] { new WeaponChance(weapon.weaponId, 1f, 0, false) };
            }

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<Block3TestShooterController>();
            controller.TestWeapon = weapon;
            if (equip)
            {
                controller.SetWeaponServices(new Block1NullProjectileFactory());
            }
            controller.Initialize(def, new UnitStats(100f, 0f));
            return controller;
        }

        private (EnemyController controller, Block3ProbeBrain brain) SpawnProbeBrain(
            string name, string unitId = "raider1", string parentId = "raider",
            FactionType faction = FactionType.Raider, float maxHp = 100f, float moveSpeed = 4f)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = unitId;
            def.parentId = parentId;
            def.fraction = faction;
            def.moveSpeed = moveSpeed;
            def.runMultiplier = 2f;
            def.vision = 1f;
            def.ear = 1f;

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<EnemyController>();
            var brain = go.AddComponent<Block3ProbeBrain>();
            controller.Initialize(def, new UnitStats(maxHp, 0f));
            return (controller, brain);
        }

        private static void PutInCombatChase(Block3ProbeBrain brain, UnitController target = null)
        {
            brain.SetState(EnemyAIState.Alert);
            brain.SetState(EnemyAIState.CombatChase);
            brain.FamilyStateValue = 3;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.Blackboard.TargetUnit = target;
        }

        private static bool FiresWithin(
            ArmedShooterWeaponModule module, Block3TestShooterController shooter, int attempts)
        {
            for (int i = 0; i < attempts; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
                if (shooter.WeaponMount != null && shooter.WeaponMount.IsFiring) return true;
            }

            module.ReleaseTriggers();
            return false;
        }

        private static bool EverFires(
            ArmedShooterWeaponModule module, Block3TestShooterController shooter, int attempts)
            => FiresWithin(module, shooter, attempts);

        // ── RAID-04 / SLAV-06: enemy weaponSkill ──────────────────────────────────────────────

        [Test]
        public void EnemyWeaponStatSource_ForwardsTheLiveWeaponSkillMultiplier()
        {
            float skill = 0.8f;
            var source = new EnemyWeaponStatSource(weaponSkillMultiplier: () => skill);

            Assert.AreEqual(0.8f, source.WeaponSkillMultiplier(2), 1e-4f);
            skill = 2f;
            Assert.AreEqual(2f, source.WeaponSkillMultiplier(2), 1e-4f,
                "the provider is read live, not snapshotted at construction");
            Assert.AreEqual(1f, new EnemyWeaponStatSource().WeaponSkillMultiplier(2), 1e-4f,
                "the default stays the identity");
        }

        [TestCase(0.8f)]
        [TestCase(1.2f)]
        [TestCase(1.5f)]
        public void EffectiveWeaponSkill_ReadsDefinitionSkill(float skillValue)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "raider5";
            def.parentId = "raider";
            def.skill = skillValue;
            def.fraction = FactionType.Raider;

            var go = Track(new GameObject("SkillProbe"));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<EnemyController>();
            controller.Initialize(def, new UnitStats(100f, 0f));

            Assert.AreEqual(skillValue, controller.EffectiveWeaponSkill, 1e-4f);
        }

        [Test]
        public void EffectiveWeaponSkill_ZeroAuthoredSkillFallsBackToOne()
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "raider5";
            def.parentId = "raider";
            def.skill = 0f;

            var go = Track(new GameObject("SkillFallback"));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<EnemyController>();
            controller.Initialize(def, new UnitStats(100f, 0f));

            Assert.AreEqual(1f, controller.EffectiveWeaponSkill, 1e-4f);
        }

        [Test]
        public void EffectiveWeaponSkill_AppliesLevelScaling()
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "slaver5";
            def.parentId = "slaver";
            def.skill = 1.2f;

            var go = Track(new GameObject("SkillLevelProbe"));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<EnemyController>();
            controller.SetSpawnLevel(10);
            controller.Initialize(def, new UnitStats(100f, 0f));

            Assert.AreEqual(1.35f, UnitLevelRules.WeaponSkillScale(10), 1e-4f, "1 + 10 * 0.035");
            Assert.AreEqual(1.2f * 1.35f, controller.EffectiveWeaponSkill, 1e-4f,
                "weaponSkill *= 1 + level * 0.035 (Unit.as:1620)");
        }

        [Test]
        public void EffectiveWeaponSkill_SniperPlacementIsTwo_AndLevelScalingComposes()
        {
            Block3TestShooterController sniper = NewShooter("SniperSkill", weapon: null, skill: 0.8f, equip: false);
            var placement = new UnitInstance { unitId = "raider5" };
            placement.attributes.Add(new MapObjectAttributeData { key = "ai", value = "sniper" });
            sniper.ApplyPlacement(placement);

            Assert.IsTrue(sniper.PlacementUsesSniperSkill, "precondition: ai=\"sniper\" parsed for the Raider family");
            Assert.AreEqual(2f, sniper.EffectiveWeaponSkill, 1e-4f,
                "UnitRaider.as:236-241 — sniper sets weaponSkill = 2, overriding the row's skill");

            // Re-run construction with a spawn level pushed before Initialize so UnitLevel records it.
            var go = Track(new GameObject("SniperSkillLevel2"));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "raider5";
            def.parentId = "raider";
            def.skill = 0.8f;
            var levelController = go.AddComponent<Block3TestShooterController>();
            levelController.SetSpawnLevel(10);
            levelController.Initialize(def, new UnitStats(100f, 0f));
            levelController.ApplyPlacement(placement);

            Assert.AreEqual(2f * 1.35f, levelController.EffectiveWeaponSkill, 1e-4f,
                "the sniper override is applied before setLevel's 1 + level * 0.035 factor");
        }

        // ── RAID-09: ranged range gate + hunting last-known ────────────────────────────────────

        [Test]
        public void RangedFiresAt1500Px_NoAiDistOrLineOfSightGate()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("LongRangeShooter", gun);
            Block3RecordingUnit target = NewRecordingUnit("LongRangeTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 2, FamilyState = 3,
                BurstCadence = 0, AiDist = 500f,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 1500f;
            host.Blackboard.TargetDeltaX = 1500f;
            host.Blackboard.HasLineOfSight = false;

            var module = new ArmedShooterWeaponModule(host);

            Assert.IsTrue(module.IsTargetInAttackRange(),
                "attackerType 2 has no dist<=aiDist and no live-LOS gate (UnitRaider.as:1507-1541)");

            bool fired = false;
            for (int i = 0; i < 400 && !fired; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
                if (shooter.WeaponMount.IsFiring) fired = true;
            }

            Assert.IsTrue(fired, "the 10 % per-frame arm (:1521) must reach a shot at 1500 px");
        }

        [Test]
        public void RangedFiresWhileHuntingLastKnown_NonSniperBurstSniperBlocked()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("HuntingShooter", gun);
            Block3RecordingUnit target = NewRecordingUnit("HuntingTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 2, FamilyState = 3,
                BurstCadence = 60, BurstTimer = 0,
            };
            host.Blackboard.TargetUnit = null;
            host.Blackboard.HasLastKnownTargetPosition = true;
            host.Blackboard.LastKnownTargetPosition = new Vector2(2000f, 0f);
            host.Blackboard.TargetDistance = 1500f;

            var module = new ArmedShooterWeaponModule(host);

            Assert.IsTrue(module.IsTargetInAttackRange(),
                "a last-known cel is a valid goal while hunting (celUnit == null)");
            module.ExecuteAttack();
            Assert.IsTrue(shooter.WeaponMount.IsFiring,
                "a non-sniper ranged attacker runs its burst duty cycle at the last-known position (:1525)");

            // Sniper (row <un sniper>) + burst cadence: `(!this.sniper || celUnit)` blocks it.
            module.ReleaseTriggers();
            host.IsSniper = true;
            host.BurstTimer = 0;
            Assert.IsFalse(module.IsTargetInAttackRange(),
                "a sniper with a burst cadence needs a live celUnit");
            module.ExecuteAttack();
            Assert.IsFalse(shooter.WeaponMount.IsFiring,
                "the sniper burst does not fire without a live target");

            host.Blackboard.TargetUnit = target;
            Assert.IsTrue(module.IsTargetInAttackRange(), "with a live target the sniper may fire again");
            module.ExecuteAttack();
            Assert.IsTrue(shooter.WeaponMount.IsFiring);
        }

        [Test]
        public void RangedNoMount_ZeroBurstCadence_UsesAS3Probabilities_NotPerTickAura()
        {
            Block3RecordingUnit attacker = NewRecordingUnit("NoMountShooter");
            Block3RecordingUnit target = NewRecordingUnit("NoMountTarget");
            var host = new Block3FakeHost
            {
                Controller = attacker, Shooter = null, AttackerType = 2, FamilyState = 3,
                BurstCadence = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 1200f;

            var module = new ArmedShooterWeaponModule(host);

            for (int i = 0; i < 400; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
            }

            Assert.That(attacker.ContactAttempts, Is.GreaterThan(0),
                "the no-mount fallback fires on the 10 % per-frame arm");
            Assert.That(attacker.ContactAttempts, Is.LessThan(300),
                "SLAV-20#3: BurstCadence == 0 must not turn the fallback into a per-tick damage aura");

            attacker.ContactAttempts = 0;
            host.Blackboard.ShockTimerTicks = 5;
            for (int i = 0; i < 400; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
            }

            Assert.AreEqual(0, attacker.ContactAttempts,
                "`aiAttackOch == 0 && shok <= 0` — the 10 % fallback arm is blocked while staggered");
        }

        [Test]
        public void RangedNoMount_MeleeFallback_IsNotAPerTickAura()
        {
            Block3RecordingUnit attacker = NewRecordingUnit("NoMountMeleeShooter");
            Block3RecordingUnit target = NewRecordingUnit("NoMountMeleeTarget");
            var host = new Block3FakeHost
            {
                Controller = attacker, Shooter = null, AttackerType = 1, FamilyState = 3,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDeltaX = 60f;
            host.Blackboard.TargetDeltaY = 0f;
            host.Blackboard.TargetDistance = 60f;

            var module = new ArmedShooterWeaponModule(host);

            for (int i = 0; i < 400; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
            }

            Assert.That(attacker.ContactAttempts, Is.GreaterThan(0), "the fallback still fights");
            Assert.That(attacker.ContactAttempts, Is.LessThan(300),
                "30 % swing / 10 % body, never a hit every tick");
        }

        // ── RAID-10: thrown attacker has no range gate and no shok gate ────────────────────────

        [Test]
        public void ThrownAttack_FiresAt800Px_AndBodySubHitSurvivesShock()
        {
            WeaponDefinition grenade = NewThrownWeapon();
            Block3TestShooterController shooter = NewShooter("Grenadier", grenade, stable: false);
            Block3RecordingUnit target = NewRecordingUnit("GrenadeTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 3, FamilyState = 3,
                BurstCadence = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 800f;
            host.Blackboard.TargetDeltaY = 200f;
            host.Blackboard.ShockTimerTicks = 5;

            var module = new ArmedShooterWeaponModule(host);

            Assert.IsTrue(module.IsTargetInAttackRange(),
                "attackerType 3 has no 200 px / 80 dy cap (UnitRaider.as:1542-1556)");

            bool fired = false;
            for (int i = 0; i < 1000 && !fired; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
                if (shooter.WeaponMount.IsFiring) fired = true;
            }

            Assert.IsTrue(fired, "the 2 % throw (:1544) fires at 800 px even while shok > 0");
            Assert.AreEqual(3, host.AttackerType, "ammo remains, so the thrower is not demoted to contact");

            // The 10 % body sub-hit is not gated on shok either.
            module.ReleaseTriggers();
            host.Blackboard.TargetDistance = 50f;
            shooter.ContactAttempts = 0;
            for (int i = 0; i < 300; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
            }

            Assert.That(shooter.ContactAttempts, Is.GreaterThan(0),
                "`if(dist² < 100² && isrnd(0.1)) attKorp(...)` sits outside the shok gate");
        }

        // ── RAID-11: StaggerMath.FromDamage wired + BlocksAttack per AS3 branch ───────────────

        [Test]
        public void ApplyDamage_RaisesShockTimerTicks_AndNeverLowersIt()
        {
            (EnemyController controller, Block3ProbeBrain brain) =
                SpawnProbeBrain("StaggerVictim", maxHp: 500f);
            PutInCombatChase(brain);

            // 100 damage on 500 hp is r = 0.20: min raw = 0.2 * 120 * 0.2 = 4.8 -> 5 ticks.
            controller.ApplyDamage(new DamageOutcome(hpDamage: 100f, damageType: DamageType.PhysicalBullet));

            Assert.That(brain.Blackboard.ShockTimerTicks, Is.InRange(5, 24),
                "StaggerMath.FromDamage(100, 500, roll) spans [5, 24]");

            brain.Blackboard.ShockTimerTicks = 30;
            controller.ApplyDamage(new DamageOutcome(hpDamage: 100f, damageType: DamageType.PhysicalBullet));

            Assert.AreEqual(30, brain.Blackboard.ShockTimerTicks,
                "Raise only extends: `if(this.shok < _loc11_) this.shok = _loc11_;` (Unit.as:3709-3712)");
        }

        [Test]
        public void ApplyDamage_EffectAndDotChannels_SuppressStagger()
        {
            (EnemyController controller, Block3ProbeBrain brain) =
                SpawnProbeBrain("StaggerSuppressed", maxHp: 500f);
            PutInCombatChase(brain);
            brain.Blackboard.ShockTimerTicks = 0;

            controller.ApplyDamage(new DamageOutcome(
                hpDamage: 100f, damageType: DamageType.Fire, suppressStagger: true));
            Assert.AreEqual(0, brain.Blackboard.ShockTimerTicks,
                "param4 = true (Effect.as / environmental ticks) grants no stagger");

            controller.TakeDamage(100f, DamageType.Bleed);
            Assert.AreEqual(0, brain.Blackboard.ShockTimerTicks,
                "raw DoT/indirect damage on the TakeDamage path is suppressed too");

            controller.TakeDamage(100f, DamageType.PhysicalBullet);
            Assert.That(brain.Blackboard.ShockTimerTicks, Is.InRange(5, 24),
                "a direct physical hit is not suppressed");
        }

        [Test]
        public void ShockBlocks_ContactArm_ButAFreeContactStillHits()
        {
            Block3RecordingUnit attacker = NewRecordingUnit("ContactShocked");
            Block3RecordingUnit target = NewRecordingUnit("ContactTarget");
            var host = new Block3FakeHost
            {
                Controller = attacker, AttackerType = 0, FamilyState = 3,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 50f;
            host.Blackboard.TargetDeltaY = 0f;
            host.Blackboard.ShockTimerTicks = 5;

            var module = new ArmedShooterWeaponModule(host);
            module.ExecuteAttack();

            Assert.AreEqual(0, attacker.ContactAttempts,
                "attackerType 0 contact arm requires `shok <= 0` (UnitRaider.as:1486)");

            host.Blackboard.ShockTimerTicks = 0;
            module.ExecuteAttack();
            Assert.AreEqual(1, attacker.ContactAttempts);
        }

        [Test]
        public void ShockBlocks_MeleeSwing_ButTheBodySubHitPasses()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("MeleeSwingShooter", gun);
            Block3RecordingUnit target = NewRecordingUnit("MeleeSwingTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 1, FamilyState = 3,
                BurstCadence = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDeltaX = 60f;
            host.Blackboard.TargetDeltaY = 0f;
            host.Blackboard.TargetDistance = 60f;
            host.Blackboard.ShockTimerTicks = 5;

            var module = new ArmedShooterWeaponModule(host);

            bool firedWhileShocked = false;
            for (int i = 0; i < 200; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
                if (shooter.WeaponMount.IsFiring) firedWhileShocked = true;
            }

            Assert.IsFalse(firedWhileShocked,
                "the 30 % melee swing roll is gated on `shok <= 0` (:1498)");
            Assert.That(shooter.ContactAttempts, Is.GreaterThan(0),
                "the 10 % attKorp(celUnit, 0.5) body sub-hit is not gated on shok (:1502-1504)");

            host.Blackboard.ShockTimerTicks = 0;
            Assert.IsTrue(EverFires(module, shooter, 200),
                "with shok drained the swing arm fires again");
        }

        [Test]
        public void ShockBlocks_RangedFire_ButTheBodySubHitPasses()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("RangedShocked", gun);
            Block3RecordingUnit target = NewRecordingUnit("RangedShockedTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 2, FamilyState = 3,
                BurstCadence = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 50f;
            host.Blackboard.TargetDeltaY = 0f;
            host.Blackboard.ShockTimerTicks = 5;

            var module = new ArmedShooterWeaponModule(host);

            bool firedWhileShocked = false;
            for (int i = 0; i < 300; i++)
            {
                module.ReleaseTriggers();
                module.ExecuteAttack();
                if (shooter.WeaponMount.IsFiring) firedWhileShocked = true;
            }

            Assert.IsFalse(firedWhileShocked,
                "aiAttackOch == 0 fire arm is gated on `shok <= 0` (:1521)");
            Assert.That(shooter.ContactAttempts, Is.GreaterThan(0),
                "the 100 px / 10 % ranged attKorp sub-hit stays outside the shok gate (:1537-1539)");

            host.Blackboard.ShockTimerTicks = 0;
            Assert.IsTrue(EverFires(module, shooter, 500),
                "the 10 % fire arm resumes once shok drains");
        }

        // ── RAID-17 / SLAV-05: levitation suppression, wake + derg ─────────────────────────────

        [Test]
        public void LevitatedRanged_WithZeroLevitAttack_IsSilenced()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("LevShooter", gun, levitAttack: 0f);
            Block3RecordingUnit target = NewRecordingUnit("LevTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 2, FamilyState = 3,
                BurstCadence = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 400f;
            shooter.SetTelekineticHoldState(2, FactionType.Player, false);
            Assert.IsTrue(shooter.IsLevitated, "precondition: levit > 0");

            var module = new ArmedShooterWeaponModule(host);

            Assert.IsFalse(EverFires(module, shooter, 500),
                "levitatk='0' + levit > 0 returns before firing (UnitRaider.as:1513-1520)");

            host.BurstCadence = 60;
            host.BurstTimer = 0;
            module.ReleaseTriggers();
            module.ExecuteAttack();
            Assert.IsFalse(shooter.WeaponMount.IsFiring,
                "the levitation gate sits before both the och == 0 and the burst arms");
        }

        [Test]
        public void LevitatedRanged_WithOneLevitAttack_IsAllowedToFire()
        {
            WeaponDefinition gun = NewRangedWeapon();
            Block3TestShooterController shooter = NewShooter("LevAllowedShooter", gun, levitAttack: 1f);
            Block3RecordingUnit target = NewRecordingUnit("LevAllowedTarget");
            var host = new Block3FakeHost
            {
                Controller = shooter, Shooter = shooter, AttackerType = 2, FamilyState = 3,
                BurstCadence = 60, BurstTimer = 0,
            };
            host.Blackboard.TargetUnit = target;
            host.Blackboard.TargetDistance = 400f;
            shooter.SetTelekineticHoldState(2, FactionType.Player, false);
            Assert.IsTrue(shooter.IsLevitated, "precondition: levit > 0");

            var module = new ArmedShooterWeaponModule(host);
            module.ExecuteAttack();

            Assert.IsTrue(shooter.WeaponMount.IsFiring,
                "levitAttack == 1 is not `< 1`, so the firing arm is unrestricted");
        }

        [Test]
        public void LevitationWake_SetsShock45_EntersState3_ArmsAwareness_AndShouts()
        {
            (EnemyController controller, Block3ProbeBrain brain) = SpawnProbeBrain("LevWakeRaider");
            Assert.AreEqual(EnemyAIState.Idle, brain.CurrentState, "precondition: calm");

            controller.SetTelekineticHoldState(2, FactionType.Player, false);
            Assert.IsTrue(controller.IsLevitated, "precondition: levit > 0");

            brain.LevitateWake();

            Assert.AreEqual(3, brain.FamilyState, "`aiState = 3` (UnitRaider.as:638)");
            Assert.AreEqual(EnemyAIState.CombatChase, brain.CurrentState);
            Assert.AreEqual(EnemyAwarenessMath.FullAwarenessTicks, brain.Blackboard.AlertTimerTicks,
                "the port arms the shared budget so the first chase tick does not abort");
            Assert.AreEqual(45, brain.Blackboard.ShockTimerTicks, "`shok = 45` (:637)");
            Assert.AreEqual(1, brain.ShoutCalls, "`budilo()` (:639) — one shout, no SetState duplicate");

            brain.StateTimer = 50;
            brain.TickChaseBody(0);
            Assert.AreEqual(EnemyAIState.CombatChase, brain.CurrentState);
            Assert.IsFalse(brain.BudgetExhausted);
        }

        [Test]
        public void LevitationWake_ThroughSimTick_PromotesAndKeepsChasing()
        {
            (EnemyController controller, Block3ProbeBrain brain) = SpawnProbeBrain("LevTickRaider");
            controller.SetTelekineticHoldState(2, FactionType.Player, false);

            brain.SimTick(0);

            Assert.AreEqual(3, brain.FamilyState);
            Assert.AreEqual(EnemyAIState.CombatChase, brain.CurrentState);
            Assert.That(brain.Blackboard.AlertTimerTicks,
                Is.GreaterThanOrEqualTo(EnemyAwarenessMath.ChaseThresholdTicks),
                "the chase budget must clear the threshold on the wake tick");
            Assert.That(brain.Blackboard.ShockTimerTicks, Is.InRange(44, 45),
                "45 set by the wake, then decremented once by UpdatePerception in the same tick");
            Assert.AreEqual(1, brain.ShoutCalls);
        }

        [Test]
        public void ResolveAnimState_Levitated_ReturnsDerg()
        {
            (EnemyController controller, Block3ProbeBrain brain) = SpawnProbeBrain("DergRaider");

            Assert.That(brain.ResolveAnimNow(), Is.Not.EqualTo("derg"),
                "precondition: a grounded/falling raider is not derg");
            Assert.That(brain.ResolveAnimNow(), Is.EqualTo("jump"),
                "the bare fixture has no ground: the oracle's final else is jump");

            controller.SetTelekineticHoldState(2, FactionType.Player, false);
            Assert.AreEqual("derg", brain.ResolveAnimNow(),
                "`else if(levit) animState = \"derg\"` (UnitRaider.as:456-459)");

            controller.ClearTelekineticHoldState();
            Assert.AreNotEqual("derg", brain.ResolveAnimNow(),
                "released → the levitation arm no longer applies");
        }

        // ── RAID-14 / SLAV-09: attackerType == 1 hold band ─────────────────────────────────────

        [Test]
        public void MeleeHoldBand_PurePredicate_MatchesTheOracle()
        {
            Assert.IsTrue(ArmedShooterStateMath.InMeleeHoldBand(75f, 0f), "75 px is the sweet spot");
            Assert.IsTrue(ArmedShooterStateMath.InMeleeHoldBand(-75f, 79f));
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(75f, 80f), "celDY is strict < 80");
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(75f, -80f));
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(50f, 0f), "50 is not > 50");
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(100f, 0f), "100 is not < 100");
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(40f, 0f));
            Assert.IsFalse(ArmedShooterStateMath.InMeleeHoldBand(120f, 0f));

            Assert.IsTrue(ArmedShooterStateMath.ShouldEnterMeleeHold(
                ArmedShooterStateMath.Chase, hasTarget: true, 75f, 0f));
            Assert.IsFalse(ArmedShooterStateMath.ShouldEnterMeleeHold(
                ArmedShooterStateMath.Chase, hasTarget: false, 75f, 0f),
                "entry requires a committed celUnit");
            Assert.IsFalse(ArmedShooterStateMath.ShouldEnterMeleeHold(
                ArmedShooterStateMath.Hold, hasTarget: true, 75f, 0f),
                "entering is only from state 3");

            Assert.IsFalse(ArmedShooterStateMath.ShouldExitMeleeHold(75f));
            Assert.IsFalse(ArmedShooterStateMath.ShouldExitMeleeHold(51f));
            Assert.IsFalse(ArmedShooterStateMath.ShouldExitMeleeHold(99f));
            Assert.IsTrue(ArmedShooterStateMath.ShouldExitMeleeHold(40f));
            Assert.IsTrue(ArmedShooterStateMath.ShouldExitMeleeHold(120f));
            Assert.IsTrue(ArmedShooterStateMath.ShouldExitMeleeHold(50f));
            Assert.IsTrue(ArmedShooterStateMath.ShouldExitMeleeHold(100f));
        }

        [Test]
        public void MeleeAttackerType1_EntersHoldAt75px_AndLeavesAt40And120()
        {
            (EnemyController controller, Block3ProbeBrain brain) = SpawnProbeBrain("MeleeBandRaider");
            Block3RecordingUnit target = NewRecordingUnit("MeleeBandTarget");
            Assert.AreSame(controller, brain.Controller);
            brain.AttackerTypeValue = 1;
            PutInCombatChase(brain, target);
            brain.StateTimer = 50;
            brain.Blackboard.TargetDeltaX = 75f;
            brain.Blackboard.TargetDeltaY = 0f;
            brain.Blackboard.TargetDistance = 75f;
            brain.Blackboard.TargetDistanceSq = 75f * 75f;

            brain.TickChaseBody(0);

            Assert.AreEqual(ArmedShooterStateMath.Hold, brain.FamilyState,
                "75 px |celDY| < 80 → state 4 (UnitRaider.as:990-993)");
            Assert.That(brain.StateTimer, Is.InRange(10, 19),
                "the melee hold timer is floor(rand*10)+10 (UnitRaider.as:781-784)");

            brain.Blackboard.TargetDeltaX = 40f;
            brain.Blackboard.TargetDistance = 40f;
            brain.TickChaseBody(0);
            Assert.AreEqual(ArmedShooterStateMath.Chase, brain.FamilyState,
                "40 px is outside (50, 100) → back to state 3 (:994-997)");

            brain.FamilyStateValue = ArmedShooterStateMath.Hold;
            brain.StateTimer = 50;
            brain.Blackboard.TargetDeltaX = 120f;
            brain.Blackboard.TargetDistance = 120f;
            brain.TickChaseBody(0);
            Assert.AreEqual(ArmedShooterStateMath.Chase, brain.FamilyState,
                "120 px is outside (50, 100) → back to state 3");

            // Vertical window: at 80 px the entry predicate is false, so it stays in the chase.
            brain.FamilyStateValue = ArmedShooterStateMath.Chase;
            brain.StateTimer = 50;
            brain.Blackboard.TargetDeltaX = 75f;
            brain.Blackboard.TargetDistance = 75f;
            brain.Blackboard.TargetDeltaY = 80f;
            brain.TickChaseBody(0);
            Assert.AreEqual(ArmedShooterStateMath.Chase, brain.FamilyState);
        }

        // ── RAID-15: attackerType == 0 chase speed ×1.5 ────────────────────────────────────────

        [Test]
        public void SpeedFor_MatchesTheAs3Ladder()
        {
            Assert.AreEqual(12f, ArmedShooterStateMath.SpeedFor(
                flying: false, durak: true, attackerType: 0, aware: true, aiAttack: true,
                ArmedShooterStateMath.Chase, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "durak contact attacker in a combat state closes at 1.5 × runSpeed");

            Assert.AreEqual(8f, ArmedShooterStateMath.SpeedFor(
                flying: false, durak: true, attackerType: 0, aware: false, aiAttack: false,
                ArmedShooterStateMath.Alert, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "state 2/3 base run speed for a durak raider");

            Assert.AreEqual(4f, ArmedShooterStateMath.SpeedFor(
                flying: false, durak: false, attackerType: 1, aware: true, aiAttack: true,
                ArmedShooterStateMath.Chase, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "a non-durak non-contact attacker walks");

            Assert.AreEqual(12f, ArmedShooterStateMath.SpeedFor(
                flying: false, durak: false, attackerType: 0, aware: true, aiAttack: true,
                ArmedShooterStateMath.Chase, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "`attackerType == 0 && aiSpok >= maxSpok` opens the run for a non-durak");

            Assert.AreEqual(20f, ArmedShooterStateMath.SpeedFor(
                flying: false, durak: true, attackerType: 2, aware: false, aiAttack: true,
                ArmedShooterStateMath.Charge, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "state 8 charge is 2.5 × runSpeed");

            Assert.AreEqual(4f, ArmedShooterStateMath.SpeedFor(
                flying: true, durak: false, attackerType: 0, aware: true, aiAttack: true,
                ArmedShooterStateMath.Chase, walkSpeed: 4f, runSpeed: 8f), 1e-4f,
                "a flyer skips the ground speed boost (`!flyer` guard)");
        }

        [Test]
        public void ContactAttacker_ChaseSpeed_IsOnePointFiveTimesRunSpeed()
        {
            (EnemyController controller, Block3ProbeBrain brain) =
                SpawnProbeBrain("ContactRunner", unitId: "raider1", parentId: "raider", moveSpeed: 4f);
            Block3RecordingUnit target = NewRecordingUnit("ContactRunTarget");
            Assert.AreSame(controller, brain.Controller);

            PutInCombatChase(brain, target);
            brain.StateTimer = 50;
            brain.Blackboard.TargetDeltaX = 200f;
            brain.Blackboard.TargetDeltaY = 0f;
            brain.Blackboard.TargetDistance = 300f;
            brain.Blackboard.TargetDistanceSq = 90000f;

            brain.TickChaseBody(0);

            Assert.AreEqual(8f, brain.RunSpeed, 1e-4f, "runSpeed = moveSpeed 4 × 2");
            Assert.That(brain.HorizontalCommands, Is.GreaterThan(0));
            Assert.AreEqual(8f * 1.5f, brain.LastCommandedSpeed, 1e-4f,
                "`if(attackerType == 0 && aiAttack) maxSpeed = runSpeed * 1.5` (UnitRaider.as:1017-1020)");
        }
    }
}
