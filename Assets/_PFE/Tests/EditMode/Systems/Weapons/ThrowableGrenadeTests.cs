using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Weapons;
using PFE.Systems.Combat;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Tests.Editor.Common;
using PFE.Tests.EditMode.Systems.Map.TileCollision;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Regression tests for the 05_throwables fixes: plan-carried throwable definitions, the
    /// zero-frame throw request latch, ammo/item consumption, canonical fuse stepping, collision
    /// solidity, and explosion blast geometry.
    /// </summary>
    [TestFixture]
    public class ThrowableGrenadeTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void TearDown()
        {
            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i] != null) Object.DestroyImmediate(_created[i]);
            }
            _created.Clear();
        }

        private T Track<T>(T asset) where T : Object
        {
            _created.Add(asset);
            return asset;
        }

        private WeaponDefinition MakeThrowable(string id = "test_gren", int throwTip = 0)
        {
            var def = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            def.weaponId = id;
            def.weaponType = WeaponType.Thrown;
            def.throwTip = throwTip;
            def.rapid = 15f;
            def.fuseFrames = 75;
            def.projectileSpeed = 20f;
            def.deviation = 6f;
            def.baseDamage = 10f;
            def.explosionDamage = 150f;
            def.explRadius = 300f;
            def.damageType = DamageType.Explosive;
            def.skillLevel = 5;
            def.weaponLevel = 0;
            return def;
        }

        private sealed class FakeAmmoSource : IAmmoSource
        {
            public int Remaining;
            public int ConsumeCalls;
            public int ForcedConsumeResult = -1;

            public FakeAmmoSource(int remaining) => Remaining = remaining;

            public int GetAmmoCount(string ammoType) => Remaining;

            public int ConsumeAmmo(string ammoType, int amount)
            {
                ConsumeCalls++;
                if (ForcedConsumeResult >= 0) return ForcedConsumeResult;
                int taken = Mathf.Min(amount, Remaining);
                Remaining -= taken;
                return taken;
            }
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, $"field {name} not found on {target.GetType().Name}");
            field.SetValue(target, value);
        }

        private static void InvokePrivate(object target, string name)
        {
            MethodInfo method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, $"method {name} not found on {target.GetType().Name}");
            method.Invoke(target, null);
        }

        // ── P0-3: zero-frame throw request latch ─────────────────────────────

        [Test]
        public void ThrownWeaponController_ZeroFrameTick_KeepsPendingAttackAndThrowsOnce()
        {
            WeaponDefinition def = MakeThrowable();
            var ammo = new FakeAmmoSource(1);
            var ctrl = new ThrownWeaponController(new WeaponRuntimeState(def), ammoSource: ammo);

            ctrl.BeginAttack();
            ctrl.Tick(0.02f, Vector2.zero, Vector2.zero, new Vector2(2f, 0f));

            Assert.IsFalse(ctrl.ProcessedFlashFrame, "0.02 s * 30 = 0.6 flash frames -> none processed");
            Assert.AreEqual(0, ctrl.FlushShotPlans().Count);
            Assert.AreEqual(0, ctrl.State.TAttack);

            // The loadout keeps the attack held and retries because ProcessedFlashFrame was false.
            ctrl.Tick(0.02f, Vector2.zero, Vector2.zero, new Vector2(2f, 0f));

            Assert.IsTrue(ctrl.ProcessedFlashFrame);
            IReadOnlyList<ShotPlan> plans = ctrl.FlushShotPlans();
            Assert.AreEqual(1, plans.Count);
            Assert.AreEqual(ShotKind.ThrownObject, plans[0].Kind);
            Assert.AreSame(def, plans[0].Damage.Weapon, "the plan carries the throwable's own definition");
            Assert.AreEqual(75, plans[0].FuseFrames);
            Assert.Greater(plans[0].ThrowVelocity.sqrMagnitude, 0f);
            Assert.AreEqual(1, ammo.ConsumeCalls);
            Assert.AreEqual(0, ammo.Remaining);
            ctrl.EndAttack();
        }

        [Test]
        public void ThrownWeaponController_RejectedConsume_ProducesNoPlan()
        {
            WeaponDefinition def = MakeThrowable();
            var ammo = new FakeAmmoSource(1) { ForcedConsumeResult = 0 };
            var ctrl = new ThrownWeaponController(new WeaponRuntimeState(def), ammoSource: ammo);

            ctrl.BeginAttack();
            ctrl.Tick(1.01f / SimClock.FramesPerSecond, Vector2.zero, Vector2.zero, new Vector2(2f, 0f));

            Assert.IsTrue(ctrl.ProcessedFlashFrame);
            Assert.AreEqual(1, ammo.ConsumeCalls);
            Assert.AreEqual(0, ctrl.FlushShotPlans().Count, "a refused consume must not throw");
            Assert.AreEqual(0, ctrl.State.TAttack);
            ctrl.EndAttack();
        }

        [Test]
        public void ThrownWeaponController_SkillGate_MatchesWThrowValues()
        {
            Assert.AreEqual(0.75f, ThrownWeaponController.ResolveSkillConfidence(3, 2, lvlNoUse: false), 1e-6f);
            Assert.AreEqual(0.5f, ThrownWeaponController.ResolveSkillConfidence(3, 1, lvlNoUse: false), 1e-6f);
            Assert.AreEqual(0f, ThrownWeaponController.ResolveSkillConfidence(3, 0, lvlNoUse: false), 1e-6f);
            Assert.AreEqual(0f, ThrownWeaponController.ResolveSkillConfidence(3, 2, lvlNoUse: true), 1e-6f);
            Assert.AreEqual(1f, ThrownWeaponController.ResolveSkillConfidence(3, 3, lvlNoUse: true), 1e-6f);
            Assert.AreEqual(1f, ThrownWeaponController.ResolveSkillConfidence(3, HitAvoidance.UnknownOwnerSkillLevel, lvlNoUse: false), 1e-6f);
        }

        [Test]
        public void ThrownWeaponController_MinePlacement_EmitsMinePlanWithOwnDefinition()
        {
            WeaponDefinition def = MakeThrowable("test_mine", throwTip: 1);
            def.fuseFrames = 15;
            var ctrl = new ThrownWeaponController(new WeaponRuntimeState(def));

            ctrl.BeginAttack();
            ctrl.Tick(1.01f / SimClock.FramesPerSecond, Vector2.zero, Vector2.zero, new Vector2(2f, 0f));

            IReadOnlyList<ShotPlan> plans = ctrl.FlushShotPlans();
            Assert.AreEqual(1, plans.Count);
            Assert.AreEqual(ShotKind.Mine, plans[0].Kind);
            Assert.IsTrue(plans[0].IsMine);
            Assert.AreEqual(15, plans[0].FuseFrames);
            Assert.AreSame(def, plans[0].Damage.Weapon);
            ctrl.EndAttack();
        }

        // ── P1-4: thrown damage scaling ──────────────────────────────────────

        [Test]
        public void DamageContext_Thrown_AppliesSkillConfToExplosionOnly()
        {
            WeaponDefinition def = MakeThrowable();
            def.baseDamage = 100f;
            def.explosionDamage = 200f;

            DamageContext ctx = DamageContext.FromWeapon(
                def, weaponSkillMultiplier: 2f, thrownSkillConf: 0.5f);

            Assert.AreEqual(150f, ctx.BaseDamage, 1e-4f, "base damage keeps the halved skill bonus only");
            Assert.AreEqual(150f, ctx.ExplosionDamage, 1e-4f, "explosion damage gets the skillConf penalty");
        }

        // ── P0-1: spawner resolves the plan's weapon definition ───────────────

        [Test]
        public void ProjectileSpawner_ResolvesPlanWeapon_BeforeHeldFallback()
        {
            WeaponDefinition throwable = MakeThrowable("grenade");
            var gun = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            gun.weaponId = "rifle";
            gun.weaponType = WeaponType.Guns;
            gun.explRadius = 0f;

            var plan = new ShotPlan(
                ShotOrigin.ThrowPoint, Vector2.zero, 0f, ShotKind.ThrownObject,
                DamageContext.FromWeapon(throwable), 0, 1, ShotCues.None,
                throwVelocity: new Vector2(1f, 0f), fuseFrames: 75);

            Assert.AreSame(throwable, ProjectileSpawner.ResolvePlanWeapon(plan, gun));

            var fallbackPlan = new ShotPlan(
                ShotOrigin.HoldPoint, Vector2.zero, 0f, ShotKind.Projectile,
                default, 0, 1, ShotCues.None);

            Assert.AreSame(gun, ProjectileSpawner.ResolvePlanWeapon(fallbackPlan, gun));
        }

        [Test]
        public void ProjectileSpawner_ThrownAndMineBodies_DoNotReadCurrentDef()
        {
            string source = SourceLint.ReadStripped("Systems/Weapons/ProjectileSpawner.cs");
            string thrown = SourceLint.MethodBody(source, "private void SpawnThrownObject(ShotPlan plan)");
            string mine = SourceLint.MethodBody(source, "private void SpawnMineOrDetonate(ShotPlan plan)");

            Assert.That(thrown, Does.Not.Contain("_currentDef"));
            Assert.That(mine, Does.Not.Contain("_currentDef"));
            Assert.That(thrown, Does.Contain("ResolvePlanDefinition(plan)"));
            Assert.That(mine, Does.Contain("ResolvePlanDefinition(plan)"));
        }

        [Test]
        public void PlayerWeaponLoadout_TickThrowWeapon_RetriesOnZeroFrameTick_AndDisposesThrowSlot()
        {
            string source = SourceLint.ReadStripped("Systems/Weapons/PlayerWeaponLoadout.cs");
            string tick = SourceLint.MethodBody(source, "private void TickThrowWeapon()");
            Assert.That(tick, Does.Contain("ProcessedFlashFrame"));
            Assert.That(tick, Does.Contain("_throwRequested = true"));

            string destroy = SourceLint.MethodBody(source, "private void OnDestroy()");
            Assert.That(destroy, Does.Contain("_throwController?.Dispose()"));
        }

        // ── P1-5: explosion geometry / collision solidity ────────────────────

        [Test]
        public void ExplosionBlastRules_PerTargetRadius_Catch_KnockScale_AndGasCatches()
        {
            Assert.AreEqual(330f, ExplosionBlastRules.PerTargetRadius(300f, 30f), 1e-5f);
            Assert.IsTrue(ExplosionBlastRules.Catches(329f, 330f));
            Assert.IsFalse(ExplosionBlastRules.Catches(330f, 330f));
            Assert.IsFalse(ExplosionBlastRules.Catches(0f, 0f));
            Assert.AreEqual(1f, ExplosionBlastRules.KnockScale(0f, 300f), 1e-5f);
            Assert.AreEqual(0.2f, ExplosionBlastRules.KnockScale(300f, 300f), 1e-5f);
            Assert.IsFalse(ExplosionPulseRules.GasCatches(3, targetIsGrounded: false));
            Assert.IsTrue(ExplosionPulseRules.GasCatches(3, targetIsGrounded: true));
            Assert.IsTrue(ExplosionPulseRules.GasCatches(2, targetIsGrounded: false));
        }

        [Test]
        public void TileCollisionMath_IsSolidAt_ExcludesGrateAndGhostWall()
        {
            var room = new RoomInstance { width = 2, height = 1, tiles = new TileData[2, 1] };
            room.tiles[0, 0] = new TileData { gridPosition = new Vector2Int(0, 0), physicsType = TilePhysicsType.Wall };
            room.tiles[1, 0] = new TileData { gridPosition = new Vector2Int(1, 0), physicsType = TilePhysicsType.Wall, levelTwoSolid = true };

            Assert.IsTrue(TileCollisionMath.IsSolidAt(room, new Vector2Int(0, 0)));
            Assert.IsFalse(TileCollisionMath.IsSolidAt(room, new Vector2Int(1, 0)),
                "closed grates (phis == 2) are transparent to thrown objects");

            var ghostRoom = new RoomInstance { width = 1, height = 1, tiles = new TileData[1, 1] };
            ghostRoom.tiles[0, 0] = new TileData
            {
                gridPosition = new Vector2Int(0, 0),
                physicsType = TilePhysicsType.Wall,
                ghostWallSeconds = 5f,
            };
            Assert.IsFalse(TileCollisionMath.IsSolidAt(ghostRoom, new Vector2Int(0, 0)));
        }

        // ── P0-2 / P1-3: thrown object registration and canonical fuse ───────

        [Test]
        public void ThrownObject_WithRoom_Registers_ZerosVelocity_AndFuseExpiresAt72Ticks()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(20, 100);
            var query = new UnifiedTileQueryService(room);

            GameObject go = Track(new GameObject("ThrownObjectTest"));
            go.transform.position = new Vector3(1f, 38f, 0f);
            var rb = go.AddComponent<Rigidbody2D>();
            go.AddComponent<CircleCollider2D>();
            var obj = go.AddComponent<ThrownObject>();
            InvokePrivate(obj, "Awake");

            rb.linearVelocity = new Vector2(25f, 25f);
            var clock = new SimClock();
            SetPrivateField(obj, "_simLoop", new SimLoop(clock, null));
            SetPrivateField(obj, "_simClock", clock);
            obj.SetTileQuery(query);

            obj.Initialize(new Vector2(1f, 0f), fuseFrames: 75, explRadius: 1.5f);

            Assert.AreEqual(Vector2.zero, rb.linearVelocity,
                "a registered throw must not leave a free-flying kinematic velocity");
            Assert.Greater(obj.CaptureSimState(0).LifetimeRemaining, 0f);

            for (int i = 0; i < 71; i++) obj.SimTick(i);
            Assert.Greater(obj.CaptureSimState(0).LifetimeRemaining, 0f,
                "71 canonical ticks leaves one fuse frame of the 75-frame fuse");

            obj.SimTick(71);
            Assert.AreEqual(0f, obj.CaptureSimState(0).LifetimeRemaining, 1e-5f,
                "72nd canonical tick expires the fuse (explosion lead-in = 3 frames)");
            Assert.AreNotEqual(100f, obj.CaptureSimState(0).Px, "the sim moved the object");
        }

        [Test]
        public void ThrownObject_WithoutSim_ZeroesVelocityAndDisablesCollider()
        {
            LogAssert.Expect(LogType.Warning, new Regex("could not join the sim"));

            GameObject go = Track(new GameObject("ThrownNoSim"));
            var rb = go.AddComponent<Rigidbody2D>();
            var collider = go.AddComponent<CircleCollider2D>();
            var obj = go.AddComponent<ThrownObject>();
            InvokePrivate(obj, "Awake");

            rb.linearVelocity = new Vector2(10f, 0f);
            obj.Initialize(new Vector2(10f, 0f), fuseFrames: 75, explRadius: 1.5f);

            Assert.AreEqual(Vector2.zero, rb.linearVelocity,
                "an unregistered throwable must not keep flying on its kinematic body");
            Assert.IsFalse(collider.enabled);
        }

        [Test]
        public void MineObject_IntegerFuse_DetonatesOnFourthCanonicalStep()
        {
            GameObject go = Track(new GameObject("MineFuse"));
            go.AddComponent<BoxCollider2D>();
            var mine = go.AddComponent<MineObject>();
            bool returned = false;
            mine.OnReturnToPool = _ => returned = true;

            mine.Initialize("mine", explRadius: 1.8f, fuseFrames: 15, armingFrames: 0,
                sensPx: 0f, maxHp: 10, damageType: DamageType.Explosive);
            mine.Activate();

            Assert.AreEqual(4f / 30f, mine.CaptureSimState(0).LifetimeRemaining, 1e-5f,
                "15 * 0.3 truncates to 4 canonical ticks");

            for (int i = 1; i <= 3; i++)
            {
                mine.Step(1f / SimClock.FramesPerSecond);
                Assert.IsFalse(returned, $"must not detonate before the 4th canonical tick (step {i})");
            }

            mine.Step(1f / SimClock.FramesPerSecond);
            InvokePrivate(mine, "LateUpdate");

            Assert.IsTrue(returned, "4th canonical tick detonates the mine");
            Assert.IsTrue(mine.CaptureSimState(0).HasDetonated);
        }

        // ── P1-2: item consumption, stock display, held sprite ───────────────

        [Test]
        public void GameInventory_ConsumeAmmo_KeepsZeroRow_AndThrowableUsesOwnIdForStock()
        {
            var item = Track(ScriptableObject.CreateInstance<ItemDefinition>());
            item.itemId = "grenade";
            item.displayName = "Grenade";
            item.type = ItemType.Ammo;
            item.inventoryCategory = InventoryCategory.Ammo;
            item.stackSize = 10;
            item.weight = 0.1f;

            var inv = new GameInventory();
            Assert.IsTrue(inv.AddItem(item, 1));
            Assert.AreEqual(1, inv.GetAmmoCount("grenade"));
            Assert.AreEqual(1, inv.ConsumeAmmo("grenade", 1));
            Assert.AreEqual(0, inv.GetAmmoCount("grenade"));
            Assert.IsNotNull(inv.GetItem("grenade"), "AS3 getInvAmmo leaves the row at kol = 0");
            Assert.AreEqual(0, inv.GetItem("grenade").Quantity);

            WeaponDefinition def = MakeThrowable("grenade");
            var weapon = new GameWeaponInstance(def);
            Assert.AreEqual("grenade", weapon.LoadedAmmoType,
                "a throwable's stock column is keyed by its own weapon id (ammo = id)");
        }

        [Test]
        public void WeaponVisMath_HidesEmptyThrowableStock_EvenWithoutCooldown()
        {
            Assert.IsTrue(WeaponVisMath.HidesHeldSprite(WeaponType.Thrown, 0, hasAmmo: false));
            Assert.IsFalse(WeaponVisMath.HidesHeldSprite(WeaponType.Thrown, 0, hasAmmo: true));
        }
    }
}
