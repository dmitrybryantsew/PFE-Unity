using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-09 вЂ” the two robot bosses (<c>BossDron</c> / <c>BossUltra</c>) and the one flaky
    /// Task-2 fixture that sat at the world origin.
    ///
    /// <para>What this fixture pins, and against which AS3 line: the megadrone's living-children
    /// counter (<c>Unit.as:4384-4387</c>), its 100000-round grenade launcher
    /// (<c>UnitBossDron.as:63</c>), its 360В° overlook (<c>AllData.as:1612</c>) and facing update
    /// (<c>UnitBossDron.as:235</c>), and the body-centre death burst (<c>Unit.as:2961-2967</c>);
    /// the sentinel's live-max-HP 50 % phase and Hard shield gate (<c>UnitBossUltra.as:126, 438,
    /// 449</c>), its 100000-round <c>roboplagr</c> (<c>:98</c>), its per-slot level + difficulty
    /// weapon scaling (<c>:113-149</c>), its body-centre burst, its player-invulnerability early-out
    /// (<c>:271-274</c>), its <c>putLoc</c> aim (<c>:156-160</c>) and its <c>setNull</c> respawn
    /// reset (<c>:162-179</c>).</para>
    /// </summary>
    [TestFixture]
    public class BossRobotTask9Tests
    {
        readonly List<UnityEngine.Object> _tracked = new List<UnityEngine.Object>();

        [TearDown]
        public void TearDown()
        {
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                if (_tracked[i] != null) UnityEngine.Object.DestroyImmediate(_tracked[i]);
            }
            _tracked.Clear();

            EnemyActivity.Reset();
            GlobalDifficulty.ResetForTests();
        }

        // в”Ђв”Ђ Fixtures в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        T Track<T>(T value) where T : UnityEngine.Object
        {
            _tracked.Add(value);
            return value;
        }

        GameObject CreateBody(string name, Vector3 position)
        {
            var go = Track(new GameObject(name));
            go.transform.position = position;
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            return go;
        }

        UnitDefinition MakeDefinition(
            string id, int health = 5000, float damage = 100f, float width = 0.9f, float height = 0.9f,
            float moveSpeed = 3.7f)
        {
            var def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = id;
            def.health = health;
            def.damage = Mathf.RoundToInt(damage);
            def.width = width;
            def.height = height;
            def.moveSpeed = moveSpeed;
            def.acceleration = 2.5f;
            def.armor = 10;
            def.magicArmor = 10;
            def.weaponKrep = 1;
            def.leavesCorpse = true;
            def.fraction = FactionType.Robot;
            def.isMechanical = true;
            return def;
        }

        WeaponDefinition MakeWeapon(
            string id, WeaponType type = WeaponType.Internal, float baseDamage = 10f,
            float explosionDamage = 0f, float rapid = 10f, int throwTip = 0)
        {
            var def = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            def.weaponId = id;
            def.weaponType = type;
            def.baseDamage = baseDamage;
            def.explosionDamage = explosionDamage;
            def.explRadius = 200f;
            def.rapid = rapid;
            def.projectileSpeed = 20f;
            def.deviation = 5f;
            def.throwTip = throwTip;
            def.fuseFrames = 60;
            def.magazineSize = 0;
            def.reloadTime = 0f;
            def.soundShoot = string.Empty;
            def.soundFall = string.Empty;
            return def;
        }

        IWeaponDefinitionProvider DronWeaponProvider()
        {
            return new FakeWeaponProvider()
                .Add(MakeWeapon(BossDronBrain.WeaponRocket, WeaponType.Internal, 50f, 150f, 150f))
                .Add(MakeWeapon(BossDronBrain.WeaponGrenade, WeaponType.Thrown, 10f, 250f, 10f, throwTip: 2));
        }

        IWeaponDefinitionProvider UltraWeaponProvider()
        {
            return new FakeWeaponProvider()
                .Add(MakeWeapon(BossUltraBrain.WeaponGatling, WeaponType.Internal, 15f, 0f, 4f))
                .Add(MakeWeapon(BossUltraBrain.WeaponGatlingEnhanced, WeaponType.Internal, 18f, 0f, 4f))
                .Add(MakeWeapon(BossUltraBrain.WeaponRockets, WeaponType.Internal, 50f, 100f, 12f))
                .Add(MakeWeapon(BossUltraBrain.WeaponGas, WeaponType.Internal, 0f, 20f, 90f))
                .Add(MakeWeapon(BossUltraBrain.WeaponGrenades, WeaponType.Thrown, 10f, 140f, 15f));
        }

        UnitController MakePlainUnit(string id, Vector3 position, int health = 50)
        {
            UnitDefinition def = MakeDefinition(id, health, 10f, 0.55f, 0.7f, 2f);
            GameObject go = CreateBody(id, position);
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            return controller;
        }

        static void SetPrivate(object target, Type declaring, string name, object value)
        {
            FieldInfo field = declaring.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"{declaring.Name}.{name} was renamed; update this fixture");
            field.SetValue(target, value);
        }

        static void InvokePrivate(object target, Type declaring, string name, params object[] args)
        {
            MethodInfo method = declaring.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"{declaring.Name}.{name} was renamed; update this fixture");
            method.Invoke(target, args);
        }

        static bool IsMountVisActive(EnemyController controller, string weaponId)
        {
            EnemyWeaponMount mount = controller.GetWeaponMount(weaponId);
            Assert.That(mount, Is.Not.Null, $"{weaponId} mount missing");
            Transform vis = mount.transform.Find("vis");
            Assert.That(vis, Is.Not.Null, $"{weaponId} has no vis child");
            return vis.gameObject.activeSelf;
        }

        // в”Ђв”Ђ Data rows в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void BossRows_CarryOverlookAndUnlimitedGrenadeCount()
        {
            UnitDefinition dron = Resources.Load<UnitDefinition>("Units/bossdron");
            Assert.That(dron, Is.Not.Null, "Resources/Units/bossdron.asset must exist");
            Assert.IsTrue(dron.canOverlook, "AllData.as:1612 <param overlook='1'/>");
            Assert.AreEqual(100000, dron.grenadeCount, "UnitBossDron.as:63 kolAmmo = 100000");

            UnitDefinition ultra = Resources.Load<UnitDefinition>("Units/bossultra");
            Assert.That(ultra, Is.Not.Null, "Resources/Units/bossultra.asset must exist");
            Assert.IsTrue(ultra.canOverlook, "AllData.as:1569 <param overlook='1'/>");
            Assert.AreEqual(100000, ultra.grenadeCount, "UnitBossUltra.as:98 kolAmmo = 100000");
            Assert.AreEqual("visualUltraSentinel2", ultra.visualClassName,
                "AllData.as:1566 vclass='visualUltraSentinel2' вЂ” the only shipped Ultra visual");
        }

        // в”Ђв”Ђ BossDron в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>kolChild</c> counts the <b>living</b>: each child carries <c>mother = this</c>
        /// (<c>UnitBossDron.as:172</c>) and <c>Unit.as:4384-4387</c> runs
        /// <c>--this.mother.kolChild</c> when it dies, so killing one re-opens a spawn slot.
        /// </summary>
        [Test]
        public void BossDron_LivingChildrenCap_DecrementsOnChildDeath_AndFreesASlot()
        {
            UnitDefinition def = MakeDefinition("bossdron");
            GameObject go = CreateBody("BossDron", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossDronController>();
            var brain = go.GetComponent<BossDronBrain>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            brain.OnDefinitionAssigned();

            var children = new List<UnitController>();
            for (int i = 0; i < BossDronRules.MaxChildren; i++)
            {
                UnitController child = MakePlainUnit("dron" + (1 + i % 3), new Vector3(12f + i, 5f, 0f));
                children.Add(child);
                InvokePrivate(brain, typeof(BossDronBrain), "TrackChild", child);
            }

            Assert.AreEqual(BossDronRules.MaxChildren, brain.ChildrenSpawned,
                "five living children counted in kolChild");
            Assert.IsFalse(BossDronRules.ShouldEmitChild(0, brain.ChildrenSpawned),
                "kolChild >= kol_emit refuses the next emit");

            // Kill one child.
            children[0].TakeDamage(children[0].MaxHealth + 1000f);
            Assert.AreEqual(BossDronRules.MaxChildren - 1, brain.ChildrenSpawned,
                "Unit.as:4384-4387 вЂ” a dead child decrements mother.kolChild");
            Assert.IsTrue(BossDronRules.ShouldEmitChild(0, brain.ChildrenSpawned),
                "the freed slot lets the next emit_t expiry spawn a replacement");

            // A corpse hit must not raise Died a second time and double-decrement.
            children[0].TakeDamage(1000f);
            Assert.AreEqual(BossDronRules.MaxChildren - 1, brain.ChildrenSpawned,
                "Unit.Died fires once per death, so the counter cannot be spent twice");

            children[1].TakeDamage(children[1].MaxHealth + 1000f);
            Assert.AreEqual(BossDronRules.MaxChildren - 2, brain.ChildrenSpawned);
        }

        [Test]
        public void BossDron_IsOmnidirectional_AndFacingFollowsTheAimPoint()
        {
            UnitDefinition def = MakeDefinition("bossdron");
            GameObject go = CreateBody("BossDron", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossDronController>();
            var brain = go.GetComponent<BossDronBrain>();
            controller.Initialize(def, new UnitStats(def.health, 0f));

            Assert.IsTrue(brain.Sensors.Omnidirectional,
                "AllData.as:1612 overlook='1' вЂ” UnitBossDron sees through 360В° like the sentinel");

            UnitController target = MakePlainUnit("target", new Vector3(15f, 5f, 0f));
            brain.Blackboard.TargetUnit = target;

            // Aim refresh cadence is `aiTCh % 10 == 1` (:214): reset so the next ++ lands on 1.
            SetPrivate(brain, typeof(BossDronBrain), "_aiTCh", 0);
            InvokePrivate(brain, typeof(BossDronBrain), "TickControl");
            Assert.AreEqual(1, controller.FacingDirection,
                "UnitBossDron.as:235 вЂ” celDX > 0 в†’ storona = 1");
            Assert.Greater(brain.AimPointPixels.x, 1000f,
                "the aim point is the target's torso, right of the boss at x=1000");

            // Cross the boss to the left; the next TickControl re-aims on aiTCh == 11 and faces left.
            target.transform.position = new Vector3(5f, 5f, 0f);
            for (int i = 0; i < 10; i++)
            {
                InvokePrivate(brain, typeof(BossDronBrain), "TickControl");
            }
            Assert.AreEqual(-1, controller.FacingDirection,
                "UnitBossDron.as:235 вЂ” celDX < 0 в†’ storona = -1");
            Assert.Less(brain.AimPointPixels.x, 1000f);
        }

        [Test]
        public void BossDron_GrenadeLauncher_Has100kAmmo_AndSurvivesMoreThanFourThrows()
        {
            UnitDefinition def = MakeDefinition("bossdron");
            GameObject go = CreateBody("BossDron", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossDronController>();
            var brain = go.GetComponent<BossDronBrain>();
            controller.SetSpawnLevel(0);
            controller.SetWeaponServices(
                new StubProjectileFactory(), null, null, null, null, DronWeaponProvider());
            controller.Initialize(def, new UnitStats(def.health, 0f));
            brain.OnDefinitionAssigned();

            EnemyWeaponMount grenades = controller.GetWeaponMount(BossDronBrain.WeaponGrenade);
            Assert.That(grenades, Is.Not.Null, "drongr mount missing");
            Assert.That(grenades.Controller, Is.InstanceOf<ThrownWeaponController>());
            Assert.AreEqual(BossDronRules.GrenadeThrowAmmo, grenades.RemainingThrows,
                "UnitBossDron.as:63 kolAmmo = 100000");

            // The old default of four ran dry after four throws and stalled kolth.
            for (int i = 0; i < 60 && grenades.ShotsFired < 5; i++)
            {
                grenades.FireOnce();
                grenades.Tick(1f / 30f);
            }

            Assert.GreaterOrEqual(grenades.ShotsFired, 5,
                "drongr keeps throwing past the WThrow constructor default of four rounds");
            Assert.AreEqual(BossDronRules.GrenadeThrowAmmo - grenades.ShotsFired,
                grenades.RemainingThrows, "one round spent per throw");
        }

        [Test]
        public void BossDron_FinalDeath_BurstsAtBodyCentre()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(20, 20);
            var query = new UnifiedTileQueryService(room);
            UnitDefinition def = MakeDefinition("bossdron");

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);

            Vector3 feet = new Vector3(10f, 5f, 0f);
            GameObject go = CreateBody("BossDron", feet);
            var controller = go.AddComponent<BossDronController>();
            controller.SetParticleEmitter(emitter);
            controller.Initialize(def, new UnitStats(def.health, 0f));

            controller.TakeDamage(def.health + 1f);

            // `newPart` emits at `Y - scY/2` (Unit.as:2961-2967) вЂ” a body's half-height above the
            // feet, so the body-centre world position is feet + height/2.
            Vector3 centreWorld = feet + new Vector3(0f, def.Height * 0.5f, 0f);
            Vector2 expectedAs3 = WorldCoordinates.UnityWorldToAs3RoomLocal(
                centreWorld, query.OriginPixel, room.height);

            Assert.AreEqual(BossDronController.MetalPartsOnDeath, world.Count("metal"),
                "expl() вЂ” newPart(\"metal\", 22)");
            Assert.AreEqual(1, world.Count("baleblast"), "dropLoot() вЂ” newPart(\"baleblast\")");
            Assert.That(world.AllAt("metal", expectedAs3, 0.01f), Is.True,
                "the 22 metal parts are centred on the hull, not its feet");
            Assert.That(world.AllAt("baleblast", expectedAs3, 0.01f), Is.True,
                "the baleblast is centred on the hull too");
        }

        // в”Ђв”Ђ BossUltra в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>if(!usil &amp;&amp; hp &lt; maxhp / 2)</c> (<c>UnitBossUltra.as:438</c>) and
        /// <c>castShit</c>'s <c>hp &lt; maxhp / 2</c> (<c>:449</c>) both read the LIVE
        /// level+difficulty-scaled <c>maxhp</c>, not the unscaled 3600 row value.
        /// </summary>
        [Test]
        public void BossUltra_PhaseAndHardShieldGate_UseLiveScaledMaxHp()
        {
            GlobalDifficulty.Seed(3); // Hard в†’ 1.2
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            var brain = go.GetComponent<BossUltraBrain>();

            var stats = new UnitStats(3600f, 0f);
            controller.SetSpawnLevel(10);
            controller.SetLocationDifficulty(10);
            controller.Initialize(def, stats);

            // Base Unit.setLevel: 3600 Г— (1 + 10 Г— 0.11) = 7560; boss difficulty 1.2 в†’ 9072.
            Assert.AreEqual(9072f, stats.MaxHp.Value, 0.01f,
                "live max = 3600 * 2.1 * 1.2 on a level-10 Hard room");
            Assert.AreEqual(1320f, controller.ShieldMaxHp, 0.01f,
                "shield capacity = 500 * (1 + 10*0.12) * 1.2");
            brain.OnDefinitionAssigned();

            // Exactly half: the oracle's comparison is strict.
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.5f;
            brain.SimTick(1);
            Assert.IsFalse(brain.Usil, "hp == maxhp/2 is not < maxhp/2");
            Assert.AreEqual(1, brain.PhaseIndex);

            // Just under half of the LIVE maximum (в‰€4535 of 9072). Against the stale 3600 this
            // would still be 126 % and the phase would not fire until ~1800 HP.
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.5f - 1f;
            brain.SimTick(2);
            Assert.IsTrue(brain.Usil, "UnitBossUltra.as:438 вЂ” hp < maxhp/2 on the scaled ceiling");
            Assert.AreEqual(2, brain.PhaseIndex);
            Assert.AreEqual(controller.ShieldMaxHp * 4f, brain.ShieldHp, 0.01f,
                "UnitBossUltra.as:441 вЂ” shithp = shitMaxHp * 4");

            // castShit gate (:449-453): Hard, below half HP, empty pool, timer ready в†’ refill.
            controller.SetShieldHp(0f);
            SetPrivate(brain, typeof(BossUltraBrain), "_tShit", 0);
            SetPrivate(brain, typeof(BossUltraBrain), "_aiTCh", 0);
            SetPrivate(brain, typeof(BossUltraBrain), "_aiState", 0);
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.4f;
            brain.SimTick(3);

            Assert.AreEqual(controller.ShieldMaxHp, brain.ShieldHp, 0.01f,
                "Hard below half HP: castShit refills the capacity");
            Assert.AreEqual(BossUltraRules.ShieldRechargeTimer, brain.ShieldTimerTicks,
                "UnitBossUltra.as:453 вЂ” t_shit = 1000 after a cast");
        }

        [Test]
        public void BossUltra_Roboplagr_Has100kAmmo_AndSurvivesThe120TickBarrage()
        {
            GlobalDifficulty.Seed(2);
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            var brain = go.GetComponent<BossUltraBrain>();
            controller.SetSpawnLevel(0);
            controller.SetLocationDifficulty(0);
            controller.SetWeaponServices(
                new StubProjectileFactory(), null, null, null, null, UltraWeaponProvider());
            controller.Initialize(def, new UnitStats(def.health, 0f));
            brain.OnDefinitionAssigned();

            EnemyWeaponMount grenades = controller.GetWeaponMount(BossUltraBrain.WeaponGrenades);
            Assert.That(grenades, Is.Not.Null, "roboplagr mount missing");
            Assert.That(grenades.Controller, Is.InstanceOf<ThrownWeaponController>());
            Assert.AreEqual(BossUltraRules.GrenadeThrowAmmo, grenades.RemainingThrows,
                "UnitBossUltra.as:98 kolAmmo = 100000");

            // State 3 / attState 2 is the 120-tick grenade barrage (:344-355). `Attack` fires
            // `thWeapon.forceRot += 0.1; thWeapon.attack()` (:488-492) every tick of the beat.
            SetPrivate(brain, typeof(BossUltraBrain), "_aiState", 3);
            SetPrivate(brain, typeof(BossUltraBrain), "_attState", 2);
            SetPrivate(brain, typeof(BossUltraBrain), "_aiTCh", 120);

            for (int i = 0; i < 120; i++)
            {
                InvokePrivate(brain, typeof(BossUltraBrain), "Attack");
                grenades.Tick(1f / 30f);
            }

            Assert.Greater(grenades.ShotsFired, 4,
                "a full 120-tick barrage throws more than the old four-round default");
            Assert.AreEqual(BossUltraRules.GrenadeThrowAmmo - grenades.ShotsFired,
                grenades.RemainingThrows, "one round spent per throw");
            Assert.AreEqual(12f, brain.ForceRot, 1e-3f,
                "UnitBossUltra.as:490 вЂ” forceRot += 0.1 per tick of state 2, never reset");
        }

        [Test]
        public void BossUltra_SetLevel_ScalesMeleeAndAllFiveWeaponsPerSlot()
        {
            GlobalDifficulty.Seed(4); // Very Hard в†’ 1.5
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            controller.SetSpawnLevel(10);
            controller.SetLocationDifficulty(10);
            controller.SetWeaponServices(
                new StubProjectileFactory(), null, null, null, null, UltraWeaponProvider());
            controller.Initialize(def, new UnitStats(def.health, 0f));

            const float levelFactor = 1f + 10f * 0.07f; // 1.7
            const float difficulty = 1.5f;
            const float both = levelFactor * difficulty; // 2.55

            // `dam *= _loc3_` (:129) composes with the base level term (Unit.as:1606):
            // 12 * 1.7 * 1.5 = 30.6.
            Assert.AreEqual(12f * both, controller.MeleeDamage, 1e-3f,
                "UnitBossUltra.as:129 вЂ” contact damage scales by level AND difficulty");

            AssertWeaponScale(controller, BossUltraBrain.WeaponGatling, both, 1f,
                "robogatp: (1 + 0.07 L) * diff");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGatlingEnhanced, difficulty, 1f,
                "robogatp2: diff ONLY вЂ” AS3 never level-scales currentWeapon2");
            AssertWeaponScale(controller, BossUltraBrain.WeaponRockets, both, both,
                "robomlau2: damage and damageExpl Г— (1 + 0.07 L) * diff");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGas, both, both,
                "robogas: damage and damageExpl Г— (1 + 0.07 L) * diff");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGrenades, both, both,
                "roboplagr: thrown weapon the boss block still scales on both halves");
        }

        [Test]
        public void BossUltra_NormalLevelZero_LeavesMeleeAndWeaponScalesAtOne()
        {
            GlobalDifficulty.Seed(2);
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            controller.SetSpawnLevel(0);
            controller.SetLocationDifficulty(0);
            controller.SetWeaponServices(
                new StubProjectileFactory(), null, null, null, null, UltraWeaponProvider());
            controller.Initialize(def, new UnitStats(def.health, 0f));

            Assert.AreEqual(12f, controller.MeleeDamage, 1e-4f, "level 0 Normal is the identity");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGatling, 1f, 1f, "identity");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGatlingEnhanced, 1f, 1f, "identity");
            AssertWeaponScale(controller, BossUltraBrain.WeaponRockets, 1f, 1f, "identity");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGas, 1f, 1f, "identity");
            AssertWeaponScale(controller, BossUltraBrain.WeaponGrenades, 1f, 1f, "identity");
        }

        static void AssertWeaponScale(
            EnemyController controller, string weaponId, float expectedDamage, float expectedExplosion,
            string source)
        {
            EnemyWeaponMount mount = controller.GetWeaponMount(weaponId);
            Assert.That(mount, Is.Not.Null, $"{weaponId} mount missing");
            Assert.That(mount.Controller, Is.Not.Null, $"{weaponId} unarmed");
            Assert.AreEqual(expectedDamage, mount.Controller.State.DamageScale, 1e-3f,
                $"{weaponId} damage scale вЂ” {source}");
            Assert.AreEqual(expectedExplosion, mount.Controller.State.ExplosionDamageScale, 1e-3f,
                $"{weaponId} explosion scale вЂ” {source}");
        }

        [Test]
        public void BossUltra_InvulnerableTarget_SkipsTheDecisionHalf()
        {
            GlobalDifficulty.Seed(2);
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(10f, 5f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            var brain = go.GetComponent<BossUltraBrain>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            brain.OnDefinitionAssigned();

            UnitController target = MakePlainUnit("player", new Vector3(15f, 5f, 0f));
            target.RuntimeInvulnerable = true;
            brain.Blackboard.TargetUnit = target;

            SetPrivate(brain, typeof(BossUltraBrain), "_aiTCh", 50);
            SetPrivate(brain, typeof(BossUltraBrain), "_tShit", 300);

            brain.SimTick(1);

            Assert.AreEqual(50, brain.AiTCh,
                "UnitBossUltra.as:271-274 вЂ” an invulnerable player skips control(), timers included");
            Assert.AreEqual(300, brain.ShieldTimerTicks, "t_shit is not decremented");
            Assert.AreEqual(1, brain.PhaseIndex);

            // Positive control: once the target is vulnerable the timers drain again.
            target.RuntimeInvulnerable = false;
            brain.SimTick(2);
            Assert.AreEqual(49, brain.AiTCh, "aiTCh decrements on the vulnerable path");
            Assert.AreEqual(299, brain.ShieldTimerTicks, "t_shit decrements on the vulnerable path");
        }

        [Test]
        public void BossUltra_PutLocAim_AndSetNullRespawnReset()
        {
            GlobalDifficulty.Seed(2);
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);
            GameObject go = CreateBody("BossUltra", new Vector3(5f, 3f, 0f));
            var controller = go.AddComponent<BossUltraController>();
            var brain = go.GetComponent<BossUltraBrain>();
            var stats = new UnitStats(3600f, 0f);
            controller.SetWeaponServices(
                new StubProjectileFactory(), null, null, null, null, UltraWeaponProvider());
            controller.Initialize(def, stats);
            brain.OnDefinitionAssigned();

            // ApplyPlacement: facing -1. No tile query, so ToAs3 is world Г— 100 = (500, 300).
            controller.ApplyPlacement(new UnitInstance
            {
                facingDirection = -1,
                attributes = new List<MapObjectAttributeData>(),
            });

            // putLoc (:156-160): setCel(null, X + 200 * storona, Y - 50) в†’ (500 - 200, 300 - 50).
            Assert.AreEqual(new Vector2(300f, 250f), brain.AimPointPixels,
                "UnitBossUltra.as:159 вЂ” 200 px ahead along storona, 50 px up");

            // Halve the live HP through the live pair в†’ usil, enhanced gatling drawn, base hidden.
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.4f;
            brain.SimTick(1);
            Assert.IsTrue(brain.Usil, "phase two entered");
            Assert.IsTrue(IsMountVisActive(controller, BossUltraBrain.WeaponGatlingEnhanced),
                "UnitBossUltra.as:443 вЂ” currentWeapon2.vis.visible = true");
            Assert.IsFalse(IsMountVisActive(controller, BossUltraBrain.WeaponGatling),
                "UnitBossUltra.as:443 вЂ” currentWeapon.vis.visible = false");

            // Respawn above half HP: `activate` в†’ setNull(true) в†’ UnitBossUltra.as:162-179.
            SetPrivate(brain, typeof(BossUltraBrain), "_aiState", 2);
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.8f;
            Assert.IsTrue(controller.Command("activate", null), "the activate verb is handled");
            Assert.IsFalse(brain.Usil, "above half HP setNull clears usil (:173-175)");
            Assert.AreEqual(1, brain.PhaseIndex, "phase returns to 1 with usil = false");
            Assert.AreEqual(0, brain.AiState, "UnitBossUltra.as:172 вЂ” aiState = aiSpok = 0");
            Assert.IsTrue(IsMountVisActive(controller, BossUltraBrain.WeaponGatling),
                "currentWeapon.vis.visible = true (:176)");
            Assert.IsFalse(IsMountVisActive(controller, BossUltraBrain.WeaponGatlingEnhanced),
                "currentWeapon2.vis.visible = false (:177)");

            // Below half HP the oracle's `if(hp > maxhp/2)` refuses the reset.
            stats.CurrentHp.Value = stats.MaxHp.Value * 0.4f;
            brain.SimTick(2);
            Assert.IsTrue(brain.Usil, "re-entered phase two");
            controller.Command("activate", null);
            Assert.IsTrue(brain.Usil, "below half HP setNull leaves usil true");
            Assert.IsTrue(IsMountVisActive(controller, BossUltraBrain.WeaponGatlingEnhanced),
                "and leaves the enhanced gatling drawn");
        }

        [Test]
        public void BossUltra_FinalDeath_BurstsAtBodyCentre()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(20, 20);
            var query = new UnifiedTileQueryService(room);
            UnitDefinition def = MakeDefinition("bossultra", health: 3600, damage: 12f, width: 1f, height: 1f,
                moveSpeed: 4.5f);

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);

            Vector3 feet = new Vector3(10f, 5f, 0f);
            GameObject go = CreateBody("BossUltra", feet);
            var controller = go.AddComponent<BossUltraController>();
            controller.SetParticleEmitter(emitter);
            controller.Initialize(def, new UnitStats(def.health, 0f));

            controller.TakeDamage(def.health + 1f);

            Vector3 centreWorld = feet + new Vector3(0f, def.Height * 0.5f, 0f);
            Vector2 expectedAs3 = WorldCoordinates.UnityWorldToAs3RoomLocal(
                centreWorld, query.OriginPixel, room.height);

            Assert.AreEqual(BossUltraController.MetalPartsOnDeath, world.Count("metal"),
                "UnitBossUltra.as:151-154 вЂ” newPart(\"metal\", 22)");
            Assert.AreEqual(1, world.Count("baleblast"), "dropLoot() вЂ” newPart(\"baleblast\")");
            Assert.That(world.AllAt("metal", expectedAs3, 0.01f), Is.True,
                "the 22 debris parts are centred on the hull, not its feet");
            Assert.That(world.AllAt("baleblast", expectedAs3, 0.01f), Is.True,
                "the baleblast is centred on the hull too");
        }

        // в”Ђв”Ђ Test doubles в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private sealed class FakeWeaponProvider : IWeaponDefinitionProvider
        {
            readonly Dictionary<string, WeaponDefinition> _byId =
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

        private sealed class StubProjectileFactory : IProjectileFactory
        {
            public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
                float? penetrationOverride = null, float explRadiusMultiplier = 1f,
                Vector2? distExplTarget = null, bool fromWall = false, int lifetimeFramesOverride = 0) => null;

            public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
                float damage, float speed, Vector2 direction, float gravityScale = 0f) => null;

            public void Prewarm() { }
        }

        private sealed class RecordingParticleWorld : IParticleWorld
        {
            readonly List<(string Id, float X, float Y)> _emits = new List<(string, float, float)>();

            public bool Emit(string id, float x, float y) => Emit(id, x, y, null);

            public bool Emit(string id, float x, float y, ParticleSpec overrides)
            {
                _emits.Add((id, x, y));
                return true;
            }

            public bool Has(string id) => true;
            public IReadOnlyCollection<string> UnknownIds => Array.Empty<string>();
            public void BeginTick() { }

            public int Count(string id)
            {
                int count = 0;
                for (int i = 0; i < _emits.Count; i++)
                {
                    if (string.Equals(_emits[i].Id, id, StringComparison.Ordinal)) count++;
                }

                return count;
            }

            public bool AllAt(string id, Vector2 position, float tolerance)
            {
                bool seen = false;
                for (int i = 0; i < _emits.Count; i++)
                {
                    if (!string.Equals(_emits[i].Id, id, StringComparison.Ordinal)) continue;
                    seen = true;
                    if (Mathf.Abs(_emits[i].X - position.x) > tolerance ||
                        Mathf.Abs(_emits[i].Y - position.y) > tolerance)
                    {
                        return false;
                    }
                }

                return seen;
            }
        }
    }
}

