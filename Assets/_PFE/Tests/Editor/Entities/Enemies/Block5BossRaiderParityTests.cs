using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Units;
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.Serialization;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Security;
using PFE.Systems.Weapons;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>Minimal player-flavoured unit so <c>FindPlayerUnit</c> can resolve it from the registry.</summary>
    public sealed class Block5FakePlayerController : UnitController
    {
        public override bool IsPlayer => true;
    }

    /// <summary>Records quake particles for the BossRaider quake fixture.</summary>
    internal sealed class Block5RecordingParticleWorld : IParticleWorld
    {
        public readonly List<(string Id, float X, float Y, ParticleSpec Spec)> Emits =
            new List<(string, float, float, ParticleSpec)>();

        public bool Emit(string id, float x, float y) => Emit(id, x, y, null);

        public bool Emit(string id, float x, float y, ParticleSpec overrides)
        {
            Emits.Add((id, x, y, overrides));
            return true;
        }

        public bool Has(string id) => true;
        public IReadOnlyCollection<string> UnknownIds => Array.Empty<string>();
        public void BeginTick() { }
    }

    /// <summary>Tile query that answers only the room/origin conversion the particle adapter asks.</summary>
    internal sealed class Block5StubTileQuery : ITileQueryService
    {
        public RoomInstance RoomInstance;
        public Vector2 Origin;

        TileQueryBackend ITileQueryService.Backend => TileQueryBackend.Unified;
        RoomInstance ITileQueryService.Room => RoomInstance;
        Vector2 ITileQueryService.OriginPixel => Origin;

        bool ITileQueryService.IsSolidAt(Vector2Int tileCoord) => throw new NotSupportedException();
        bool ITileQueryService.CheckCollision(Rect boundsPx, TileQueryOptions options) => throw new NotSupportedException();
        float ITileQueryService.GetGroundHeight(Vector2 positionPx) => throw new NotSupportedException();
        bool ITileQueryService.IsOnGround(Rect boundsPx) => throw new NotSupportedException();
        bool ITileQueryService.IsOnGround(Rect boundsPx, TileQueryOptions options) => throw new NotSupportedException();
        bool ITileQueryService.TryGetSupportSpan(Rect boundsPx, TileQueryOptions options, out float supportLeftWorldPx, out float supportRightWorldPx) => throw new NotSupportedException();
        TileRaycastHit? ITileQueryService.Raycast(Vector2 originPx, Vector2 direction, float maxDistancePx) => throw new NotSupportedException();
        TileQueryFlags ITileQueryService.Classify(Vector2Int tileCoord) => throw new NotSupportedException();
        SurfaceKind ITileQueryService.ClassifySurface(Vector2Int tileCoord) => throw new NotSupportedException();
        TileMoveResult ITileQueryService.ResolveMove(in TileBox box, Vector2 delta, TileQueryFlags mask, float stepUpPixels = 0f) => throw new NotSupportedException();
        bool ITileQueryService.ApplyDamage(Vector2 positionPx, int damage, int radiusTiles) => throw new NotSupportedException();
        void ITileQueryService.NotifyTilesMutated(RectInt tileRegion) => throw new NotSupportedException();
        TileStateSnapshot[] ITileQueryService.CaptureFullState() => throw new NotSupportedException();
        void ITileQueryService.ApplyFullState(TileStateSnapshot[] snapshot) => throw new NotSupportedException();
        TileMutation[] ITileQueryService.DrainMutations() => throw new NotSupportedException();
        void ITileQueryService.ApplyMutations(TileMutation[] mutations) => throw new NotSupportedException();
    }

    internal sealed class Block5NullProjectileFactory : IProjectileFactory
    {
        public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
            float? penetrationOverride = null, float explRadiusMultiplier = 1f,
            Vector2? distExplTarget = null, bool fromWall = false, int lifetimeFramesOverride = 0)
            => null;

        public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
            float damage, float speed, Vector2 direction, float gravityScale = 0f)
            => null;

        public void Prewarm() { }
    }

    internal sealed class Block5FakeMusicService : IMusicService
    {
        public readonly List<(string Track, int Priority)> CombatClaims = new List<(string, int)>();
        public readonly List<int> Released = new List<int>();

        public void PlayAmbient(string trackId) { }
        public void PlayTrack(string trackId, int loops) { }
        public void PlayCombat(string trackId, int priority) => CombatClaims.Add((trackId, priority));
        public void ReleaseCombat(int priority) => Released.Add(priority);
        public void PlayOneShot(string trackId) { }
        public void StopAll() { }
        public float MusicVolume { get; set; } = 1f;
    }

    /// <summary>BossRaider brain with its protected state opened for the Block 5 fixtures.</summary>
    public sealed class Block5ProbeBossRaiderBrain : BossRaiderBrain
    {
        public int AiTicksValue { get => _aiTCh; set => _aiTCh = value; }
        public int ShockTicks { get => _blackboard.ShockTimerTicks; set => _blackboard.ShockTimerTicks = value; }

        public void SetBossState(int state) => _bossState = state;
        public void SetCel(float x, float y) { _celX = x; _celY = y; }
        public void SetDeltas(float dx, float dy) { _celDX = dx; _celDY = dy; }
        public void CallTickControl(int tickIndex) => TickControl(tickIndex);
        public void CallRefreshCel() => RefreshCel();
        public void CallQuake() => Quake();

        public void InvokeAttackVortexBeat()
        {
            _bossState = 5;
            _aiTCh = 5;
            _celDX = 100000f;
            _celDY = 0f;
            AttackVortex();
        }
    }

    /// <summary>BossRaider controller with a stubbed weapon table and vortex spawn seam.</summary>
    public sealed class Block5TestBossRaiderController : BossRaiderController
    {
        public WeaponDefinition Carbine;
        public WeaponDefinition Flamer;
        public bool AllowVortexSpawn = true;

        public readonly List<(string UnitId, Vector2 PixelPos, FactionType Faction)> VortexSpawns =
            new List<(string, Vector2, FactionType)>();

        protected override bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
        {
            if (Carbine != null && string.Equals(weaponId, "carbine", StringComparison.OrdinalIgnoreCase))
            {
                definition = Carbine;
                return true;
            }

            if (Flamer != null && string.Equals(weaponId, "flamer", StringComparison.OrdinalIgnoreCase))
            {
                definition = Flamer;
                return true;
            }

            definition = null;
            return false;
        }

        protected override UnitController SpawnVortexUnit(
            RoomInstance room, string unitId, Vector2 pixelPos, FactionType faction)
        {
            if (!AllowVortexSpawn) return null;

            VortexSpawns.Add((unitId, pixelPos, faction));
            return this;
        }
    }

    /// <summary>ArmedShooter brain with its emit budget/state opened for the Madfox fixture.</summary>
    public sealed class Block5ProbeShooterBrain : ArmedShooterBrain
    {
        public int FamilyStateValue { get => _familyState; set => _familyState = value; }

        public void SetStateTimer(int ticks) => _aiTCh = ticks;
        public void SetEmitCooldown(int ticks) => _emitCooldownTicks = ticks;
        public bool CallTryEmitVortex() => TryEmitVortex();
        public void CallTickAlert(int tickIndex) => TickAlert(tickIndex);
    }

    /// <summary>ArmedShooter controller with a stubbed vortex spawn seam.</summary>
    public sealed class Block5TestShooterController : ArmedShooterController
    {
        public bool AllowVortexSpawn = true;

        public readonly List<(string UnitId, Vector2 PixelPos, FactionType Faction)> VortexSpawns =
            new List<(string, Vector2, FactionType)>();

        public override bool TryReplic(ReplicKind kind) => false;

        protected override UnitController SpawnVortexUnit(
            RoomInstance room, string unitId, Vector2 pixelPos, FactionType faction)
        {
            if (!AllowVortexSpawn) return null;

            VortexSpawns.Add((unitId, pixelPos, faction));
            return this;
        }
    }

    /// <summary>
    /// Block 5 of the raider parity pass — the BossRaider's scaled max HP and global-difficulty boost
    /// (RAID-19), unconditional player tracking and invulnerability gate (RAID-20), stun/freeze/music
    /// (RAID-21), and the vortex/quake emits shared with Madfox (RAID-13 / RAID-22).
    /// </summary>
    [TestFixture]
    public sealed class Block5BossRaiderParityTests
    {
        private readonly List<UnityEngine.Object> _created = new List<UnityEngine.Object>();

        [SetUp]
        public void SetUp()
        {
            GlobalDifficulty.Seed(GlobalDifficulty.Default);
            EnemyActivity.Reset();
            CameraFollow.ResetQuakeForTests();
        }

        [TearDown]
        public void TearDown()
        {
            GlobalDifficulty.ResetForTests();
            EnemyActivity.Reset();
            CameraFollow.ResetQuakeForTests();
            CameraFollow.ClearShowOn();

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

        private UnitDefinition NewDefinition(
            string id, FactionType faction, float health, float damage = 10f,
            float width = 0.5f, float height = 0.7f, string parentId = null)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = id;
            def.parentId = parentId;
            def.fraction = faction;
            def.health = (int)health;
            def.damage = (int)damage;
            def.width = width;
            def.height = height;
            def.moveSpeed = 4f;
            def.runMultiplier = 2f;
            def.vision = 1f;
            def.ear = 1f;
            return def;
        }

        private WeaponDefinition NewGun(string id)
        {
            WeaponDefinition weapon = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            weapon.weaponId = id;
            weapon.weaponType = WeaponType.Guns;
            weapon.baseDamage = 10f;
            weapon.rapid = 10f;
            weapon.maxDurability = 150;
            weapon.magazineSize = 30;
            weapon.ammoPerShot = 1;
            weapon.reloadTime = 1f;
            weapon.skillLevel = 2;
            weapon.weaponLevel = 0;
            return weapon;
        }

        private (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain)
            SpawnBoss(
                string name, float defHealth = 2000f, float defDamage = 19f,
                float statsHp = 2000f, bool withWeapon = false, float height = 1.2f)
        {
            UnitDefinition def = NewDefinition(
                "bossraider", FactionType.Raider, defHealth, defDamage, width: 0.5f, height: height);

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();

            var brain = go.AddComponent<Block5ProbeBossRaiderBrain>();
            var controller = go.AddComponent<Block5TestBossRaiderController>();

            if (withWeapon)
            {
                controller.Carbine = NewGun("carbine");
                controller.Flamer = NewGun("flamer");
                controller.SetWeaponServices(new Block5NullProjectileFactory());
            }

            controller.Initialize(def, new UnitStats(statsHp, 0f));
            return (controller, brain);
        }

        private Block5FakePlayerController SpawnPlayer(
            UnitViewRegistry registry, string name, Vector3 worldPosition, bool invulnerable = false)
        {
            UnitDefinition def = NewDefinition(
                "littlepip", FactionType.Player, 100f, width: 0.5f, height: 0.7f);

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var player = go.AddComponent<Block5FakePlayerController>();
            player.Initialize(def, new UnitStats(100f, 0f));
            player.transform.position = worldPosition;
            player.RuntimeInvulnerable = invulnerable;
            player.AttachViewRegistries(registry, null);
            return player;
        }

        private UnitController NewTarget(string name)
        {
            UnitDefinition def = NewDefinition("block5_target", FactionType.Monster, 100f);
            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var target = go.AddComponent<UnitController>();
            target.Initialize(def, new UnitStats(100f, 0f));
            return target;
        }

        private void AttachStubRoom(UnitController controller, RoomInstance room)
        {
            controller.SetTileQuery(new Block5StubTileQuery
            {
                RoomInstance = room,
                Origin = Vector2.zero,
            });
        }

        // ── RAID-19: scaled _maxHp + global difficulty boost ──────────────────────────────────────

        [TestCase(0, 1f)]
        [TestCase(1, 1f)]
        [TestCase(2, 1f)]
        [TestCase(3, 1.2f)]
        [TestCase(4, 1.5f)]
        public void BossRaiderRules_DifficultyScale_MatchesTheOracleExactEquality(int difficulty, float expected)
        {
            Assert.AreEqual(expected, BossRaiderRules.DifficultyScale(difficulty), 1e-6f,
                "UnitBossRaider.as:116-124 — `if(globalDif == 3) 1.2; if(globalDif == 4) 1.5;`");
        }

        [Test]
        public void BossRaider_MaxHpAndQuartersFollowTheSpawnLevelScaledStats()
        {
            GlobalDifficulty.Seed(2);

            // A level-10 raiders room spawns the 2000 HP boss at 4200 HP (UnitLevelRules.HpScale).
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("ScaledBoss", defHealth: 2000f, statsHp: 4200f);
            brain.OnDefinitionAssigned();

            Assert.AreEqual(4200f, brain.MaxHp, 1e-3f,
                "RAID-19 — _maxHp must read UnitStats.MaxHp (4200), not the raw Definition.health (2000)");
            Assert.AreEqual(4200f, controller.UnitStats.MaxHp.Value, 1e-3f);

            int quarters = 0;
            brain.OnQuarterHpThreshold += q => quarters = q;

            // Raw 2000 HP quarters would fire at 1500/1000/500; the scaled 4200 quarters are
            // 3150/2100/1050/0. Start above 75% and assert nothing fires early.
            controller.UnitStats.CurrentHp.Value = 3200f;
            brain.SimTick(1);
            Assert.AreEqual(0, quarters, "3200/4200 is still above the 75% threshold (3150)");
            Assert.AreEqual(3200f / 4200f, brain.CurrentHpFraction, 1e-4f,
                "CurrentHpFraction must divide by the scaled ceiling");

            controller.UnitStats.CurrentHp.Value = 3150f;
            brain.SimTick(2);
            Assert.AreEqual(1, quarters, "3150 = 75% of 4200 — first reinforcement quarter");

            controller.UnitStats.CurrentHp.Value = 2100f;
            brain.SimTick(3);
            Assert.AreEqual(2, quarters, "2100 = 50% of 4200 — second quarter");

            controller.UnitStats.CurrentHp.Value = 1050f;
            brain.SimTick(4);
            Assert.AreEqual(3, quarters, "1050 = 25% of 4200 — third quarter");

            controller.UnitStats.CurrentHp.Value = 0f;
            brain.SimTick(5);
            Assert.AreEqual(4, quarters, "0 HP — the fourth quarter fires on the killing blow");
        }

        [TestCase(2, 1f)]
        [TestCase(3, 1.2f)]
        [TestCase(4, 1.5f)]
        public void BossRaider_GlobalDifficulty_ScalesHpMeleeAndWeaponOnceAtSpawn(
            int difficulty, float expectedScale)
        {
            GlobalDifficulty.Seed(difficulty);

            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("DifficultyBoss", defHealth: 2000f, defDamage: 19f, statsHp: 2000f,
                    withWeapon: true);
            brain.OnDefinitionAssigned();

            Assert.AreEqual(2000f * expectedScale, controller.UnitStats.MaxHp.Value, 1e-3f,
                "UnitBossRaider.as:125 — `hp = maxhp = hp * _loc3_`");
            Assert.AreEqual(2000f * expectedScale, controller.UnitStats.CurrentHp.Value, 1e-3f);
            Assert.AreEqual(2000f * expectedScale, brain.MaxHp, 1e-3f,
                "`_maxHp` must be refreshed after the difficulty multiply");
            Assert.AreEqual(19f * expectedScale, controller.MeleeDamage, 1e-3f,
                "UnitBossRaider.as:126 — `dam *= _loc3_`");
            Assert.IsNotNull(controller.WeaponMount, "precondition: the carbine mount was built");
            Assert.AreEqual(expectedScale, controller.WeaponMount.Controller.State.DamageScale, 1e-4f,
                "UnitBossRaider.as:127-130 — `currentWeapon.damage *= _loc3_`");

            // A second Initialize is a no-op for the latch: no double application.
            var stats = controller.UnitStats;
            controller.Initialize(controller.Definition, stats);
            Assert.AreEqual(2000f * expectedScale, stats.MaxHp.Value, 1e-3f,
                "the difficulty latch must prevent compounding on a second Initialize");
        }

        // ── RAID-20: unconditional setCel + invulnerable early return ─────────────────────────────

        [Test]
        public void RefreshCel_TracksThePlayerEvenWithNoSensorTarget()
        {
            (Block5TestBossRaiderController _, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("TrackingBoss");

            var registry = new UnitViewRegistry();
            brain.Controller.AttachViewRegistries(registry, null);
            Block5FakePlayerController player =
                SpawnPlayer(registry, "OccludedPlayer", new Vector3(5f, 10f, 0f));

            // The player is behind a wall: the sensor blackboard has no committed target.
            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLineOfSight = false;

            brain.AiTicksValue = 12; // decrements to 11, which hits the `aiTCh % 10 == 1` poll
            brain.CallTickControl(0);

            Vector2 expected = EnemySensors.GetUnitAimPixels(player);
            Assert.AreEqual(expected.x, brain.CelPixels.x, 1e-3f,
                "RAID-20 — setCel(gg) polls the player directly, not the sensor target");
            Assert.AreEqual(expected.y, brain.CelPixels.y, 1e-3f);
        }

        [Test]
        public void InvulnerablePlayer_EarlyReturnsAndReleasesTheBossTrigger()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("InvulnerableGateBoss", withWeapon: true);

            var registry = new UnitViewRegistry();
            controller.AttachViewRegistries(registry, null);
            SpawnPlayer(registry, "CutscenePlayer", new Vector3(5f, 0f, 0f), invulnerable: true);

            Assert.IsNotNull(controller.WeaponMount, "precondition: the boss has a weapon mount");
            controller.WeaponMount.SetFiring(true);
            Assert.IsTrue(controller.WeaponMount.IsFiring, "precondition: trigger held");

            brain.SetBossState(3);
            brain.AiTicksValue = 10;
            brain.CallTickControl(0);

            Assert.IsFalse(controller.WeaponMount.IsFiring,
                "RAID-20 — `if(loc.gg.invulner) return;` must not leave a burst trigger held");
            Assert.AreEqual(10, brain.AiTicksValue,
                "the early return sits before the aiTCh decrement (UnitBossRaider.as:302-305)");
            Assert.AreEqual(3, brain.BossState, "and before the rotation/attack ladder");
        }

        // ── RAID-21: stun, freeze trigger release, combat music ──────────────────────────────────

        [Test]
        public void Stun_IsStunnedResetsRotation_WhileShockTimerAloneDoesNot()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("StunBoss");

            brain.SetBossState(4);
            brain.AiTicksValue = 50;
            brain.ShockTicks = 10;

            brain.CallTickControl(0);
            Assert.AreEqual(4, brain.BossState,
                "RAID-21 — ShockTimerTicks is AS3 `shok`, not `stun`; it must not reset the rotation");
            Assert.AreEqual(49, brain.AiTicksValue, "normal one-tick decrement");

            controller.SetStun(5);
            Assert.IsTrue(controller.IsStunned, "precondition: the unit's status stun is armed");

            brain.CallTickControl(0);
            Assert.AreEqual(0, brain.BossState,
                "UnitBossRaider.as:294-299 — `if(stun) { aiState = 0; ... }`");
            Assert.AreEqual(2, brain.AiTicksValue,
                "`aiTCh = 3` then the same tick's `--aiTCh` leaves 2 (UnitBossRaider.as:294-320)");
        }

        [Test]
        public void FrozenBoss_ReleasesAHeldWeaponTrigger()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("FrozenBoss", withWeapon: true);

            controller.WeaponMount.SetFiring(true);
            Assert.IsTrue(controller.WeaponMount.IsFiring, "precondition: trigger held mid-burst");

            EnemyActivity.Set(EnemyActivity.Frozen);
            brain.SimTick(0);

            Assert.IsFalse(controller.WeaponMount.IsFiring,
                "RAID-21 — the enemyAct <= 0 branch must release the trigger before ticking weapons");
        }

        [Test]
        public void BossEngagesCombatMusic_AndDamageDoesNotClobberTheBossStateToAlert()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("MusicBoss");

            var fakeMusic = new Block5FakeMusicService();
            var emitter = controller.gameObject.AddComponent<UnitCombatMusicEmitter>();
            emitter.Initialize(fakeMusic, "boss_1", 10000);
            controller.SetCombatMusicEmitter(emitter);
            Assert.AreEqual(0, fakeMusic.CombatClaims.Count, "idle boss has made no combat-music claim");

            // Base EnemyBrain.OnDamaged would flip Idle -> Alert on the first hit; UnitBossRaider
            // has no alarm state, so the boss state must stay untouched.
            controller.TakeDamage(1f);
            Assert.AreEqual(EnemyAIState.Idle, brain.CurrentState,
                "RAID-21 — a hit must not push the boss into the base Alert state");
            Assert.AreEqual(0, fakeMusic.CombatClaims.Count);

            var registry = new UnitViewRegistry();
            controller.AttachViewRegistries(registry, null);
            SpawnPlayer(registry, "MusicPlayer", new Vector3(5f, 0f, 0f));

            brain.AiTicksValue = 12;
            brain.CallTickControl(0);

            Assert.AreEqual(EnemyAIState.CombatChase, brain.CurrentState,
                "acquiring the player signals the engaged state");
            Assert.AreEqual(1, fakeMusic.CombatClaims.Count,
                "RAID-21 — SyncCombatMusic engages the boss's track when the state is Engaged");
            Assert.AreEqual("boss_1", fakeMusic.CombatClaims[0].Track);
            Assert.AreEqual(10000, fakeMusic.CombatClaims[0].Priority, "bosses claim the high priority");
        }

        // ── RAID-22: boss vortex emit + quake ─────────────────────────────────────────────────────

        [Test]
        public void BossVortexEmit_DecrementsFromEight_AndStopsAtZero()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("VortexBoss", height: 1.2f);

            controller.transform.position = new Vector3(10f, 20f, 0f); // (1000, 2000) px
            AttachStubRoom(controller, new RoomInstance { height = 25 });

            Assert.AreEqual(8, brain.EmitBudget, "UnitBossRaider.as:20 — `kol_emit:* = 8`");

            // The flamer body (tr == 2) never emits (`:544` gates on `this.tr == 1`).
            brain.Variant = 2;
            brain.InvokeAttackVortexBeat();
            Assert.AreEqual(0, controller.VortexSpawns.Count, "tr == 2 cannot summon vortices");
            Assert.AreEqual(8, brain.EmitBudget);

            brain.Variant = 1;
            for (int i = 0; i < 12; i++)
            {
                brain.InvokeAttackVortexBeat();
            }

            Assert.AreEqual(8, controller.VortexSpawns.Count,
                "RAID-22 — the state-5 beat emits exactly the eight-vortex budget");
            Assert.AreEqual(0, brain.EmitBudget);

            for (int i = 0; i < controller.VortexSpawns.Count; i++)
            {
                (string unitId, Vector2 pixelPos, FactionType faction) = controller.VortexSpawns[i];
                Assert.AreEqual("vortex", unitId,
                    "UnitBossRaider.as:247 — `loc.createUnit(\"vortex\", …)`");
                Assert.AreEqual(FactionType.Raider, faction,
                    "UnitBossRaider.as:248 — `_loc1_.fraction = fraction`");
                Assert.AreEqual(1000f, pixelPos.x, 1e-3f, "X verbatim");
                Assert.AreEqual(2060f, pixelPos.y, 1e-3f,
                    "Y - scY/2 in AS3 down-Y is feetY + scY/2 in port pixels (2000 + 120/2)");
            }
        }

        [Test]
        public void BossVortexEmit_RefusedSpawnDoesNotSpendTheBudget()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("RefusedVortexBoss");

            controller.transform.position = new Vector3(10f, 20f, 0f);
            AttachStubRoom(controller, new RoomInstance { height = 25 });
            controller.AllowVortexSpawn = false;

            brain.InvokeAttackVortexBeat();

            Assert.AreEqual(0, controller.VortexSpawns.Count);
            Assert.AreEqual(8, brain.EmitBudget,
                "the budget is only decremented when SpawnVortex actually returned true");
        }

        [Test]
        public void Quake_FiresBrainEventCameraShakeAndQuakeParticle()
        {
            (Block5TestBossRaiderController controller, Block5ProbeBossRaiderBrain brain) =
                SpawnBoss("QuakeBoss");

            controller.transform.position = new Vector3(5f, 10f, 0f); // (500, 1000) px

            var world = new Block5RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(new Block5StubTileQuery
            {
                RoomInstance = new RoomInstance { height = 25 },
                Origin = Vector2.zero,
            });
            controller.SetParticleEmitter(emitter);

            float brainMagnitude = -1f;
            float cameraMagnitude = -1f;
            Action<float> brainHandler = m => brainMagnitude = m;
            Action<float> cameraHandler = m => cameraMagnitude = m;
            brain.QuakeRequested += brainHandler;
            CameraFollow.QuakeRequested += cameraHandler;
            try
            {
                brain.CallQuake();
            }
            finally
            {
                brain.QuakeRequested -= brainHandler;
                CameraFollow.QuakeRequested -= cameraHandler;
            }

            Assert.AreEqual(40f, brainMagnitude, "UnitBossRaider.as:565 — `loc.earthQuake(40)`");
            Assert.AreEqual(40f, cameraMagnitude,
                "RAID-22 — BossRaiderController subscribes QuakeRequested → CameraFollow.RequestQuake");
            Assert.AreEqual(CameraFollow.MaxQuakePixels, CameraFollow.QuakeMagnitude, 1e-4f,
                "World.as:1430-1445 clamps the camera's quake offset to ±20 px");

            Assert.AreEqual(1, world.Emits.Count, "the `quake` particle is emitted once");
            Assert.AreEqual("quake", world.Emits[0].Id,
                "UnitBossRaider.as:566 — `Emitter.emit(\"quake\", loc, …)`");
            Assert.That(world.Emits[0].X, Is.InRange(480f, 520f),
                "AS3 `X + Math.random() * 40 - 20` jitter around the boss's feet");
            Assert.AreEqual(0f, world.Emits[0].Y, 1e-3f,
                "emitted at the boss's feet (world (5,10) in a 25-tile room is AS3 local Y 0)");
        }

        // ── RAID-13: Madfox emit attribute, budget and 300-tick cooldown ──────────────────────────

        private (Block5TestShooterController controller, Block5ProbeShooterBrain brain)
            SpawnShooter(string name, string emitAttribute, bool recordVortexSpawns = true)
        {
            UnitDefinition def = NewDefinition(
                "raider8", FactionType.Raider, 80f, damage: 10f, width: 0.5f, height: 0.7f,
                parentId: "raider");

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var brain = go.AddComponent<Block5ProbeShooterBrain>();
            var controller = go.AddComponent<Block5TestShooterController>();
            controller.AllowVortexSpawn = recordVortexSpawns;

            controller.Initialize(def, new UnitStats(80f, 0f));

            var placement = new UnitInstance { unitId = "raider8", code = name + "Code" };
            if (emitAttribute != null)
            {
                placement.SetAttribute("emit", emitAttribute);
            }

            controller.ApplyPlacement(placement);
            return (controller, brain);
        }

        [Test]
        public void Madfox_ReadsEmitThree_AndSpawnsAtMostThreeVorticesWithA300TickCooldown()
        {
            (Block5TestShooterController controller, Block5ProbeShooterBrain brain) =
                SpawnShooter("Madfox", "3");

            controller.transform.position = new Vector3(10f, 5f, 0f); // (1000, 500) px
            AttachStubRoom(controller, new RoomInstance { height = 25 });

            Assert.AreEqual(3, controller.KolEmit,
                "UnitRaider.as:202-205 — Madfox's placement `emit=\"3\"` → kol_emit");
            Assert.AreEqual(3, brain.KolEmit);
            Assert.AreEqual(0, brain.EmitCooldownTicks, "emit_t starts at 0 (UnitRaider.as:99)");

            Assert.IsTrue(brain.CallTryEmitVortex(),
                "the first commit emits immediately (emit_t 0, kol_emit 3)");
            Assert.AreEqual(1, controller.VortexSpawns.Count);
            Assert.AreEqual(2, brain.KolEmit);
            Assert.AreEqual(300, brain.EmitCooldownTicks,
                "UnitRaider.as:546 — `this.emit_t = 300;`");

            (string unitId, Vector2 pixelPos, FactionType faction) = controller.VortexSpawns[0];
            Assert.AreEqual("vortex", unitId, "UnitRaider.as:543");
            Assert.AreEqual(FactionType.Raider, faction, "UnitRaider.as:544 — unit's own faction");
            Assert.AreEqual(1000f, pixelPos.x, 1e-3f);
            Assert.AreEqual(535f, pixelPos.y, 1e-3f,
                "body centre: feet 500 + 70/2 = 535 px (AS3 Y - scY/2)");

            Assert.IsFalse(brain.CallTryEmitVortex(),
                "the 300-tick cooldown blocks a second immediate summon");
            Assert.AreEqual(1, controller.VortexSpawns.Count);
            Assert.AreEqual(2, brain.KolEmit);

            brain.SimTick(0);
            Assert.AreEqual(299, brain.EmitCooldownTicks,
                "UnitRaider.as:650-653 — emit_t decrements once per control() tick");

            brain.SetEmitCooldown(0);
            Assert.IsTrue(brain.CallTryEmitVortex());
            Assert.AreEqual(2, controller.VortexSpawns.Count);
            Assert.AreEqual(1, brain.KolEmit);
            Assert.AreEqual(300, brain.EmitCooldownTicks);

            brain.SetEmitCooldown(0);
            Assert.IsTrue(brain.CallTryEmitVortex());
            Assert.AreEqual(3, controller.VortexSpawns.Count);
            Assert.AreEqual(0, brain.KolEmit);

            brain.SetEmitCooldown(0);
            Assert.IsFalse(brain.CallTryEmitVortex(),
                "a fourth summon must be refused: kol_emit is 0 (UnitRaider.as:704)");
            Assert.AreEqual(3, controller.VortexSpawns.Count);
            Assert.AreEqual(0, brain.KolEmit);
        }

        [Test]
        public void Madfox_State5Expiry_EmitsAVortexThroughTheCommittedSightingGate()
        {
            (Block5TestShooterController controller, Block5ProbeShooterBrain brain) =
                SpawnShooter("MadfoxState5", "3");

            controller.transform.position = new Vector3(10f, 5f, 0f);
            AttachStubRoom(controller, new RoomInstance { height = 25 });

            UnitController target = NewTarget("MadfoxTarget");
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.FamilyStateValue = 5; // spotted decision
            brain.SetStateTimer(0);     // aiTCh expired

            brain.CallTickAlert(0);

            Assert.AreEqual(1, controller.VortexSpawns.Count,
                "UnitRaider.as:704-707 — the state-5 expiry calls emit() before aiState = 3");
            Assert.AreEqual(2, brain.KolEmit);
            Assert.AreEqual(300, brain.EmitCooldownTicks);
            Assert.AreEqual(3, brain.FamilyStateValue, "state 5 → 3 on a committed sighting");
            Assert.AreEqual(ArmedShooterBrain.RaiderAreaTip, controller.AreaTestTip,
                "UnitRaider.as:709 — areaTestTip = \"raider\"");
        }

        [Test]
        public void ShooterWithoutEmitAttribute_HasAZeroVortexBudget()
        {
            (Block5TestShooterController controller, Block5ProbeShooterBrain brain) =
                SpawnShooter("PlainRaider", null);

            controller.transform.position = new Vector3(10f, 5f, 0f);
            AttachStubRoom(controller, new RoomInstance { height = 25 });

            Assert.AreEqual(0, controller.KolEmit);
            Assert.AreEqual(0, brain.KolEmit, "UnitRaider.as:43 — kol_emit defaults to 0");
            Assert.IsFalse(brain.CallTryEmitVortex());
            Assert.AreEqual(0, controller.VortexSpawns.Count);
        }
    }
}
