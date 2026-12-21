using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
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
    /// ROBOT-08 вЂ” Thunder Head's bound turrets (<c>ttur</c>) and the transmitter
    /// (<c>transm</c> в†’ <c>transmitter</c>).
    ///
    /// <para><b>What this fixture pins, and against which AS3 line.</b> The turret's torso
    /// quarter-turn (<c>UnitThunderHead.as:211</c>), the mega pole (<c>UnitThunderTurret.as:44-45</c>),
    /// the no-body-flip rule (<c>UnitThunderTurret</c> never writes <c>vis.scaleX</c>) and the torso
    /// aim (<c>UnitTurret/ThunderTurret</c> both call <c>setCel</c>, <c>Unit.as:4707-4708</c>); the
    /// transmitter's <c>putLoc</c> mount ladder (<c>UnitTransmitter.as:38-67</c>), the shelf-box spawn
    /// (<c>Location.as:1277-1297, 2015-2018</c>) and its death debris (<c>UnitTransmitter.as:69-72</c>).
    /// </para>
    /// </summary>
    public class ThunderTurretTransmitterTask8Tests
    {
        readonly List<UnityEngine.Object> _objects = new List<UnityEngine.Object>();

        [TearDown]
        public void TearDown()
        {
            for (int i = _objects.Count - 1; i >= 0; i--)
            {
                if (_objects[i] != null) UnityEngine.Object.DestroyImmediate(_objects[i]);
            }

            _objects.Clear();
        }

        T Track<T>(T value) where T : UnityEngine.Object
        {
            _objects.Add(value);
            return value;
        }

        // в”Ђв”Ђ UnitThunderTurret: torso rotation, mega pole, no root flip в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>createTurret</c> writes <c>vis.osn.korp.rotation = param4 * 90</c>
        /// (<c>UnitThunderHead.as:211</c>). The underside rows are all <c>quarterTurns = 2</c>, so
        /// without this write twelve of the 29 turrets draw upside-upright.
        /// </summary>
        [Test]
        public void TurretConfigure_AppliesQuarterTurnsToTheBody()
        {
            var bind = new ThunderHeadRules.TurretBind(1, 420f, 402f, 2, false);
            TurretFixture fixture = MakeTurret(bind);

            Assert.AreEqual(2, fixture.Turret.QuarterTurns);
            Assert.AreEqual(180f, fixture.Turret.BodyRotationDegrees, 0.01f);

            float drawn = Mathf.Abs(Mathf.DeltaAngle(0f, fixture.Animator.transform.localEulerAngles.z));
            Assert.AreEqual(180f, drawn, 0.01f, ":211 the torso is a half turn");
        }

        /// <summary>An upper turret is <c>0</c> and must not be rotated at all.</summary>
        [Test]
        public void TurretConfigure_LeavesTheUpperRowsUpright()
        {
            var bind = new ThunderHeadRules.TurretBind(1, -850f, -340f, 0, false);
            TurretFixture fixture = MakeTurret(bind);

            Assert.AreEqual(0, fixture.Turret.QuarterTurns);
            Assert.AreEqual(0f, fixture.Turret.BodyRotationDegrees, 0.01f);
            Assert.AreEqual(0f,
                Mathf.Abs(Mathf.DeltaAngle(0f, fixture.Animator.transform.localEulerAngles.z)), 0.01f);
        }

        /// <summary>
        /// <c>mega()</c> вЂ” <c>vis.osn.pole.visible = true</c>, <c>invulner = true</c> and
        /// <c>hp = maxhp = maxhp * 10</c> (<c>UnitThunderTurret.as:44-48</c>).
        /// </summary>
        [Test]
        public void Mega_RaisesThePole_TenTimesHealth_AndInvulnerability()
        {
            var bind = new ThunderHeadRules.TurretBind(2, -610f, -340f, 0, true);
            TurretFixture fixture = MakeTurret(bind);

            Assert.IsTrue(fixture.Turret.IsMega);
            Assert.IsTrue(fixture.Turret.IsInvulnerable);
            Assert.IsTrue(fixture.Turret.IsMegaPoleVisible, "the pole is the mega tell");
            Assert.AreEqual(40000f, fixture.Turret.UnitStats.MaxHp.Value, 0.01f,
                "4000 base Г— 10");
            Assert.AreEqual(40000f, fixture.Turret.UnitStats.CurrentHp.Value, 0.01f);
        }

        /// <summary>An ordinary row has no pole until it is made mega.</summary>
        [Test]
        public void OrdinaryTurret_HasNoPole()
        {
            TurretFixture fixture = MakeTurret(new ThunderHeadRules.TurretBind(1, -850f, -340f, 0, false));

            Assert.IsFalse(fixture.Turret.IsMega);
            Assert.IsFalse(fixture.Turret.IsMegaPoleVisible);
        }

        /// <summary>
        /// <c>UnitThunderTurret</c> never writes <c>vis.scaleX</c>; the port's base
        /// <c>SetFacing</c> does, which mirrored every turret that turned to face the player.
        /// </summary>
        [Test]
        public void SetFacing_WritesTheSideButNeverMirrorsTheBody()
        {
            TurretFixture fixture = MakeTurret(new ThunderHeadRules.TurretBind(1, -850f, -340f, 0, false));

            fixture.Turret.SetFacing(-1);

            Assert.AreEqual(-1, fixture.Turret.FacingDirection,
                "storona is still read by the weapon's rigid aim");
            Assert.AreEqual(1f, fixture.Turret.transform.localScale.x, 1e-4f,
                "UnitThunderTurret.as has no vis.scaleX write");
        }

        /// <summary>
        /// <c>setCel(World.w.gg)</c> (<c>UnitThunderTurret.as:79</c>) is <c>Unit.as:4707-4708</c> вЂ”
        /// the torso plus the quarter-width lead, not the player's feet. The old code aimed at
        /// <c>player.transform.position</c>, which is the bottom of the collider.
        /// </summary>
        [Test]
        public void TickTurret_AimsAtTheTorso_NotTheFeet()
        {
            TurretFixture fixture = MakeTurret(
                new ThunderHeadRules.TurretBind(1, -850f, -340f, 0, false),
                withWeapon: true);
            Assert.That(fixture.Mount, Is.Not.Null, "precondition: ttweap1 equipped");

            fixture.Turret.SyncToHead(new Vector3(10f, 10f, 0f), new Vector2(1000f, 1000f));
            UnitController player = MakeUnit(new Vector3(12f, 10f, 0f), FactionType.Player);

            fixture.Turret.TickTurret(true, player, 5760f, 3000f, 1f / 30f);

            Vector2 aimed = GetPrivate<Vector2>(
                fixture.Mount, typeof(EnemyWeaponMount), "_aimTarget");
            Vector2 expected = EnemySensors.GetUnitAimWorld(player);

            Assert.AreEqual(expected.x, aimed.x, 1e-3f);
            Assert.AreEqual(expected.y, aimed.y, 1e-3f);
            Assert.Greater(aimed.y, player.transform.position.y,
                "the aim point is above the feet вЂ” aiming at the origin is the floor-shot bug");
        }

        /// <summary>
        /// Facing left must still aim left: the rigid arm reads <c>owner.storona</c>
        /// (<c>Weapon.as:1080</c>), which the override keeps truthful even though the body does not
        /// flip.
        /// </summary>
        [Test]
        public void TickTurret_FacingLeft_KeepsTheWeaponsStoronaTruthful()
        {
            TurretFixture fixture = MakeTurret(
                new ThunderHeadRules.TurretBind(1, -850f, -340f, 0, false),
                withWeapon: true);
            fixture.Turret.SyncToHead(new Vector3(10f, 10f, 0f), new Vector2(1000f, 1000f));
            UnitController player = MakeUnit(new Vector3(5f, 10f, 0f), FactionType.Player);

            // The mount copies OwnerFacingSign at the TOP of its tick, so the first TickTurret
            // publishes the side and the second one consumes it вЂ” the oracle's own one-frame order.
            fixture.Turret.TickTurret(true, player, 5760f, 3000f, 1f / 30f);
            fixture.Turret.TickTurret(true, player, 5760f, 3000f, 1f / 30f);

            Assert.AreEqual(-1, fixture.Turret.FacingDirection);
            Assert.AreEqual(1f, fixture.Turret.transform.localScale.x, 1e-4f);
            Assert.AreEqual(-1f, fixture.Ranged.OwnerFacingSign, 1e-4f,
                "the barrel must point left even though the body does not mirror");
        }

        // в”Ђв”Ђ UnitTransmitter.putLoc: ceiling, left, right, box в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>UnitTransmitter.as:44-48</c> вЂ” solid 50 px above and nothing under the feet: cep 1,
        /// <c>param3 -= 10</c>, frame 2, rotation 90 (Flash) and <c>fixed = true</c>.
        /// </summary>
        [Test]
        public void PutLoc_Ceiling_MovesUpTenPixels_RotatesFramesAndPins()
        {
            TransmitterFixture fixture = MakeTransmitterAt(new Vector2(200f, 200f));
            fixture.Room.tiles[5, 6].physicsType = TilePhysicsType.Wall;

            fixture.Controller.ApplyPlacement(MakePlacement());

            Assert.AreEqual(TransmitterMountKind.Ceiling, fixture.Controller.TransmitterMount);
            Assert.IsTrue(fixture.Controller.IsFixed, ":48 fixed = true");
            Assert.IsTrue(fixture.Controller.Pinned);
            Assert.AreEqual(2.10f, fixture.Controller.transform.position.y, 1e-3f,
                "200 px + the 10 px AS3 `param3 -= 10`");
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.x, 1e-3f);
            Assert.AreEqual(fixture.Sheet[1], fixture.Renderer.sprite, ":46 gotoAndStop(2)");
            Assert.AreEqual(-90f,
                Mathf.DeltaAngle(0f, fixture.Animator.transform.localEulerAngles.z), 0.01f,
                ":46 rotation 90 clockwise in Flash is -90 in Unity");
        }

        /// <summary><c>:50-56</c> вЂ” cep 2, <c>param2 -= 4</c>, frame 2, no flip, pinned.</summary>
        [Test]
        public void PutLoc_LeftWall_MovesInFourPixels()
        {
            TransmitterFixture fixture = MakeTransmitterAt(new Vector2(200f, 200f));
            fixture.Room.tiles[4, 5].physicsType = TilePhysicsType.Wall;

            fixture.Controller.ApplyPlacement(MakePlacement());

            Assert.AreEqual(TransmitterMountKind.LeftWall, fixture.Controller.TransmitterMount);
            Assert.IsTrue(fixture.Controller.IsFixed);
            Assert.AreEqual(1.96f, fixture.Controller.transform.position.x, 1e-3f,
                "200 - ((40 - 30) / 2 - 1)");
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.y, 1e-3f);
            Assert.AreEqual(fixture.Sheet[1], fixture.Renderer.sprite);
            Assert.IsFalse(fixture.Renderer.flipX);
            Assert.AreEqual(0f,
                Mathf.Abs(Mathf.DeltaAngle(0f, fixture.Animator.transform.localEulerAngles.z)), 0.01f);
        }

        /// <summary><c>:58-64</c> вЂ” cep 3, <c>param2 += 4</c>, frame 2, <c>scaleX = -1</c>, pinned.</summary>
        [Test]
        public void PutLoc_RightWall_MovesOutFourPixelsAndMirrors()
        {
            TransmitterFixture fixture = MakeTransmitterAt(new Vector2(200f, 200f));
            fixture.Room.tiles[6, 5].physicsType = TilePhysicsType.Wall;

            fixture.Controller.ApplyPlacement(MakePlacement());

            Assert.AreEqual(TransmitterMountKind.RightWall, fixture.Controller.TransmitterMount);
            Assert.IsTrue(fixture.Controller.IsFixed);
            Assert.AreEqual(2.04f, fixture.Controller.transform.position.x, 1e-3f,
                "200 + ((40 - 30) / 2 - 1)");
            Assert.AreEqual(fixture.Sheet[1], fixture.Renderer.sprite);
            Assert.IsTrue(fixture.Renderer.flipX, ":60 vis.osn.scaleX = -1");
        }

        /// <summary>
        /// The gate is "<b>nothing solid 10 px below the feet</b>". A transmitter standing on the
        /// floor keeps frame 1, no offset and вЂ” exactly as in AS3 вЂ” no <c>fixed</c>.
        /// </summary>
        [Test]
        public void PutLoc_WithGroundUnderTheFeet_IsUntouched()
        {
            TransmitterFixture fixture = MakeTransmitterAt(new Vector2(200f, 200f));
            fixture.Room.tiles[5, 4].physicsType = TilePhysicsType.Wall;
            fixture.Room.tiles[5, 6].physicsType = TilePhysicsType.Wall;

            fixture.Controller.ApplyPlacement(MakePlacement());

            Assert.AreEqual(TransmitterMountKind.Free, fixture.Controller.TransmitterMount);
            Assert.IsFalse(fixture.Controller.IsFixed);
            Assert.IsFalse(fixture.Controller.Pinned);
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.x, 1e-3f);
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.y, 1e-3f);
            Assert.AreEqual(fixture.Sheet[0], fixture.Renderer.sprite, "cep stays -1, frame 1");
        }

        /// <summary>
        /// <c>new UnitTransmitter("box")</c> sets <c>cep = 0</c> (<c>:32-36</c>): no tile ladder,
        /// frame 1 and <c>fixed = true</c>. The `transm="box"` marker is the port's carrier.
        /// </summary>
        [Test]
        public void PutLoc_ShelfBox_SkipsTheTileLadderAndPins()
        {
            TransmitterFixture fixture = MakeTransmitterAt(new Vector2(200f, 200f));
            fixture.Room.tiles[5, 6].physicsType = TilePhysicsType.Wall;

            fixture.Controller.ApplyPlacement(MakePlacement(("transm", "box")));

            Assert.AreEqual(TransmitterMountKind.Box, fixture.Controller.TransmitterMount);
            Assert.IsTrue(fixture.Controller.IsFixed);
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.x, 1e-3f,
                "cep 0 never probes, so the ceiling above is ignored");
            Assert.AreEqual(2.00f, fixture.Controller.transform.position.y, 1e-3f);
            Assert.AreEqual(fixture.Sheet[0], fixture.Renderer.sprite, "frame 1, not 2");
        }

        // в”Ђв”Ђ shelf-box spawn (Location.as:1277-1297, 2015-2018) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// A box that authors <c>transm="1"</c> and is a shelf spawns a fixed transmitter one pixel
        /// above its own top edge. 15 shipped <c>rooms_canter</c> boxes are exactly this shape.
        /// </summary>
        [Test]
        public void Populator_ShelfBoxWithTransm_SpawnsAShelfTransmitter()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(32, 32);
            MapObjectDefinition safe = MakeShelfBoxDefinition("safe");

            var template = Track(ScriptableObject.CreateInstance<RoomTemplate>());
            template.objects.Add(new ObjectSpawnData
            {
                id = "safe",
                definitionId = "safe",
                type = "box",
                definition = safe,
                tileCoord = new Vector2Int(5, 5),
                attributes = new List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "transm", value = "1" },
                },
            });

            RoomPopulator.PopulateRoom(room, template, room.difficulty);

            ObjectInstance box = room.objects.Find(o => o.objectId == "safe");
            Assert.That(box, Is.Not.Null, "precondition: the box itself was placed");

            UnitInstance transmitter = room.units.Find(u => u.unitId == "transmitter");
            Assert.That(transmitter, Is.Not.Null, "Location.as:2015-2018 createTransmitter");

            Assert.AreEqual(box.position.x, transmitter.position.x, 0.01f, "Box.X");
            Assert.AreEqual(
                TransmitterRules.ShelfTransmitterFeetY(box.position.y, box.GetApproximatePixelSize().y),
                transmitter.position.y, 0.01f,
                "Box.Y1 - 1");
            Assert.AreEqual("box", transmitter.GetAttribute("transm"),
                "cep 0 must survive into putLoc");
        }

        /// <summary>
        /// The attribute is not enough on its own: <c>Box.wall || !Box.shelf</c> is the oracle's
        /// first gate (<c>Location.as:1279-1282</c>).
        /// </summary>
        [Test]
        public void Populator_NonShelfBoxWithTransm_SpawnsNothing()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(32, 32);
            MapObjectDefinition wallProp = MakeShelfBoxDefinition("safe");
            wallProp.legacyAttributes.Add(
                new MapObjectAttributeData { key = "wall", value = "1" }); // Box.as:226

            var template = Track(ScriptableObject.CreateInstance<RoomTemplate>());
            template.objects.Add(new ObjectSpawnData
            {
                id = "safe",
                definitionId = "safe",
                type = "box",
                definition = wallProp,
                tileCoord = new Vector2Int(5, 5),
                attributes = new List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "transm", value = "1" },
                },
            });

            RoomPopulator.PopulateRoom(room, template, room.difficulty);

            Assert.IsNull(room.units.Find(u => u.unitId == "transmitter"));
        }

        // в”Ђв”Ђ death debris (UnitTransmitter.as:69-72) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary><c>expl()</c> вЂ” <c>newPart("metal", 4)</c>, on the exterminate arm only.</summary>
        [Test]
        public void TransmitterDeath_RemovedCorpse_ShedsFourMetalParts()
        {
            UnitDefinition def = MakeUnitDefinition("transmitter", 0.3f, 0.2f, 20, leavesCorpse: false);
            GameObject go = CreateBody("Transmitter", new Vector3(1f, 1f, 0f));
            var controller = go.AddComponent<TrapController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(FactionType.Raider);

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(new UnifiedTileQueryService(SyntheticRoomBuilder.BuildEmpty(20, 20)));
            controller.SetParticleEmitter(emitter);

            Assert.AreEqual(TrapKind.Transmitter, controller.Brain.Kind,
                "precondition: the id resolved to the transmitter family");

            controller.TakeDamage(1000f);

            Assert.IsTrue(controller.IsCorpseRemoved, "trup='0' removes the body");
            Assert.AreEqual(4, world.Count("metal"),
                "UnitTransmitter.as:71 вЂ” newPart(\"metal\", 4)");
        }

        [Test]
        public void TransmitterDeath_NormalCorpse_ShedsNoMetal()
        {
            UnitDefinition def = MakeUnitDefinition("transmitter", 0.3f, 0.2f, 20, leavesCorpse: true);
            GameObject go = CreateBody("Transmitter", new Vector3(1f, 1f, 0f));
            var controller = go.AddComponent<TrapController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(FactionType.Raider);

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(new UnifiedTileQueryService(SyntheticRoomBuilder.BuildEmpty(20, 20)));
            controller.SetParticleEmitter(emitter);

            controller.TakeDamage(controller.CurrentHealth);

            Assert.IsFalse(controller.IsCorpseRemoved);
            Assert.AreEqual(0, world.Count("metal"),
                "Unit.die() only calls expl() on the non-dissolving arm");
        }

        /// <summary>
        /// Task 6's data half, re-pinned here because the damage type is what makes a transmitter's
        /// pulse feel different from acid: <c>tipdam='16'</c>, <c>doop</c> and <c>mech</c>.
        /// </summary>
        [Test]
        public void ShippedTransmitterRow_IsNonLivingMechanicalNecrotic()
        {
            UnitDefinition transmitter = Resources.Load<UnitDefinition>("Units/transmitter");
            Assert.That(transmitter, Is.Not.Null, "Resources/Units/transmitter.asset");

            Assert.AreEqual(DamageType.Necrotic, transmitter.damageType, "AllData.as:1948 tipdam='16'");
            Assert.IsTrue(transmitter.isNonLiving, "UnitTransmitter.as:34 doop = true");
            Assert.IsTrue(transmitter.isMech);
            Assert.AreEqual(20, transmitter.damage, "AllData.as:1948 damage='20'");
        }

        // в”Ђв”Ђ Fixtures в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private sealed class TurretFixture
        {
            public ThunderTurretController Turret;
            public UnitAnimator Animator;
            public SpriteRenderer Renderer;
            public EnemyWeaponMount Mount;
            public RangedWeaponController Ranged;
        }

        /// <summary>
        /// A turret bound to a real <see cref="ThunderHeadController"/> (so <c>IsAlive</c> and
        /// <c>reloadDiv</c> are real), with a body view the rotation can be read off.
        /// </summary>
        private TurretFixture MakeTurret(ThunderHeadRules.TurretBind bind, bool withWeapon = false)
        {
            GameObject headGo = CreateBody("ThunderHead", new Vector3(10f, 10f, 0f));
            var head = headGo.AddComponent<ThunderHeadController>();
            UnitDefinition headDef = MakeUnitDefinition("thunderhead", 60f, 30f, 200000, leavesCorpse: true);
            head.Initialize(headDef, new UnitStats(headDef.health, 0f));
            head.SetRuntimeFaction(FactionType.Robot);

            GameObject go = CreateBody("ThunderTurret", new Vector3(10f, 10f, 0f));
            var controller = go.AddComponent<ThunderTurretController>();

            var visual = Track(new GameObject("Visual"));
            visual.transform.SetParent(go.transform, false);
            var renderer = visual.AddComponent<SpriteRenderer>();
            var animator = visual.AddComponent<UnitAnimator>();

            UnitDefinition def = MakeUnitDefinition("ttur", 0.9f, 0.9f, 4000, leavesCorpse: false);
            controller.SetVisualRenderer(renderer);
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(FactionType.Robot);

            EnemyWeaponMount mount = null;
            RangedWeaponController ranged = null;
            if (withWeapon)
            {
                WeaponDefinition weapon = MakeWeapon("ttweap1");
                var provider = new FakeWeaponProvider().Add(weapon);
                controller.SetWeaponServices(new StubProjectileFactory(), null, null, null, null, provider);
            }

            controller.Configure(head, bind, 0f);

            if (withWeapon)
            {
                mount = controller.GetWeaponMount("ttweap1");
                ranged = mount != null ? mount.Controller as RangedWeaponController : null;
            }

            return new TurretFixture
            {
                Turret = controller,
                Animator = animator,
                Renderer = renderer,
                Mount = mount,
                Ranged = ranged,
            };
        }

        private sealed class TransmitterFixture
        {
            public TrapController Controller;
            public RoomInstance Room;
            public Sprite[] Sheet;
            public SpriteRenderer Renderer;
            public UnitAnimator Animator;
        }

        /// <summary>
        /// A transmitter at an exact room-local pixel position, with a two-cell sheet and a tile
        /// query over an empty room. The fixture tests set the surrounding tiles themselves.
        /// </summary>
        private TransmitterFixture MakeTransmitterAt(Vector2 roomLocalPixels)
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(16, 16);
            GameObject go = CreateBody("Transmitter",
                new Vector3(roomLocalPixels.x / 100f, roomLocalPixels.y / 100f, 0f));

            var controller = go.AddComponent<TrapController>();

            var visual = Track(new GameObject("Visual"));
            visual.transform.SetParent(go.transform, false);
            var renderer = visual.AddComponent<SpriteRenderer>();
            var animator = visual.AddComponent<UnitAnimator>();

            Sprite[] sheet = MakeSpriteSheet();
            UnitDefinition def = MakeUnitDefinition("transmitter", 0.3f, 0.2f, 20, leavesCorpse: false);
            def.spriteSheet = sheet;
            def.spriteSheetColumns = 2;
            def.spriteSheetRows = 1;
            def.spriteDimensions = new Vector2Int(120, 120);

            renderer.sprite = sheet[0];
            controller.SetVisualRenderer(renderer);
            controller.SetTileQuery(new UnifiedTileQueryService(room));
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(FactionType.Raider);

            return new TransmitterFixture
            {
                Controller = controller,
                Room = room,
                Sheet = sheet,
                Renderer = renderer,
                Animator = animator,
            };
        }

        private UnitInstance MakePlacement(params (string key, string value)[] attributes)
        {
            var placement = new UnitInstance
            {
                attributes = new List<MapObjectAttributeData>(),
                facingDirection = 1,
            };

            for (int i = 0; i < attributes.Length; i++)
            {
                placement.attributes.Add(new MapObjectAttributeData
                {
                    key = attributes[i].key,
                    value = attributes[i].value,
                });
            }

            return placement;
        }

        private GameObject CreateBody(string name, Vector3 position)
        {
            var go = Track(new GameObject(name));
            go.transform.position = position;
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            return go;
        }

        private UnitController MakeUnit(Vector3 position, FactionType faction)
        {
            GameObject go = CreateBody("Unit", position);
            UnitDefinition def = MakeUnitDefinition("unit", 0.5f, 0.7f, 100, leavesCorpse: true);
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            controller.SetRuntimeFaction(faction);
            return controller;
        }

        private UnitDefinition MakeUnitDefinition(
            string id, float width, float height, int health, bool leavesCorpse)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = id;
            def.width = width;
            def.height = height;
            def.health = health;
            def.leavesCorpse = leavesCorpse;
            def.armor = 0;
            def.isFixed = false;
            return def;
        }

        private WeaponDefinition MakeWeapon(string id)
        {
            WeaponDefinition def = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            def.weaponId = id;
            def.weaponType = WeaponType.Internal;
            def.baseDamage = 140f;
            def.rapid = 3f;
            def.magazineSize = 30;
            def.reloadTime = 120f;
            def.vbul = "b1";
            def.soundShoot = string.Empty;
            return def;
        }

        private MapObjectDefinition MakeShelfBoxDefinition(string id)
        {
            MapObjectDefinition def = Track(ScriptableObject.CreateInstance<MapObjectDefinition>());
            def.objectId = id;
            def.family = MapObjectFamily.Furniture;
            def.defaultPlacementType = "box";
            def.size = 2;
            def.width = 2;
            def.wallMounted = false;
            return def;
        }

        private Sprite[] MakeSpriteSheet()
        {
            // Two DISTINCT sprites: a shared one would make every frame assertion vacuous.
            return new[] { MakeSprite(1), MakeSprite(2) };
        }

        private Sprite MakeSprite(byte marker)
        {
            var texture = Track(new Texture2D(8, 8, TextureFormat.RGBA32, false));
            var pixels = new Color32[64];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(marker, marker, marker, 255);
            }

            texture.SetPixels32(pixels);
            texture.Apply();

            return Track(Sprite.Create(
                texture, new Rect(0f, 0f, 8f, 8f), new Vector2(0.5f, 0.5f), 100f));
        }

        private static T GetPrivate<T>(object target, Type declaring, string name)
        {
            FieldInfo field = declaring.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"{declaring.Name}.{name} was renamed; update this fixture");
            return (T)field.GetValue(target);
        }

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
            readonly List<string> _emits = new List<string>();

            public bool Emit(string id, float x, float y) => Emit(id, x, y, null);

            public bool Emit(string id, float x, float y, ParticleSpec overrides)
            {
                _emits.Add(id);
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
                    if (string.Equals(_emits[i], id, StringComparison.Ordinal)) count++;
                }

                return count;
            }
        }
    }
}

