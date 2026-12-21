using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Units;
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using PFE.Tests.Editor.Core;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-04 вЂ” bespoke small robots (<c>vortex</c>, <c>msp</c>, <c>roller</c>/<c>roller2</c>,
    /// <c>spritebot</c>), their contact/self-destruct/explosion rules, and the <c>retdam</c>
    /// reflection path.
    /// </summary>
    [TestFixture]
    public class RobotTask4Tests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();
        private readonly List<UnitDefinition> _definitions = new List<UnitDefinition>();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _objects)
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }

            foreach (UnitDefinition def in _definitions)
            {
                if (def != null) UnityEngine.Object.DestroyImmediate(def);
            }

            _objects.Clear();
            _definitions.Clear();
            EnemyActivity.Reset();
        }

        // в”Ђв”Ђ Data / parsing в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void RetDamage_ExtrasParser_ReadsOnlyPositiveRetdam()
        {
            Assert.That(UnitExtrasParser.ParseRetDamage("<Unit><param retdam='1'/></Unit>"), Is.True,
                "AllData.as:1645/1655/1672 — retdam='1'");
            Assert.That(UnitExtrasParser.ParseRetDamage("<Unit><param retdam='0'/></Unit>"), Is.False,
                "Unit.as:1367-1370 — retdam > 0");
            Assert.That(UnitExtrasParser.ParseRetDamage("<Unit><param retdam='-1'/></Unit>"), Is.False);
            Assert.That(UnitExtrasParser.ParseRetDamage("<Unit><param/>"), Is.Null,
                "absent attribute leaves the field at its AS3 default (null = row is silent)");
            Assert.That(UnitExtrasParser.ParseRetDamage(""), Is.Null);
        }


        [Test]
        public void Assets_FlagRetDamageAndCarryMspWakeAnimationRows()
        {
            UnitDefinition vortex = Resources.Load<UnitDefinition>("Units/vortex");
            UnitDefinition roller = Resources.Load<UnitDefinition>("Units/roller");
            UnitDefinition roller2 = Resources.Load<UnitDefinition>("Units/roller2");
            UnitDefinition msp = Resources.Load<UnitDefinition>("Units/msp");
            UnitDefinition spritebot = Resources.Load<UnitDefinition>("Units/spritebot");

            Assert.That(vortex, Is.Not.Null);
            Assert.That(roller, Is.Not.Null);
            Assert.That(roller2, Is.Not.Null);
            Assert.That(msp, Is.Not.Null);
            Assert.That(spritebot, Is.Not.Null);

            Assert.That(vortex.retDamage, Is.True);
            Assert.That(roller.retDamage, Is.True);
            Assert.That(roller2.retDamage, Is.True);
            Assert.That(msp.retDamage, Is.False);
            Assert.That(spritebot.retDamage, Is.False);

            Assert.That(msp.animations.stay.length, Is.EqualTo(1), "frame 1 = stay");
            Assert.That(msp.animations.stay.firstFrame, Is.EqualTo(0));
            Assert.That(msp.animations.wake.length, Is.EqualTo(1), "frame 2 = wake (yellow lamp)");
            Assert.That(msp.animations.wake.firstFrame, Is.EqualTo(1));
            Assert.That(msp.animations.walk.length, Is.EqualTo(8), "frames 3..10 = walk");
            Assert.That(msp.animations.walk.firstFrame, Is.EqualTo(2));
            Assert.That(msp.animations.jump.length, Is.EqualTo(1), "frame 11 = jump");
            Assert.That(msp.animations.jump.firstFrame, Is.EqualTo(10));

            Assert.That(vortex.animations.stay.length, Is.EqualTo(3), "3-frame spin sheet");
        }

        // в”Ђв”Ђ Pure rules в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void MspRules_MountSelfDestructLevelAndAnimState()
        {
            // Ceiling: air below feet + wall at Y + 50 в†’ cep 1, shift up 40 - scY - 1.
            RobotSmallRobotRules.MspMountResult ceiling = RobotSmallRobotRules.DetectMspMount(
                airBelowFeet: true, wallAtCeilingProbe: true, wallAtLeftProbe: false, wallAtRightProbe: false,
                widthPixels: 30f, heightPixels: 30f);
            Assert.That(ceiling.Side, Is.EqualTo(RobotSmallRobotRules.MspMountCeiling));
            Assert.That(ceiling.OffsetPixels, Is.EqualTo(new Vector2(0f, 9f)));
            Assert.That(RobotSmallRobotRules.MspMountVisualRotationUnityDegrees(1), Is.EqualTo(180f));

            // Left wall: X -= (40 - scX)/2 - 1, AS3 rotation 90 (CW) в†’ Unity -90.
            RobotSmallRobotRules.MspMountResult left = RobotSmallRobotRules.DetectMspMount(
                true, false, true, false, 30f, 30f);
            Assert.That(left.Side, Is.EqualTo(RobotSmallRobotRules.MspMountLeft));
            Assert.That(left.OffsetPixels, Is.EqualTo(new Vector2(-4f, 0f)));
            Assert.That(RobotSmallRobotRules.MspMountVisualRotationUnityDegrees(2), Is.EqualTo(-90f));

            // Right wall: X += (40 - scX)/2 - 1, AS3 rotation -90 (CCW) в†’ Unity +90.
            RobotSmallRobotRules.MspMountResult right = RobotSmallRobotRules.DetectMspMount(
                true, false, false, true, 30f, 30f);
            Assert.That(right.Side, Is.EqualTo(RobotSmallRobotRules.MspMountRight));
            Assert.That(right.OffsetPixels, Is.EqualTo(new Vector2(4f, 0f)));
            Assert.That(RobotSmallRobotRules.MspMountVisualRotationUnityDegrees(3), Is.EqualTo(90f));

            // Floor below (phis != 0) в†’ never mounts.
            Assert.That(RobotSmallRobotRules.DetectMspMount(false, true, true, true, 30f, 30f).Side,
                Is.EqualTo(RobotSmallRobotRules.MspMountNone));

            // Ceiling wins over side walls (AS3 else-if order).
            Assert.That(RobotSmallRobotRules.DetectMspMount(true, true, true, true, 30f, 30f).Side,
                Is.EqualTo(RobotSmallRobotRules.MspMountCeiling));

            // Self-destruct strict < 100 px from the feet to the target's aim centre.
            Assert.That(RobotSmallRobotRules.MspShouldSelfDestruct(Vector2.zero, new Vector2(99f, 0f)), Is.True);
            Assert.That(RobotSmallRobotRules.MspShouldSelfDestruct(Vector2.zero, new Vector2(100f, 0f)), Is.False);

            // Msp.setLevel: HP Г— (1 + 0.12 L), damage Г— (1 + 0.20 L), observ bonus min(0.6 L, 15) Г— [0.9, 1.1].
            Assert.That(RobotSmallRobotRules.MspHpScale(10), Is.EqualTo(1f + 10f * 0.12f).Within(1e-6f));
            Assert.That(RobotSmallRobotRules.MspDamageScale(10), Is.EqualTo(1f + 10f * 0.20f).Within(1e-6f));
            Assert.That(RobotSmallRobotRules.MspObservationBonus(10, 0f), Is.EqualTo(6f * 0.9f).Within(1e-5f));
            Assert.That(RobotSmallRobotRules.MspObservationBonus(10, 1f), Is.EqualTo(6f * 1.1f).Within(1e-5f));
            Assert.That(RobotSmallRobotRules.MspObservationBonus(100, 0.5f), Is.EqualTo(15f).Within(1e-5f));

            // Animation selection: 0/1 stay, 2/4 wake, 3 walk if grounded/levitated else jump.
            Assert.That(RobotSmallRobotRules.MspAnimState(0, true, false), Is.EqualTo("stay"));
            Assert.That(RobotSmallRobotRules.MspAnimState(1, true, false), Is.EqualTo("stay"));
            Assert.That(RobotSmallRobotRules.MspAnimState(2, false, false), Is.EqualTo("wake"));
            Assert.That(RobotSmallRobotRules.MspAnimState(4, false, false), Is.EqualTo("wake"));
            Assert.That(RobotSmallRobotRules.MspAnimState(3, true, false), Is.EqualTo("walk"));
            Assert.That(RobotSmallRobotRules.MspAnimState(3, false, true), Is.EqualTo("walk"));
            Assert.That(RobotSmallRobotRules.MspAnimState(3, false, false), Is.EqualTo("jump"));
        }

        [Test]
        public void VortexRollerAndSpriteBotRules_MatchOracleConstants()
        {
            Assert.That(RobotSmallRobotRules.VortexWallDestroyPower, Is.EqualTo(20f));
            Assert.That(RobotSmallRobotRules.VortexBounceVerticalVelocity(4f), Is.EqualTo(-2f),
                "UnitVortex.as:190 вЂ” dy = -dy * 0.5");
            Assert.That(RobotSmallRobotRules.VortexBounceVerticalVelocity(-4f), Is.EqualTo(2f));
            Assert.That(RobotSmallRobotRules.VortexWallBounceHorizontal(-5f, 1), Is.EqualTo(4f).Within(1e-5f));
            Assert.That(RobotSmallRobotRules.VortexWallBounceHorizontal(5f, -1), Is.EqualTo(-4f).Within(1e-5f));

            Assert.That(RobotSmallRobotRules.RollerAttackWindow(99f, 79f), Is.True);
            Assert.That(RobotSmallRobotRules.RollerAttackWindow(-99.9f, -79.9f), Is.True);
            Assert.That(RobotSmallRobotRules.RollerAttackWindow(100f, 0f), Is.False, "strict < 100");
            Assert.That(RobotSmallRobotRules.RollerAttackWindow(0f, 80f), Is.False, "strict < 80");
            Assert.That(RobotSmallRobotRules.RollerAttackDamageScale, Is.EqualTo(1f));
            Assert.That(RobotSmallRobotRules.RollerPostAttackJumpForce, Is.EqualTo(0.3f));
            Assert.That(RobotSmallRobotRules.Roller2PlasmaDamageScale, Is.EqualTo(4f));
            Assert.That(RobotSmallRobotRules.RollerRollDr(2f), Is.EqualTo(3f));

            Assert.That(RobotSmallRobotRules.RollerFrameFor(1, 0, 0f), Is.EqualTo(1),
                "idle always resets to frame 1");
            Assert.That(RobotSmallRobotRules.RollerFrameFor(1, 1, 199f * 199f), Is.EqualTo(2),
                "frame 2 under 200 px");
            Assert.That(RobotSmallRobotRules.RollerFrameFor(2, 1, 201f * 201f), Is.EqualTo(2),
                "hysteresis: stays frame 2 until beyond 600 px");
            Assert.That(RobotSmallRobotRules.RollerFrameFor(2, 1, 601f * 601f), Is.EqualTo(1));

            Assert.That(RobotSmallRobotRules.SpriteBotAttackChance, Is.EqualTo(0.1f));
            Assert.That(RobotSmallRobotRules.SpriteBotHostileVisionPower, Is.EqualTo(1f));
            Assert.That(RobotSmallRobotRules.SpriteBotCalmVisionPower, Is.EqualTo(0.3f));
        }

        // в”Ђв”Ђ Vortex в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Vortex_DoesNotDealRangedDamage_OnlyContactsWhenAggressiveAndNotShocked()
        {
            UnitDefinition def = MakeDefinition("vortex", moveSpeed: 4f, damage: 12,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(3f, 0f, 0f));

            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 0;
            SetPrivate(brain, typeof(RobotBrain), "_vortexSteerState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSpok", RobotSmallRobotRules.VortexMaxSpok + 10);
            SetPrivate(brain, typeof(RobotBrain), "_vortexTimer", 50);

            // 300 px away: no direct damage fallback (the old unarmed 400 px snipe).
            InvokeExecuteAttack(brain);
            brain.SimTick(2);
            Assert.That(target.CurrentHealth, Is.EqualTo(100f),
                "UnitVortex.as:193-196 вЂ” only attKorp(celUnit, 1) in contact, never a ranged report");

            // Overlap the body boxes: contact lands for the row's damage.
            target.transform.position = Vector3.zero;
            Physics2D.SyncTransforms();
            SetPrivate(brain, typeof(RobotBrain), "_vortexTimer", 50);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSteerState", 1);
            InvokeExecuteAttack(brain);
            Assert.That(target.CurrentHealth, Is.EqualTo(88f).Within(1e-3f),
                "attKorp(celUnit, 1) uses damage 12 with scale 1");

            // Shocked = no contact damage.
            target.transform.position = Vector3.zero;
            Physics2D.SyncTransforms();
            target.GrantContactInvulnerability(0);
            brain.Blackboard.ShockTimerTicks = 5;
            InvokeExecuteAttack(brain);
            Assert.That(target.CurrentHealth, Is.EqualTo(88f).Within(1e-3f),
                "shok <= 0 gate (UnitVortex.as:193)");
        }

        [Test]
        public void Vortex_Alarma_SetsState2AndTimer3()
        {
            UnitDefinition def = MakeDefinition("vortex", moveSpeed: 4f, damage: 12,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _, out _);

            brain.Alarma(300f, 200f);

            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_vortexSteerState"), Is.EqualTo(2),
                "UnitVortex.as:85-93 вЂ” alarma sets aiState = 2");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_vortexTimer"), Is.EqualTo(3),
                "aiTCh = 3");
            Assert.That(brain.FamilyState, Is.EqualTo(2));
        }

        [Test]
        public void Vortex_VerticalCollision_BouncesVelocityHalf()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "##########",
            });
            ITileQueryService query = new UnifiedTileQueryService(room);

            UnitDefinition def = MakeDefinition("vortex", moveSpeed: 4f, damage: 12,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(2f, 0.4f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, tileQuery: query);

            // Moving down (AS3 dy > 0) into the floor whose top edge is at y = 0.4.
            SetPrivate(brain, typeof(RobotBrain), "_vortexTimer", 50);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSteerState", 0);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSpdX", 0f);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSpdY", 4f);

            brain.SimTick(2);

            Assert.That(GetPrivate<float>(brain, typeof(RobotBrain), "_vortexSpdY"), Is.EqualTo(-2f).Within(1e-4f),
                "UnitVortex.as:188-192 вЂ” turnY bounces dy = -dy * 0.5");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(2f).Within(1e-3f),
                "the bounced velocity is handed to the controller (y-up)");
        }

        [Test]
        public void Vortex_WallHit_DestroysTile_EmitsSparks_PlaysSound_AndTurns()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
            });
            room.isActive = true;
            TileData wall = room.GetTileAtCoord(new Vector2Int(2, 5));
            wall.physicsType = TilePhysicsType.Wall;
            wall.hitPoints = 10;
            wall.damageThreshold = 0;
            wall.indestructible = false;
            ITileQueryService query = new UnifiedTileQueryService(room);

            UnitDefinition def = MakeDefinition("vortex", moveSpeed: 4f, damage: 12,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(0.65f, 2f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, tileQuery: query, sound: new RecordingSoundService());

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);
            var sound = (RecordingSoundService)controller.Sound;

            controller.SetFacing(1);
            brain.Blackboard.FacingDirection = 1;
            SetPrivate(brain, typeof(RobotBrain), "_vortexTimer", 50);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSteerState", 0);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSpdX", 3f);
            SetPrivate(brain, typeof(RobotBrain), "_vortexSpdY", 0f);

            brain.SimTick(2);

            Assert.That(wall.physicsType, Is.EqualTo(TilePhysicsType.Air),
                "UnitVortex.destroyWall вЂ” destroy=20 breaks the breakable tile (hitPoints 10)");
            Assert.That(CountEmits(world, "iskr_bul"), Is.EqualTo(1),
                "UnitVortex.as:179 вЂ” iskr.cast(..., X + 15*storona, Y - 15)");
            Assert.That(sound.Plays.Exists(p => p.Id == "vortex_cut"), Is.True,
                "UnitVortex.as:183 вЂ” Snd.ps(\"vortex_cut\")");
            Assert.That(controller.FacingDirection, Is.EqualTo(-1),
                "UnitVortex.as:184 вЂ” storona = turnX");
            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(-2.4f).Within(1e-3f),
                "wall bounce: -|dx| * elast(0.8) with elast=0.8");
        }

        // в”Ђв”Ђ Msp в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Msp_DoesNotDealRangedDamage_AndSelfDestructsWithin100Px()
        {
            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                damageType: DamageType.Explosive, health: 100, leavesCorpse: false,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(2f, 3f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, sound: new RecordingSoundService());

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 500, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(5f, 3f, 0f));

            ITileQueryService query = EmptyQuery(20, 25);
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);
            var sound = (RecordingSoundService)controller.Sound;

            // 300 px away: must not hurt the target, must not self-destruct.
            brain.Blackboard.TargetUnit = target;
            InvokeExecuteAttack(brain);
            Assert.That(controller.IsAlive, Is.True);
            Assert.That(target.CurrentHealth, Is.EqualTo(500f),
                "UnitMsp has no ranged attack вЂ” the 400 px unarmed direct fallback is gone");

            // Within 100 px: Die() в†’ D_EXPL explosion (radius 150, damage 60) + metalГ—4 + miniexpl.
            target.transform.position = new Vector3(2.5f, 3f, 0f);
            Physics2D.SyncTransforms();
            InvokeExecuteAttack(brain);

            Assert.That(controller.IsAlive, Is.False, "UnitMsp.as:368-374 вЂ” Die() inside 100 px");
            Assert.That(target.CurrentHealth, Is.EqualTo(440f).Within(1e-2f),
                "UnitMsp.as:149-152 вЂ” explosion(dam, D_EXPL, 150, вЂ¦, otbros 20, destroy 30)");
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(4));
            Assert.That(CountEmits(world, "miniexpl"), Is.EqualTo(1));
            Assert.That(CountEmits(world, "expl"), Is.GreaterThanOrEqualTo(1),
                "ExplosionVisualRules.Explosive emits expl/flare/iskr");
            Assert.That(sound.Plays.Exists(p => p.Id == "expl_e"), Is.True);
        }

        [Test]
        public void Msp_WallAndCeilingMount_FixedUntilState3_ThenDetaches()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "##########",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
            });
            room.isActive = true;
            ITileQueryService query = new UnifiedTileQueryService(room);

            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                damageType: DamageType.Explosive, health: 100, leavesCorpse: false,
                height: 0.3f, width: 0.3f);
            def.spriteSheet = new Sprite[2];
            CreateRobot(def, new Vector3(2f, 3.3f, 0f), out RobotController controller, out RobotBrain brain,
                out UnitAnimator animator, out _, withAnimator: true, tileQuery: query);

            Assert.That(brain.MspMountSide, Is.EqualTo(RobotSmallRobotRules.MspMountCeiling),
                "UnitMsp.as:43-67 вЂ” air below feet + wall 50 px above = ceiling mount");
            Assert.That(brain.IsMountedFixed, Is.True);
            Assert.That(controller.IsFixed, Is.True, "fixed until state >= 3");
            Assert.That(controller.transform.position.y, Is.EqualTo(3.39f).Within(1e-3f),
                "ceiling snap: Y -= 40 - scY - 1 = 9 px up (y-up)");
            Assert.That(animator.transform.localRotation.eulerAngles.z, Is.EqualTo(180f).Within(0.05f));

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(5f, 3.3f, 0f));
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;

            bool sawWake = false;
            for (int i = 0; i < 120 && brain.IsMountedFixed; i++)
            {
                brain.SimTick(2);
                if (brain.FamilyState == 2)
                {
                    sawWake = true;
                    Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("wake"),
                        "UnitMsp.animate вЂ” state 2 plays \"wake\", not \"stay\"");
                }
            }

            Assert.That(sawWake, Is.True, "wake state 2 precedes chase");
            Assert.That(brain.FamilyState, Is.EqualTo(3), "chase reached");
            Assert.That(brain.IsMountedFixed, Is.False, "UnitMsp.as:194-198 вЂ” aiState >= 3 detaches");
            Assert.That(controller.IsFixed, Is.False);
            Assert.That(brain.MspMountSide, Is.EqualTo(RobotSmallRobotRules.MspMountNone));
        }

        [Test]
        public void Msp_MountDetection_LeftWall()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
            });
            room.isActive = true;
            TileData wall = room.GetTileAtCoord(new Vector2Int(0, 5));
            wall.physicsType = TilePhysicsType.Wall;
            ITileQueryService query = new UnifiedTileQueryService(room);

            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(0.5f, 2.0f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, tileQuery: query);

            Assert.That(brain.MspMountSide, Is.EqualTo(RobotSmallRobotRules.MspMountLeft),
                "UnitMsp.as:75-105 вЂ” wall 40 px left");
            Assert.That(controller.IsFixed, Is.True);
            Assert.That(controller.transform.position.x, Is.EqualTo(0.46f).Within(1e-3f),
                "left snap: X -= (40 - scX)/2 - 1 = 4 px");
        }

        [Test]
        public void Msp_AlarmaAndDamage_ClearDormant_AndIdleNeverPatrols()
        {
            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            brain.Alarma(100f, 100f);
            Assert.That(GetPrivate<bool>(brain, typeof(RobotBrain), "_isDormant"), Is.False,
                "alarma clears the dormant latch");

            for (int i = 0; i < 30; i++)
            {
                brain.SimTick(2);
            }

            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(0f).Within(1e-4f),
                "UnitMsp.as:377-380 вЂ” walk = 0 outside state 3 (no idle patrol)");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(0f).Within(1e-4f));
        }

        [Test]
        public void Msp_SetLevel_UsesMspScalingHp12Damage20AndObservationBonus()
        {
            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out _, out _, out _,
                level: 10);

            Assert.That(controller.MaxHealth, Is.EqualTo(100f * (1f + 10f * 0.12f)).Within(1e-3f),
                "UnitMsp.setLevel вЂ” hp Г— (1 + 0.12 L)");
            Assert.That(controller.MeleeDamage, Is.EqualTo(60f * (1f + 10f * 0.20f)).Within(1e-3f),
                "UnitMsp.setLevel вЂ” dam Г— (1 + 0.20 L)");
            Assert.That(controller.ObservationPower, Is.InRange(6f * 0.9f, 6f * 1.1f),
                "UnitMsp.setLevel вЂ” observ += min(L*0.6, 15) Г— (0.9 + random*0.2)");
        }

        [Test]
        public void MspAnimState_Brain_UsesWakeForStates2And4()
        {
            UnitDefinition def = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            SetPrivate(brain, typeof(RobotBrain), "_familyState", 2);
            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("wake"));
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 4);
            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("wake"),
                "the old code returned \"stay\" for state 4");
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 1);
            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("stay"));
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 3);
            controller.SetGrounded(true);
            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("walk"));
            controller.SetGrounded(false);
            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("jump"));
        }

        // в”Ђв”Ђ Roller / Roller2 в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Roller_SpeedsAreConstantAtMaxSpeed11_AndReaches11Not27Point5()
        {
            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                acceleration: 0.8f, jumpForce: 10f, health: 100,
                height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_patrolSpeed"), Is.EqualTo(11f));
            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_chaseSpeed"), Is.EqualTo(11f),
                "UnitRoller.as:59 вЂ” walkSpeed = sitSpeed = runSpeed = maxSpeed, not spd * 2.5");
            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_alertSpeed"), Is.EqualTo(11f));

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(5f, 0f, 0f));

            WarmUpRoller(brain);
            brain.Blackboard.TargetUnit = target;
            SetPrivate(brain, typeof(RobotBrain), "_rollerSpok", RobotSmallRobotRules.VortexMaxSpok);
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_rollerTimer", 100);

            for (int i = 0; i < 30; i++)
            {
                brain.SimTick(2);
            }

            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(11f).Within(1e-2f),
                "accelerates at 0.8/tick and caps at 11");
            Assert.That(controller.VelocityPixelsPerFrame.x, Is.Not.EqualTo(27.5f));
        }

        [Test]
        public void Roller_Water_ImmediatelyDies()
        {
            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                health: 100, leavesCorpse: false, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            controller.SetSubmergedOverride(true);
            brain.SimTick(2);

            Assert.That(controller.IsAlive, Is.False, "UnitRoller.as:147-151 вЂ” isPlav в†’ die()");
        }

        [Test]
        public void Roller_AttackWindow_100x80_UnitScale_AndPostContactJump()
        {
            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                jumpForce: 10f, health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.3f, width: 0.3f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, Vector3.zero);
            controller.SetGrounded(true);
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.ShockTimerTicks = 0;

            // Overlapping body, target aim 15 px above ground, self top 30 px в†’ celDY 15, celDX 7.5.
            InvokeExecuteAttack(brain);

            Assert.That(target.CurrentHealth, Is.EqualTo(82f).Within(1e-3f),
                "attack() damage scale is 1.0, not 1.2 (18 damage, not 21.6)");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(3f).Within(1e-3f),
                "UnitRoller.attack вЂ” jump(0.3) after the hit: jumpForce 10 Г— 0.3");

            // Move the target 100 px up в†’ celDY = 30 - (100 + 15) = -85, outside |celDY| < 80.
            UnitController target2 = CreateUnit(targetDef, new Vector3(0f, 1.0f, 0f));
            brain.Blackboard.TargetUnit = target2;
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeExecuteAttack(brain);
            Assert.That(target2.CurrentHealth, Is.EqualTo(100f),
                "UnitRoller.as:287-305 вЂ” attack only inside |celDX| < 100 && |celDY| < 80");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(0f).Within(1e-4f),
                "no jump when the target is outside the window");
        }

        [Test]
        public void Roller_DropThrough_WhenTargetMoreThan80Below()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
                "..........",
            });
            ITileQueryService query = new UnifiedTileQueryService(room);

            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                acceleration: 0.8f, jumpForce: 10f, health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(1f, 3f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, tileQuery: query);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(4f, 1f, 0f));

            WarmUpRoller(brain);
            brain.Blackboard.TargetUnit = target;

            bool dropped = false;
            for (int i = 0; i < 40 && !dropped; i++)
            {
                SetPrivate(brain, typeof(RobotBrain), "_rollerSpok", RobotSmallRobotRules.VortexMaxSpok);
                SetPrivate(brain, typeof(RobotBrain), "_familyState", 1);
                SetPrivate(brain, typeof(RobotBrain), "_rollerTimer", 17);
                brain.SimTick(2);
                dropped = controller.UnitState.DropThroughPlatforms;
            }

            Assert.That(dropped, Is.True, "throu = true when celDY > 80 (UnitRoller.as:265)");
        }

        [Test]
        public void Roller_VisualFrame_Hysteresis200And600_WithRollingRotation()
        {
            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                health: 100, height: 0.3f, width: 0.3f);
            def.spriteSheet = new Sprite[2];
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out UnitAnimator animator, out _, withAnimator: true);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.3f, width: 0.3f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(1.5f, 0f, 0f));

            WarmUpRoller(brain);
            Assert.That(brain.RollerVisualFrame, Is.EqualTo(1));
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(0), "idle = sheet cell 0");

            brain.Blackboard.TargetUnit = target;
            SetPrivate(brain, typeof(RobotBrain), "_rollerSpok", RobotSmallRobotRules.VortexMaxSpok);
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_rollerTimer", 50);
            brain.SimTick(2);

            Assert.That(brain.RollerVisualFrame, Is.EqualTo(2),
                "UnitRoller.animate вЂ” frame 2 when rasst2 < 200ВІ");
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(1));

            // Move the target beyond 600 px: hysteresis returns to frame 1.
            target.transform.position = new Vector3(10f, 0f, 0f);
            SetPrivate(brain, typeof(RobotBrain), "_rollerTimer", 50);
            SetPrivate(brain, typeof(RobotBrain), "_familyState", 1);
            brain.SimTick(2);
            Assert.That(brain.RollerVisualFrame, Is.EqualTo(1));
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(0));
        }

        [Test]
        public void Roller2_Death_EmitsPlasmaExplosion120_PlusMetalAndMiniexpl()
        {
            UnitDefinition def = MakeDefinition("roller2", moveSpeed: 11f, damage: 30,
                health: 100, leavesCorpse: false, height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(2f, 3f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, sound: new RecordingSoundService());

            ITileQueryService query = EmptyQuery(20, 25);
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);
            var sound = (RecordingSoundService)controller.Sound;

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 500, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(2.5f, 3f, 0f));
            Physics2D.SyncTransforms();

            controller.TakeDamage(1000f);

            Assert.That(brain, Is.Not.Null);
            Assert.That(target.CurrentHealth, Is.EqualTo(380f).Within(1e-2f),
                "UnitRoller.dropLoot (tr==2) вЂ” explosion(dam * 4 = 120, D_PLASMA, 150)");
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(4));
            Assert.That(CountEmits(world, "miniexpl"), Is.EqualTo(1));
            Assert.That(CountEmits(world, "plaexpl"), Is.GreaterThanOrEqualTo(1));
            Assert.That(sound.Plays.Exists(p => p.Id == "exppla_e"), Is.True);
        }

        [Test]
        public void RegularRoller_Death_DoesNotEmitPlasmaExplosion()
        {
            UnitDefinition def = MakeDefinition("roller", moveSpeed: 11f, damage: 18,
                health: 100, leavesCorpse: false, height: 0.3f, width: 0.3f);
            CreateRobot(def, new Vector3(2f, 3f, 0f), out RobotController controller, out _, out _, out _);

            ITileQueryService query = EmptyQuery(20, 25);
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 500, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(2.5f, 3f, 0f));
            Physics2D.SyncTransforms();

            controller.TakeDamage(1000f);

            Assert.That(target.CurrentHealth, Is.EqualTo(500f), "tr == 1 has no death blast");
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(4));
            Assert.That(CountEmits(world, "miniexpl"), Is.EqualTo(1));
        }

        // в”Ђв”Ђ SpriteBot в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void SpriteBot_Alarma_PermanentlyHostile_Vision1_Frame2_AndSetNullResets()
        {
            UnitDefinition def = MakeDefinition("spritebot", moveSpeed: 8f, damage: 5,
                vision: 0.3f, health: 100, height: 0.3f, width: 0.3f);
            def.spriteSheet = new Sprite[2];
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out UnitAnimator animator, out _,
                withAnimator: true);

            Assert.That(brain.SpriteBotHostile, Is.False, "precondition: calm");
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(0), "frame 1 calm");
            Assert.That(brain.FamilyState, Is.EqualTo(0));

            brain.Alarma(100f, 100f);

            Assert.That(brain.SpriteBotHostile, Is.True, "UnitSpriteBot.alarma в†’ zlo()");
            Assert.That(brain.FamilyState, Is.EqualTo(1), "zlo sets aiState = 1");
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(1f).Within(1e-4f),
                "zlo sets vision = 1 (from 0.3)");
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(1), "gotoAndStop(2) вЂ” hostile frame");
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_steerTimer"), Is.EqualTo(3),
                "UnitSpriteBot.alarma вЂ” aiTCh = 3");

            // Chase budget expires: must stay permanently hostile.
            brain.Blackboard.AlertTimerTicks = 0;
            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLineOfSight = false;
            for (int i = 0; i < 60; i++)
            {
                brain.SimTick(2);
            }

            Assert.That(brain.SpriteBotHostile, Is.True,
                "UnitSpriteBot never drops back to calm after zlo()");
            Assert.That(brain.FamilyState, Is.EqualTo(1));
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase));

            // setNull(true) resets frame 1, vision 0.3 and calm.
            brain.SetNull(true);

            Assert.That(brain.SpriteBotHostile, Is.False);
            Assert.That(brain.FamilyState, Is.EqualTo(0));
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(animator.CurrentCellIndex, Is.EqualTo(0));
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Idle));
        }

        [Test]
        public void SpriteBot_Hostile_FiresAtFlatTenPercentPerTick_NotBurstCadence()
        {
            UnitDefinition def = MakeDefinition("spritebot", moveSpeed: 2f, damage: 5,
                vision: 0.3f, health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _, factory: new StubProjectileFactory());

            EnemyWeaponMount mount = controller.WeaponMount;
            Assert.That(mount, Is.Not.Null, "precondition: spritebot's hard-coded robolaser mount");

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                height: 0.5f, width: 0.5f, health: 100, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(5f, 0f, 0f));
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 0;
            brain.Alarma(100f, 100f);
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 0;

            UnityEngine.Random.InitState(424242);
            const int ticks = 1000;
            int firedTicks = 0;
            for (int i = 0; i < ticks; i++)
            {
                brain.SimTick(2);
                if (mount.IsFiring) firedTicks++;
            }

            // Flat 10%/tick: 1000 trials в†’ mean 100, Пѓ в‰€ 9.5. Burst cadence (aiAttackOch = 100)
            // would hold the trigger for ~56% of ticks (~560). Generous bounds avoid flakes.
            Assert.That(firedTicks, Is.InRange(50, 170),
                "UnitSpriteBot.as:170-176 вЂ” flat isrnd(0.1) when aiState == 1 && shok <= 0");

            // Shock gates the fire roll.
            UnityEngine.Random.InitState(424242);
            brain.Blackboard.ShockTimerTicks = 9999;
            int firedShocked = 0;
            for (int i = 0; i < 100; i++)
            {
                brain.SimTick(2);
                if (mount.IsFiring) firedShocked++;
            }
            Assert.That(firedShocked, Is.Zero);
        }

        [Test]
        public void SpriteBot_Alarma_OnDamageAlsoEntersHostility()
        {
            UnitDefinition def = MakeDefinition("spritebot", moveSpeed: 8f, damage: 5,
                vision: 0.3f, health: 100, height: 0.3f, width: 0.3f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out _, out _);

            controller.TakeDamage(1f);

            Assert.That(brain.SpriteBotHostile, Is.True, "damage в†’ alarma в†’ zlo()");
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(1f).Within(1e-4f));
        }

        // в”Ђв”Ђ retdam reflection в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void RetDamage_ReflectsContactDamageBackOnRetDamAttackerOnly()
        {
            DamageSystem damageSystem = MakeImmediateDamageSystem();

            UnitDefinition robotDef = MakeDefinition("vortex", moveSpeed: 4f, damage: 12,
                health: 100, height: 0.3f, width: 0.3f, retDamage: true);
            CreateRobot(robotDef, Vector3.zero, out RobotController robot, out _, out _, out _);

            UnitDefinition shooterDef = MakeDefinition("target", moveSpeed: 0f, damage: 0,
                health: 100, height: 0.5f, width: 0.5f, fraction: FactionType.Raider);
            UnitController shooter = CreateUnit(shooterDef, new Vector3(0.3f, 0f, 0f));

            DamageContext retDamHit = DamageContext.Contact(20f, DamageType.PhysicalMelee).WithRetDam(true);
            damageSystem.Report(PendingDamage.Direct(
                retDamHit, robot, robot.transform.position, attacker: shooter));

            Assert.That(shooter.CurrentHealth, Is.EqualTo(88f).Within(1e-3f),
                "Unit.as:4081-4084 вЂ” retDamage && bullet.retDam && owner в†’ owner.udarUnit(this)");

            // Non-retDam hit (regular bullet / blade): no reflection.
            UnitController shooter2 = CreateUnit(shooterDef, new Vector3(0.6f, 0f, 0f));
            DamageContext normalHit = DamageContext.Contact(20f, DamageType.PhysicalMelee);
            damageSystem.Report(PendingDamage.Direct(
                normalHit, robot, robot.transform.position, attacker: shooter2));
            Assert.That(shooter2.CurrentHealth, Is.EqualTo(100f),
                "only a retDam melee hit (WKick/WPunch) reflects");

            // A target without retdam never reflects.
            UnitDefinition plainDef = MakeDefinition("msp", moveSpeed: 11f, damage: 60,
                health: 100, height: 0.3f, width: 0.3f, retDamage: false);
            CreateRobot(plainDef, new Vector3(2f, 0f, 0f), out RobotController plain, out _, out _, out _);
            UnitController shooter3 = CreateUnit(shooterDef, new Vector3(2.3f, 0f, 0f));
            damageSystem.Report(PendingDamage.Direct(
                retDamHit, plain, plain.transform.position, attacker: shooter3));
            Assert.That(shooter3.CurrentHealth, Is.EqualTo(100f),
                "retdam flag absent в†’ nothing reflected");
        }

        [Test]
        public void UnarmedWeaponController_MarksItsShotPlanRetDam()
        {
            WeaponDefinition punch = Resources.Load<WeaponDefinition>("Weapons/punch");
            Assert.That(punch, Is.Not.Null, "Resources/Weapons/punch.asset");

            using var ctrl = new UnarmedWeaponController(new WeaponRuntimeState(punch), null);
            ctrl.BeginAttack();

            ShotPlan? plan = null;
            for (int i = 0; i < 30 && !plan.HasValue; i++)
            {
                ctrl.Tick(1f / 30f, Vector2.zero, Vector2.zero, Vector2.zero);
                IReadOnlyList<ShotPlan> plans = ctrl.FlushShotPlans();
                if (plans.Count > 0) plan = plans[0];
            }

            Assert.That(plan.HasValue, Is.True, "precondition: the hoof strike fired");
            Assert.That(plan.Value.Damage.RetDam, Is.True,
                "WKick.as:39 / WPunch.as:63 вЂ” the unarmed sweep is the one retDam producer");
        }

        // в”Ђв”Ђ Doors в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void CanOpenDoors_TrueForRobotAiFamily_FalseForBespokeSmallRobots()
        {
            PropertyInfo prop = typeof(RobotBrain).GetProperty(
                                      "CanOpenDoors", BindingFlags.Instance | BindingFlags.NonPublic)
                                  ?? typeof(EnemyBrain).GetProperty(
                                      "CanOpenDoors", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(prop, Is.Not.Null, "RobotBrain.CanOpenDoors was renamed");

            foreach (string id in new[] { "robobrain", "sentinel", "gutsy" })
            {
                UnitDefinition def = MakeDefinition(id, moveSpeed: 4f, damage: 10,
                    height: 0.3f, width: 0.3f);
                CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _, out _);
                Assert.That((bool)prop.GetValue(brain), Is.True,
                    id + " is a UnitAIRobot and pushes doors (UnitAIRobot.as:452-461)");
            }

            foreach (string id in new[] { "dron", "spritebot", "vortex", "roller", "roller2", "msp" })
            {
                UnitDefinition def = MakeDefinition(id, moveSpeed: 4f, damage: 10,
                    height: 0.3f, width: 0.3f);
                CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _, out _);
                Assert.That((bool)prop.GetValue(brain), Is.False,
                    id + " extends Unit and never opens doors");
            }
        }

        // в”Ђв”Ђ Helpers в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private static void WarmUpRoller(RobotBrain brain)
        {
            // Tick once with no target so EnsureRollerInitialized latches before the test writes
            // the control fields it is exercising.
            brain.SimTick(2);
        }

        private static void InvokeExecuteAttack(RobotBrain brain)
        {
            MethodInfo method = typeof(RobotBrain).GetMethod(
                "ExecuteAttackAction", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, "RobotBrain.ExecuteAttackAction was renamed");
            method.Invoke(brain, null);
        }

        private static DamageSystem MakeImmediateDamageSystem()
        {
            var settings = OfflineScriptableObject.Create<PfeDebugSettings>();
            SetPrivateField(settings, "simTickEnabled", true);
            SetPrivateField(settings, "simTickDamage", false);
            SetPrivateField(settings, "applyVulnerabilities", false);
            SetPrivateField(settings, "testDamage", false);

            var system = new DamageSystem(
                new DamageCalculator(new CombatCalculator()),
                new PcgRngService(0xC0FFEEUL),
                publisher: null,
                settings,
                new SimLoop(new SimClock(), settings));

            system.Start();
            return system;
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"{target.GetType().Name}.{name} was renamed");
            field.SetValue(target, value);
        }

        private UnitDefinition MakeDefinition(
            string id,
            float moveSpeed = 4f,
            int damage = 10,
            float jumpForce = 10f,
            bool leavesCorpse = true,
            int health = 100,
            float height = 0.5f,
            float width = 0.5f,
            FactionType fraction = FactionType.Robot,
            float vision = 1f,
            float acceleration = 0.8f,
            DamageType damageType = DamageType.PhysicalMelee,
            bool retDamage = false)
        {
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = id;
            def.moveSpeed = moveSpeed;
            def.runMultiplier = 2f;
            def.ear = 1f;
            def.fraction = fraction;
            def.isMechanical = true;
            def.isMech = false;
            def.health = health;
            def.damage = damage;
            def.damageType = damageType;
            def.retDamage = retDamage;
            def.armor = 0;
            def.magicArmor = 0;
            def.armorHealth = 0;
            def.armourQuality = 0f;
            def.aiDistance = 1000;
            def.detectionDistance = 400;
            def.width = width;
            def.height = height;
            def.jumpForce = jumpForce;
            def.acceleration = acceleration;
            def.vision = vision;
            def.canSwim = false;
            def.leavesCorpse = leavesCorpse;
            def.bloodType = BloodType.None;
            def.spriteDimensions = new Vector2Int(130, 130);
            def.registrationPoint = new Vector2Int(-1, -1);
            def.weapons = Array.Empty<WeaponChance>();
            def.animations = DefaultAnimSet();
            _definitions.Add(def);
            return def;
        }

        private GameObject CreateRobot(
            UnitDefinition definition,
            Vector3 position,
            out RobotController controller,
            out RobotBrain brain,
            out UnitAnimator animator,
            out TestRobotController testController,
            bool withAnimator = false,
            IProjectileFactory factory = null,
            ISoundService sound = null,
            ITileQueryService tileQuery = null,
            int level = 0)
        {
            var go = new GameObject("Robot_" + definition.id);
            go.transform.position = position;
            _objects.Add(go);

            var body = go.AddComponent<Rigidbody2D>();
            body.bodyType = RigidbodyType2D.Kinematic;
            var collider = go.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(definition.Width, definition.Height);

            animator = null;
            if (withAnimator)
            {
                var visual = new GameObject("Visual");
                visual.transform.SetParent(go.transform, false);
                var renderer = visual.AddComponent<SpriteRenderer>();
                animator = visual.AddComponent<UnitAnimator>();
                animator.Initialize(definition, renderer);
            }

            testController = go.AddComponent<TestRobotController>();
            controller = testController;
            controller.SetSpawnLevel(level);

            if (factory != null || sound != null)
            {
                controller.SetWeaponServices(factory, null, sound);
            }

            controller.Initialize(definition, new UnitStats(definition.health, 0f));

            brain = go.GetComponent<RobotBrain>();
            if (brain == null)
            {
                brain = go.AddComponent<RobotBrain>();
            }
            Assert.That(brain, Is.Not.Null, "RobotController's RequireComponent supplies RobotBrain");

            if (tileQuery != null)
            {
                controller.SetTileQuery(tileQuery);
            }

            brain.Initialize(tileQuery, null);
            return go;
        }

        private UnitController CreateUnit(UnitDefinition def, Vector3 position)
        {
            var go = new GameObject("Unit_" + def.id);
            go.transform.position = position;
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            var collider = go.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(def.Width, def.Height);

            var controller = go.AddComponent<UnitController>();
            controller.Initialize(def, new UnitStats(def.health, 0f));
            return controller;
        }

        private static ITileQueryService EmptyQuery(int width, int height)
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(width, height);
            return new UnifiedTileQueryService(room);
        }

        private static int CountEmits(RecordingParticleWorld world, string id)
            => world.Emits.FindAll(e => e.Id == id).Count;

        private static void SetPrivate(object target, Type declaring, string name, object value)
        {
            FieldInfo field = declaring.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"{declaring.Name}.{name} was renamed; update this fixture");
            field.SetValue(target, value);
        }

        private static T GetPrivate<T>(object target, Type declaring, string name)
        {
            FieldInfo field = declaring.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"{declaring.Name}.{name} was renamed; update this fixture");
            return (T)field.GetValue(target);
        }

        private static AnimationFrame Anim(int length, bool replay = true, int row = 0)
        {
            return new AnimationFrame
            {
                row = row,
                length = length,
                firstFrame = 0,
                returnFrame = 0,
                frameStep = 1f,
                replay = replay,
                isStatic = false,
            };
        }

        private static AnimationSet DefaultAnimSet()
        {
            return new AnimationSet
            {
                stay = Anim(40),
                walk = Anim(24),
                run = Anim(8),
                jump = Anim(1),
                die = Anim(20, replay: false, row: 1),
                death = Anim(1, replay: false, row: 1),
                fall = Anim(0, replay: false, row: 1),
            };
        }

        private sealed class TestRobotController : RobotController
        {
            protected override bool DropsLootOnDeath => false;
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

        private sealed class RecordingSoundService : ISoundService
        {
            public readonly List<(string Id, Vector2 Pos, float Volume)> Plays =
                new List<(string, Vector2, float)>();

            public void Play(string id, Vector2 worldPos, float volumeScale = 1f)
                => Plays.Add((id, worldPos, volumeScale));

            public bool Has(string id) => true;

            public void PlayLoop(string id, object key, float volume = 1f) { }
            public void SetLoopVolume(object key, float volume) { }
            public void PlayLoopFromTime(string id, object key, float startTimeSec, float volume = 1f) { }
            public float GetLoopTime(object key) => -1f;
            public void StopLoop(object key) { }
            public void StopAll() { }
            public float SfxVolume { get; set; } = 1f;
        }
    }
}


