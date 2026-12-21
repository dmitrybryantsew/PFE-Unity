using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Core.Messages;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Combat;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Physics;
using PFE.Systems.RPG;
using PFE.Systems.RPG.Data;
using PFE.Systems.Telekinesis;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    public class TurretTask7Tests
    {
        private readonly List<UnityEngine.Object> _objects = new List<UnityEngine.Object>();
        private readonly List<IDisposable> _disposables = new List<IDisposable>();
        private IPlayerSlotContext _previousPlayerContext;

        [SetUp]
        public void SetUp()
        {
            _previousPlayerContext = SinglePlayerSlotContext.Current;
            EnemyActivity.Reset();
            DamageEventFeed.Default.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _disposables.Count - 1; i >= 0; i--) _disposables[i]?.Dispose();
            _disposables.Clear();
            for (int i = _objects.Count - 1; i >= 0; i--)
            {
                if (_objects[i] != null) UnityEngine.Object.DestroyImmediate(_objects[i]);
            }
            _objects.Clear();
            EnemyActivity.Reset();
            DamageEventFeed.Default.Clear();
            SinglePlayerSlotContext.Current = _previousPlayerContext;
        }

        private T Track<T>(T value) where T : UnityEngine.Object
        {
            _objects.Add(value);
            return value;
        }

        private UnitDefinition MakeDefinition(
            string id,
            int health = 100,
            bool fixedOnMount = false,
            int xpReward = 0,
            FactionType faction = FactionType.Robot,
            bool mechanical = false,
            float ear = 1f,
            float width = 0.38f,
            float height = 0.38f,
            int armor = 0,
            int magicArmor = 0,
            int armorHealth = 0,
            float armourQuality = 0f,
            float skinThickness = 0f)
        {
            var def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = id;
            def.health = health;
            def.fraction = faction;
            def.isFixed = fixedOnMount;
            def.isMechanical = mechanical;
            def.ear = ear;
            def.width = width;
            def.height = height;
            def.xpReward = xpReward;
            def.armor = armor;
            def.magicArmor = magicArmor;
            def.armorHealth = armorHealth;
            def.armourQuality = armourQuality;
            def.skinThickness = skinThickness;
            def.leavesCorpse = false;
            def.bloodType = BloodType.None;
            def.weapons = Array.Empty<WeaponChance>();
            return def;
        }

        private UnitController MakeUnit(UnitDefinition def, Vector3 position = default)
        {
            var go = Track(new GameObject("Unit_" + def.id));
            go.transform.position = position;
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            var collider = go.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(def.Width, def.Height);
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(def.fraction);
            return controller;
        }

        private UnitController MakeTurretUnit(string id, Vector3 position = default)
            => MakeUnit(MakeDefinition(id, health: 100, fixedOnMount: true), position);

        private TurretController MakeTurretController(
            string id,
            bool applyPlacement = true,
            int spawnLevel = 0,
            int xpReward = 0,
            bool fixedOnMount = true,
            FactionType faction = FactionType.Robot,
            bool mechanical = false,
            float ear = 1f)
        {
            var def = MakeDefinition(id, health: 100, fixedOnMount: fixedOnMount,
                xpReward: xpReward, faction: faction, mechanical: mechanical, ear: ear);
            var go = Track(new GameObject("Turret_" + id));
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            var collider = go.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(def.Width, def.Height);
            var controller = go.AddComponent<TurretController>();
            controller.SetSpawnLevel(spawnLevel);
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(faction);
            var brain = controller.Brain;
            Assert.That(brain, Is.Not.Null, "TurretController requires TrapBrain");
            brain.Kind = TrapKind.Turret;
            brain.AttachController(controller);
            brain.Initialize(null, null);
            if (applyPlacement)
            {
                controller.ApplyPlacement(MakePlacementInstance());
            }
            return controller;
        }

        private static UnitInstance MakePlacementInstance(params (string key, string value)[] attributes)
        {
            var instance = new UnitInstance
            {
                attributes = new List<MapObjectAttributeData>(),
                facingDirection = 1
            };
            for (int i = 0; i < attributes.Length; i++)
            {
                instance.attributes.Add(new MapObjectAttributeData
                {
                    key = attributes[i].key,
                    value = attributes[i].value
                });
            }
            return instance;
        }

        private PlayerController MakePlayer(float xp = 0f)
        {
            var go = Track(new GameObject("Player"));
            var stats = go.AddComponent<CharacterStats>();
            var curve = Track(ScriptableObject.CreateInstance<LevelCurve>());
            curve.baseHp = 100;
            curve.hpPerLevel = 15;
            curve.organHpPerLevel = 40;
            curve.baseOrganHp = 200;
            curve.xpDelta = 5000;
            curve.skillPointsPerLevel = 5;
            stats.Initialize(curve);
            var player = go.AddComponent<PlayerController>();
            var characterStatsField = typeof(PlayerController).GetField(
                "_characterStats", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(characterStatsField, Is.Not.Null);
            characterStatsField.SetValue(player, stats);
            player.Initialize(null, new UnitStats(100f, 0f));
            return player;
        }

        private (EnemyWeaponMount mount, RangedWeaponController controller) MakeRangedMount()
        {
            var def = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            def.weaponId = "test_turret_weapon";
            def.weaponType = WeaponType.Internal;
            def.baseDamage = 10;
            def.rapid = 10;
            def.magazineSize = 30;
            def.vbul = "b1";
            def.soundShoot = "";

            var go = Track(new GameObject("TestMount"));
            var mount = go.AddComponent<EnemyWeaponMount>();
            var state = new WeaponRuntimeState(def);
            var controller = new RangedWeaponController(state, null, null, null, null);
            _disposables.Add(controller);
            var field = typeof(EnemyWeaponMount).GetField(
                "_controller", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            field.SetValue(mount, controller);
            return (mount, controller);
        }

        private static void AddMountToController(TurretController controller, EnemyWeaponMount mount)
        {
            var field = typeof(EnemyController).GetField(
                "_weaponMountOrder", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            var list = field.GetValue(controller) as List<EnemyWeaponMount>;
            Assert.That(list, Is.Not.Null);
            list.Add(mount);
        }

        private sealed class RecordingUnitController : UnitController
        {
            public int DamageCalls { get; private set; }
            public float LastDamage { get; private set; }

            public override void TakeDamage(float damage)
            {
                DamageCalls++;
                LastDamage = damage;
            }
        }

        private sealed class FakeHost : ITrapModuleHost
        {
            public UnitController Controller { get; set; }
            public UnitController Player { get; set; }
            public EnemyBlackboard Blackboard { get; } = new EnemyBlackboard();
            public EnemySensors Sensors { get; } = new EnemySensors();
            public EnemyWeaponMount TurretMount { get; set; }
            public EnemyWeaponMount DamagerMount => null;
            public int FacingDirection { get; set; } = 1;
            public Vector3 Position { get; set; }
            public string UnitName => "turret";
            public bool LookedThisTick { get; set; }
            public bool Disabled { get; set; }
            public bool IsPlayerInSameRoom(UnitController player) => true;
            public bool RoomActive { get; set; } = true;
            public float Range { get; set; } = 600f;
            public float Damage { get; set; } = 35f;
            public bool Armed { get; set; } = true;
            public float WallDecay { get; set; }
            public int FireCooldown { get; set; }
            public int AttackActions { get; private set; }
            public readonly List<int> AppliedFacings = new List<int>();
            public readonly List<float> Alarms = new List<float>();
            public readonly List<string> Warnings = new List<string>();
            public readonly List<PendingDamage> Damages = new List<PendingDamage>();

            public void ApplyFacing(int direction)
            {
                FacingDirection = direction;
                Blackboard.FacingDirection = direction;
                AppliedFacings.Add(direction);
            }

            public void StopMovement() { }
            public void Budilo(float radius) => Alarms.Add(radius);
            public void SetVisible(bool visible) { }
            public bool SetVisualFrame(int frameIndex) => false;
            public void ReportDamage(PendingDamage damage) => Damages.Add(damage);

            public void ExecuteAttackAction() => AttackActions++;

            public bool TryContactAttack(UnitController target, float scale)
            {
                AttackActions++;
                return true;
            }

            public void DetonateSatchelCharge() { }
            public int ActivateLinkedDamagers(string state) => 0;
            public bool RequestReinforcement() => false;
            public int BroadcastInteraction(string variable, string action) => 0;
            public void PlaySound(string soundId) { }
            public void SetHum(string soundId, float volumeScale) { }
            public void EmitParticle(string particleId, Vector2 offsetPixels, float alpha) { }
            public void Warn(string message) => Warnings.Add(message);
            public void SetWeaponFiring(bool firing) { }
            public void AimWeaponAt(Vector2 target) { }
            public int DamagerShotsFired => 0;
            public void BeginDamagerBurst(out int count, out int interval) { count = 1; interval = 1; }
        }

        private sealed class FakeUnitDefinitions : IUnitDefinitionProvider
        {
            private readonly Dictionary<string, UnitDefinition> _byId =
                new Dictionary<string, UnitDefinition>(StringComparer.OrdinalIgnoreCase);

            public FakeUnitDefinitions Add(UnitDefinition def)
            {
                _byId[def.id] = def;
                return this;
            }

            public bool TryGetUnit(string unitId, out UnitDefinition definition)
            {
                definition = null;
                return !string.IsNullOrEmpty(unitId) && _byId.TryGetValue(unitId, out definition);
            }
        }

        private sealed class StubProjectileFactory : IProjectileFactory
        {
            public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
                float? penetrationOverride = null, float explRadiusMultiplier = 1f,
                Vector2? distExplTarget = null, bool fromWall = false, int lifetimeFramesOverride = 0) => null;

            public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
                float damage, float speed, Vector2 direction, float gravityScale = 0f) => null;

            public void Prewarm() { }
        }

        private sealed class FakeWeaponProvider : IWeaponDefinitionProvider
        {
            private readonly Dictionary<string, WeaponDefinition> _byId =
                new Dictionary<string, WeaponDefinition>(StringComparer.OrdinalIgnoreCase);

            public FakeWeaponProvider Add(WeaponDefinition def)
            {
                _byId[def.weaponId] = def;
                return this;
            }

            public bool TryGetWeapon(string weaponId, out WeaponDefinition definition)
            {
                definition = null;
                return !string.IsNullOrEmpty(weaponId) && _byId.TryGetValue(weaponId, out definition);
            }
        }

        [Test]
        public void HiddenTurretPlacements_PreserveHiddenFlag_ThroughRoomPopulatorIntoModule()
        {
            Assert.AreEqual(1, UnitVariantResolver.TurretHidden("hturret", "hidden"));
            Assert.AreEqual(2, UnitVariantResolver.TurretHidden("hturret2", "hidden2"));
            Assert.AreEqual(0, UnitVariantResolver.TurretHidden("turret", null));

            var room = SyntheticRoomBuilder.BuildEmpty(WorldConstants.ROOM_WIDTH, WorldConstants.ROOM_HEIGHT);
            var template = Track(ScriptableObject.CreateInstance<RoomTemplate>());
            var hiddenDef = Track(ScriptableObject.CreateInstance<MapObjectDefinition>());
            hiddenDef.objectId = "hturret";
            hiddenDef.family = MapObjectFamily.Unit;
            hiddenDef.defaultPlacementType = MapObjectDefinition.GenericPlacementType;
            hiddenDef.legacyAttributes.Add(new MapObjectAttributeData { key = "cid", value = "hidden" });
            hiddenDef.legacyAttributes.Add(new MapObjectAttributeData { key = "size", value = "1" });
            hiddenDef.legacyAttributes.Add(new MapObjectAttributeData { key = "wid", value = "1" });

            var hidden2Def = Track(ScriptableObject.CreateInstance<MapObjectDefinition>());
            hidden2Def.objectId = "hturret2";
            hidden2Def.family = MapObjectFamily.Unit;
            hidden2Def.defaultPlacementType = MapObjectDefinition.GenericPlacementType;
            hidden2Def.legacyAttributes.Add(new MapObjectAttributeData { key = "cid", value = "hidden2" });
            hidden2Def.legacyAttributes.Add(new MapObjectAttributeData { key = "size", value = "1" });
            hidden2Def.legacyAttributes.Add(new MapObjectAttributeData { key = "wid", value = "1" });

            template.objects.Add(new ObjectSpawnData
            {
                id = "hturret",
                definitionId = "hturret",
                type = MapObjectDefinition.GenericPlacementType,
                definition = hiddenDef,
                tileCoord = new Vector2Int(4, 23)
            });
            template.objects.Add(new ObjectSpawnData
            {
                id = "hturret2",
                definitionId = "hturret2",
                type = MapObjectDefinition.GenericPlacementType,
                definition = hidden2Def,
                tileCoord = new Vector2Int(5, 23)
            });

            var unitDefs = new FakeUnitDefinitions().Add(
                MakeDefinition("turret0", health: 46));
            RoomPopulator.PopulateRoom(room, template, room.difficulty, null, unitDefs);

            Assert.AreEqual(2, room.units.Count, "Both hidden turret placements should spawn as turret0");
            var instances = new List<UnitInstance>(room.units);
            instances.Sort((a, b) => a.position.x.CompareTo(b.position.x));

            Assert.AreEqual("turret0", instances[0].unitId);
            Assert.AreEqual("turret0", instances[1].unitId);
            Assert.AreEqual("1", MapObjectDataUtility.GetAttribute(instances[0].attributes, "hidden", null));
            Assert.AreEqual("2", MapObjectDataUtility.GetAttribute(instances[1].attributes, "hidden", null));

            for (int i = 0; i < instances.Count; i++)
            {
                var host = new FakeHost();
                var module = new TurretTrapModule(host);
                var controller = MakeTurretUnit("turret0");
                host.Controller = controller;
                module.OnPlacementApplied(instances[i]);
                Assert.AreEqual(i + 1, module.Hidden);
                Assert.AreEqual(TurretAIStateMath.Dormant, module.AIState.State);
                Assert.AreEqual(i == 0 ? 0.35f : 0f, TurretAIStateMath.VisionScale(module.AIState.State, module.Hidden));
            }
        }

        [Test]
        public void WatchState_FacingFollowsBarrelSweep_AndUnknownVisFallsBackToAll()
        {
            Assert.AreEqual(1, TurretSweepMath.FacingFromRot(-Mathf.PI / 6f));
            Assert.AreEqual(-1, TurretSweepMath.FacingFromRot(-Mathf.PI * 5f / 6f));
            Assert.AreEqual(1, TurretSweepMath.FacingFromRot(Mathf.PI * 0.5f));
            Assert.AreEqual(-1, TurretSweepMath.FacingFromRot(-Mathf.PI * 0.5f));

            var host = new FakeHost();
            host.Controller = MakeTurretUnit("turret0");
            var module = new TurretTrapModule(host);
            module.OnPlacementApplied(MakePlacementInstance());
            module.SetLadderState(TurretAIStateMath.Watch, 10);

            var sweepIndexField = typeof(TurretTrapModule).GetField(
                "_sweepIndex", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(sweepIndexField, Is.Not.Null);

            host.Blackboard.FacingDirection = -1;
            sweepIndexField.SetValue(module, 0);
            module.Tick(1);
            Assert.AreEqual(1, host.Blackboard.FacingDirection);
            Assert.That(host.AppliedFacings, Does.Contain(1));

            sweepIndexField.SetValue(module, 1);
            module.Tick(2);
            Assert.AreEqual(-1, host.Blackboard.FacingDirection);
            Assert.That(host.AppliedFacings, Does.Contain(-1));

            var unknownVisHost = new FakeHost();
            unknownVisHost.Controller = MakeTurretUnit("turret2");
            var unknownVisModule = new TurretTrapModule(unknownVisHost);
            unknownVisModule.OnPlacementApplied(MakePlacementInstance(("vis", "definitely-not-a-cone")));
            Assert.AreEqual(EnemySensors.VisionCone.All, unknownVisHost.Sensors.Cone);
            Assert.That(unknownVisHost.Warnings, Is.Not.Empty);
        }

        [Test]
        public void BossTurret_IsInvulnerable_AcquiresAbsVisTarget_AndHackVerbShutsItDown()
        {
            var boss = MakeTurretController("turret5");
            var normal = MakeTurretController("turret0");
            Assert.IsTrue(boss.IsInvulnerable);
            Assert.IsFalse(normal.IsInvulnerable);

            var player = MakePlayer();
            player.transform.position = new Vector3(5f, 0f, 0f);

            var host = new FakeHost();
            host.Controller = MakeTurretUnit("turret5");
            host.Position = Vector3.zero;
            var module = new TurretTrapModule(host);
            module.OnPlacementApplied(MakePlacementInstance());
            host.LookedThisTick = true;
            module.Tick(1);

            Assert.AreSame(player, host.Blackboard.TargetUnit);
            Assert.IsTrue(host.Blackboard.HasLineOfSight);
            Assert.IsTrue(host.Blackboard.HasLastKnownTargetPosition);
            Assert.AreEqual(TurretAIStateMath.Spotted, module.AIState.State);

            var reprogrammedHost = new FakeHost();
            var reprogrammed = MakeTurretController("turret5", applyPlacement: false);
            reprogrammed.Hack(2);
            reprogrammedHost.Controller = reprogrammed;
            var reprogrammedModule = new TurretTrapModule(reprogrammedHost);
            reprogrammedModule.OnPlacementApplied(MakePlacementInstance());
            reprogrammedHost.LookedThisTick = true;
            reprogrammedModule.Tick(1);
            Assert.IsNull(reprogrammedHost.Blackboard.TargetUnit,
                "A reprogrammed boss turret must lose its absVis targeting override");

            Assert.IsTrue(normal.Command("hack", null));
            Assert.IsTrue(normal.Brain.Disabled);
            Assert.IsFalse(normal.IsReprogrammed);

            var commandTurret = MakeTurretController("turret0");
            Assert.IsTrue(commandTurret.Command("alarma", null));
            commandTurret.Brain.SyncModule();
            Assert.AreEqual(TurretAIStateMath.Attacking, commandTurret.Brain.LampStateIndex);

            var portTurret = MakeTurretController("turret0");
            Vector3 before = portTurret.transform.position;
            Assert.IsTrue(portTurret.Command("port", "2:3"));
            Assert.AreNotEqual(before, portTurret.transform.position);
            portTurret.Brain.SyncModule();
            Assert.AreEqual(TurretAIStateMath.Spotted, portTurret.Brain.LampStateIndex);
        }

        [Test]
        public void Stun_AndEnemyActivityGates_StopTurretFire_AndFrozenBrainClearsMounts()
        {
            var host = new FakeHost();
            var controller = MakeTurretUnit("turret0");
            host.Controller = controller;
            var (mount, _) = MakeRangedMount();
            host.TurretMount = mount;

            var module = new TurretTrapModule(host);
            module.OnPlacementApplied(MakePlacementInstance());
            module.SetLadderState(TurretAIStateMath.Attacking, 5);
            var enemy = MakeUnit(MakeDefinition("raider", faction: FactionType.Raider));
            host.Blackboard.TargetUnit = enemy;
            host.Blackboard.HasLineOfSight = true;
            host.Blackboard.TargetDistance = 300f;
            host.Blackboard.TargetDeltaX = 20f;

            module.Tick(1);
            Assert.IsTrue(mount.IsFiring, "An attacking turret with sight should hold fire on its mount");

            controller.SetStun(10);
            module.Tick(2);
            Assert.IsFalse(mount.IsFiring, "A stunned turret must stop firing");
            Assert.IsFalse(mount.IsFiring);

            controller.ClearStatus();
            module.Tick(3);
            Assert.IsTrue(mount.IsFiring, "Once the stun expires the turret may fire again");

            EnemyActivity.Set(1);
            module.Tick(4);
            Assert.IsFalse(mount.IsFiring, "Enemy activity <= 1 must gate turret firing");
            EnemyActivity.Reset();

            var brainHost = new FakeHost();
            brainHost.Controller = MakeTurretUnit("turret0");
            var frozenTurret = MakeTurretController("turret0", applyPlacement: false);
            var frozenMount = MakeRangedMount().mount;
            AddMountToController(frozenTurret, frozenMount);
            frozenMount.SetFiring(true);
            EnemyActivity.Set(0);
            frozenTurret.Brain.SimTick(1);
            Assert.IsFalse(frozenMount.IsFiring, "Frozen world must clear all weapon mount firing immediately");
        }

        [Test]
        public void Otryv_DetachesFloorArmCeilingTurrets_ButBossTurretIgnoresIt()
        {
            Assert.IsFalse(TelekinesisMath.ShouldTearOffFixedUnit(75, isFixed: true));
            Assert.IsTrue(TelekinesisMath.ShouldTearOffFixedUnit(76, isFixed: true));
            Assert.IsFalse(TelekinesisMath.ShouldTearOffFixedUnit(76, isFixed: false));

            foreach (string id in new[] { "turret0", "turret2", "turret4" })
            {
                var turret = MakeTurretController(id, xpReward: 80);
                Assert.IsTrue(turret.IsFixed);
                Assert.AreEqual(80, turret.XpReward);
                turret.Otryv();
                Assert.IsFalse(turret.IsFixed, id + " should detach from its mount");
                Assert.IsTrue(turret.IsDetached);
                Assert.IsTrue(turret.Brain.Disabled);
                Assert.AreEqual(0, turret.XpReward, "otryv must consume the turret's XP reward");
                Assert.AreEqual(TurretAIStateMath.Dormant, turret.Brain.LampStateIndex);
            }

            var boss = MakeTurretController("turret5", xpReward: 120);
            Assert.IsTrue(boss.IsFixed);
            boss.Otryv();
            Assert.IsTrue(boss.IsFixed, "UnitTurret.otryv() returns immediately for tip 5");
            Assert.IsFalse(boss.IsDetached);
            Assert.IsFalse(boss.Brain.Disabled);
            Assert.AreEqual(120, boss.XpReward);
        }

        private (RecordingUnitController controller, FakeHost host, TurretTrapModule module, RoomInstance room)
            MakeOsnovaFixture(string turretId)
        {
            var room = SyntheticRoomBuilder.BuildEmpty(16, 16);
            room.tiles[2, 3].physicsType = TilePhysicsType.Wall;

            var go = Track(new GameObject("OsnovaTurret"));
            go.transform.position = new Vector3(1f, 0.8f, 0f);
            var def = MakeDefinition(turretId, health: 100, fixedOnMount: true);
            var controller = go.AddComponent<RecordingUnitController>();
            controller.Initialize(def, new UnitStats(100f, 0f));
            controller.SetTileQuery(new UnifiedTileQueryService(room));

            var host = new FakeHost { Controller = controller };
            var module = new TurretTrapModule(host);
            module.OnPlacementApplied(MakePlacementInstance());
            module.SetLadderState(TurretAIStateMath.Watch, 100);
            host.LookedThisTick = true;
            return (controller, host, module, room);
        }

        [Test]
        public void Osnova_SupportTileLossKillsFloorAndCeilingTurrets_ButNotOtherTips()
        {
            foreach (string id in new[] { "turret0", "turret4" })
            {
                var fixture = MakeOsnovaFixture(id);
                fixture.module.Tick(1);
                Assert.AreEqual(0, fixture.controller.DamageCalls, id + " should survive while its support is solid");

                fixture.room.tiles[2, 3].physicsType = TilePhysicsType.Air;
                fixture.module.Tick(2);
                Assert.AreEqual(1, fixture.controller.DamageCalls, id + " must die when its support disappears");
                Assert.AreEqual(float.MaxValue, fixture.controller.LastDamage);
            }

            foreach (string id in new[] { "turret1", "turret2", "turret3", "turret5" })
            {
                var fixture = MakeOsnovaFixture(id);
                fixture.room.tiles[2, 3].physicsType = TilePhysicsType.Air;
                fixture.module.Tick(2);
                Assert.AreEqual(0, fixture.controller.DamageCalls, id + " must not track an osnova support tile");
            }
        }

        [Test]
        public void TurretSetLevel_UsesTheTurretScalingCurve()
        {
            var def = MakeDefinition("turret0", health: 100, fixedOnMount: true,
                armor: 10, magicArmor: 5, armorHealth: 100, armourQuality: 0.5f, skinThickness: 2f);
            var go = Track(new GameObject("LevelTurret"));
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<TurretController>();
            controller.SetSpawnLevel(10);
            controller.Initialize(def, new UnitStats(def.health, 0f));

            Assert.AreEqual(10, controller.UnitLevel);
            Assert.AreEqual(300f, controller.MaxHealth, 0.001f);
            Assert.AreEqual(0.1f, controller.UnitStats.critChanceBonus, 0.0001f);
            Assert.AreEqual(4f, controller.SkinResistance, 0.001f);
            Assert.That(controller.ObservationPower, Is.InRange(8f, 12f));
            Assert.AreEqual(300f, controller.Armour.maxIntegrity, 0.001f);
            Assert.AreEqual(20f, controller.Armour.physicalRating, 0.001f);
            Assert.AreEqual(10f, controller.Armour.energyRating, 0.001f);
            Assert.AreEqual(2.2f, TurretMountMath.LevelWeaponDamageScale(10), 0.0001f);

            var weaponDef = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            weaponDef.weaponId = "turret1";
            weaponDef.weaponType = WeaponType.Internal;
            weaponDef.baseDamage = 10;
            weaponDef.rapid = 10;
            weaponDef.magazineSize = 30;
            weaponDef.vbul = "b1";
            var provider = new FakeWeaponProvider().Add(weaponDef);
            controller.SetWeaponServices(new StubProjectileFactory(), null, null, null, null, provider);
            controller.ApplyPlacement(MakePlacementInstance(("tr", "1")));

            Assert.That(controller.TurretWeaponMount, Is.Not.Null);
            var ranged = controller.TurretWeaponMount.Controller as RangedWeaponController;
            Assert.That(ranged, Is.Not.Null);
            Assert.AreEqual(2.2f, ranged.State.DamageScale, 0.001f);
            _disposables.Add(controller.TurretWeaponMount.Controller);
        }

        [Test]
        public void Turret3_IgnoresAlarm_AndBudiloNotifiesSameFactionTurrets()
        {
            var host3 = new FakeHost { Controller = MakeTurretUnit("turret3") };
            var module3 = new TurretTrapModule(host3);
            module3.OnPlacementApplied(MakePlacementInstance());
            module3.OnDamaged();
            Assert.AreEqual(TurretAIStateMath.Watch, module3.AIState.State);
            Assert.AreEqual(0, module3.AIState.Spok);

            var host0 = new FakeHost { Controller = MakeTurretUnit("turret0") };
            var module0 = new TurretTrapModule(host0);
            module0.OnPlacementApplied(MakePlacementInstance());
            module0.OnDamaged();
            Assert.AreEqual(TurretAIStateMath.Attacking, module0.AIState.State);
            Assert.AreEqual(TurretAIStateMath.SpokOnSighting, module0.AIState.Spok);

            var shouter = MakeTurretController("turret0", faction: FactionType.Robot, mechanical: true);
            var receiver = MakeTurretController("turret0", faction: FactionType.Robot, mechanical: true);
            var immune = MakeTurretController("turret3", faction: FactionType.Robot, mechanical: true);
            receiver.Brain.SyncModule();
            immune.Brain.SyncModule();
            Assert.AreEqual(TurretAIStateMath.Watch, receiver.Brain.LampStateIndex);
            Assert.AreEqual(TurretAIStateMath.Watch, immune.Brain.LampStateIndex);

            ((ITrapModuleHost)shouter.Brain).Budilo(750f);

            receiver.Brain.SyncModule();
            immune.Brain.SyncModule();
            Assert.AreEqual(TurretAIStateMath.Attacking, receiver.Brain.LampStateIndex,
                "EnemyBrain.Budilo must alarm same-faction turrets into the turret ladder");
            Assert.AreEqual(TurretAIStateMath.Watch, immune.Brain.LampStateIndex,
                "turret3 must ignore the neighbour alarm");
        }

        [Test]
        public void HackZeroParksBarrel_AndHackOneResetsToWatchAndPaysXpOnce()
        {
            var turret = MakeTurretController("turret0", applyPlacement: false, xpReward: 80);
            var weaponDef = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            weaponDef.weaponId = "turret1";
            weaponDef.weaponType = WeaponType.Internal;
            weaponDef.baseDamage = 10;
            weaponDef.rapid = 10;
            weaponDef.magazineSize = 30;
            weaponDef.vbul = "b1";
            var provider = new FakeWeaponProvider().Add(weaponDef);
            turret.SetWeaponServices(new StubProjectileFactory(), null, null, null, null, provider);
            turret.ApplyPlacement(MakePlacementInstance(("tr", "1")));
            var mount = turret.TurretWeaponMount;
            var ranged = mount.Controller as RangedWeaponController;
            Assert.That(ranged, Is.Not.Null);

            mount.SetFiring(true);
            turret.Hack(0);
            Assert.IsFalse(mount.IsFiring, "Hack(0) must stop firing");
            Assert.IsTrue(ranged.ForceRot.HasValue, "Hack(0) must park the barrel");
            Assert.AreEqual(TurretMountMath.HackParkedRot, ranged.ForceRot.Value, 0.0001f);
            Assert.IsTrue(turret.Brain.Disabled);
            Assert.IsFalse(turret.IsReprogrammed);
            _disposables.Add(mount.Controller);

            var player = MakePlayer();
            var stats = player.GetComponent<CharacterStats>();
            Assert.That(stats, Is.Not.Null);

            var second = MakeTurretController("turret0", applyPlacement: true, xpReward: 80);
            second.Brain.SyncModule();
            second.Brain.SetTurretLadderState(TurretAIStateMath.Attacking, 12);
            Assert.AreEqual(80, second.XpReward);

            second.Hack(1);
            Assert.IsTrue(second.IsReprogrammed);
            Assert.AreEqual(FactionType.Player, second.Faction);
            Assert.IsFalse(second.Brain.Disabled);
            Assert.AreEqual(0, second.XpReward);
            Assert.AreEqual(80, stats.Xp, "Hack(1) must award the turret's XP to the player");
            second.Brain.SyncModule();
            Assert.AreEqual(TurretAIStateMath.Watch, second.Brain.LampStateIndex);
            Assert.AreEqual(0, second.Brain.TurretSpok);
            Assert.IsNull(second.Brain.BlackboardTarget);

            second.Hack(1);
            Assert.AreEqual(80, stats.Xp, "Repeated Hack(1) must not pay the turret XP twice");
        }

        [Test]
        public void LevitatedMinePriority_RaisesAwarenessAndTargetsTheMinePoint()
        {
            var host = new FakeHost { Controller = MakeTurretUnit("turret0") };
            var module = new TurretTrapModule(host);
            module.OnPlacementApplied(MakePlacementInstance());
            module.SetLadderState(TurretAIStateMath.Watch, 10);

            var mineGo = Track(new GameObject("HeldMine"));
            mineGo.transform.position = new Vector3(3f, 1f, 0f);
            mineGo.AddComponent<BoxCollider2D>();
            var mine = mineGo.AddComponent<MineObject>();
            mine.Initialize("mine", 10f, 15, 1, 100f, 10);
            mine.SetTelekinesisHeld(true);

            module.Tick(1); // `aiTCh % 15 == 1` priority scan (UnitTurret.as:625-633)

            Assert.AreEqual(TurretAIStateMath.SpokOnSighting, module.AIState.Spok);
            Assert.IsTrue(host.Blackboard.HasLastKnownTargetPosition);
            Assert.AreEqual(300f, host.Blackboard.LastKnownTargetPosition.x, 0.01f);
            Assert.AreEqual(100f, host.Blackboard.LastKnownTargetPosition.y, 0.01f);
            Assert.IsNull(host.Blackboard.TargetUnit);
            Assert.IsFalse(host.Blackboard.HasLineOfSight);
        }

        [Test]
        public void HiddenShutterState_ClosesTheGunWhenDormant()
        {
            Assert.IsTrue(TurretParts.IsShutterClosed(TurretAIStateMath.Dormant));
            Assert.IsFalse(TurretParts.IsShutterClosed(TurretAIStateMath.Watch));

            var go = Track(new GameObject("TurretPresenter"));
            var presenter = go.AddComponent<TurretPartPresenter>();
            presenter.ApplyShutter(true);
            Assert.IsTrue(presenter.ShutterClosed);
            presenter.ApplyShutter(false);
            Assert.IsFalse(presenter.ShutterClosed);
        }
    }
}

