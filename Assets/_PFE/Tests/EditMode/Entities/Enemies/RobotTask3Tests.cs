using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core;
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
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-03 вЂ” traversal, jet-jump fuel, Gutsy wPos and hover damping, death debris, metal
    /// impacts, secondary level scaling and the Eqd teleport.
    /// </summary>
    [TestFixture]
    public class RobotTask3Tests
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

        // в”Ђв”Ђ Pure rules в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void JetJumpFuel_ProtectDefault90Hero500_Sentinel90_EqdInitial100()
        {
            Assert.That(RobotMovementRules.JumpFuelInitial, Is.EqualTo(100));
            Assert.That(RobotMovementRules.ProtectGroundFuel, Is.EqualTo(90));
            Assert.That(RobotMovementRules.ProtectHeroGroundFuel, Is.EqualTo(500));
            Assert.That(RobotMovementRules.SentinelGroundFuel, Is.EqualTo(90));
            Assert.That(RobotMovementRules.EqdInitialFuel, Is.EqualTo(100));

            Assert.That(RobotMovementRules.ProtectGroundFuelFor(0), Is.EqualTo(90));
            Assert.That(RobotMovementRules.ProtectGroundFuelFor(1), Is.EqualTo(500),
                "UnitProtect.as:41-44 вЂ” hero == 1 sets jump_m = 500");
            Assert.That(RobotMovementRules.ProtectGroundFuelFor(2), Is.EqualTo(90));

            Assert.That(RobotMovementRules.StepJumpFuel(100, grounded: true, groundFuel: 90),
                Is.EqualTo(90), "if(stay) jump_n = jump_m");
            Assert.That(RobotMovementRules.StepJumpFuel(90, grounded: false, groundFuel: 90),
                Is.EqualTo(89), "else --jump_n");

            Assert.That(RobotMovementRules.CanApplyJetThrust(0f, 12f, 1), Is.True);
            Assert.That(RobotMovementRules.CanApplyJetThrust(12f, 12f, 1), Is.False,
                "if(dy > -jumpdy): the cap is strict");
            Assert.That(RobotMovementRules.CanApplyJetThrust(0f, 12f, 0), Is.False,
                "and jump_n > 0 is required");
            Assert.That(RobotMovementRules.JetThrust(12f, 1f), Is.EqualTo(3f).Within(1e-5f),
                "dy -= jumpdy * param1 / 4");
            Assert.That(RobotMovementRules.JetThrust(12f, 0.5f), Is.EqualTo(1.5f).Within(1e-5f));
        }

        [Test]
        public void GutsyHoverDamping_DampsFallingOnly_AndWeakJumpUsesQuarterThrust()
        {
            Vector2 falling = RobotMovementRules.ApplyGutsyHoverDamping(new Vector2(3f, -10f), 1f);
            Assert.That(falling.x, Is.EqualTo(3f).Within(1e-5f), "only dy is damped");
            Assert.That(falling.y, Is.EqualTo(-9f).Within(1e-5f),
                "UnitGutsy.as:44-51 вЂ” if(sost < 3 && dy > 0) dy *= 0.9");

            Vector2 rising = RobotMovementRules.ApplyGutsyHoverDamping(new Vector2(3f, 10f), 1f);
            Assert.That(rising.y, Is.EqualTo(10f).Within(1e-5f), "rising is not damped");

            Vector2 twoFrames = RobotMovementRules.ApplyGutsyHoverDamping(new Vector2(0f, -10f), 2f);
            Assert.That(twoFrames.y, Is.EqualTo(-8.1f).Within(1e-4f));

            Assert.That(RobotMovementRules.GutsyCanThrust(9.9f, 10f), Is.True);
            Assert.That(RobotMovementRules.GutsyCanThrust(10f, 10f), Is.False);
            Assert.That(RobotMovementRules.JetThrust(10f, 1f), Is.EqualTo(2.5f).Within(1e-5f));
        }

        [Test]
        public void TraversalRules_CelDyBands_EdgeJump_AndWallTurnCommitment()
        {
            // celDY = selfTop - targetAim (numerically the AS3 y-down value).
            float celDy = RobotMovementRules.CelDy(selfFeetPixelY: 100f, selfHeightPixels: 70f, targetAimPixelY: 130f);
            Assert.That(celDy, Is.EqualTo(40f).Within(1e-5f));

            Assert.That(RobotMovementRules.VerticalDirection(41f), Is.EqualTo(1), "target below");
            Assert.That(RobotMovementRules.VerticalDirection(40f), Is.EqualTo(0), "boundary is not > 40");
            Assert.That(RobotMovementRules.VerticalDirection(-41f), Is.EqualTo(-1), "target above");
            Assert.That(RobotMovementRules.VerticalDirection(-40f), Is.EqualTo(0));

            Assert.That(RobotMovementRules.ShouldDropThrough(80f), Is.False, "strict > 80");
            Assert.That(RobotMovementRules.ShouldDropThrough(81f), Is.True);

            Assert.That(RobotMovementRules.IsNearRoomFloor(79f), Is.True);
            Assert.That(RobotMovementRules.IsNearRoomFloor(80f), Is.False, "strict < 80 in y-up");

            Assert.That(RobotMovementRules.ShouldEdgeJump(true, 0.2f, 0, -1, 0.6f, 0f), Is.True,
                "overhang > 0.5 in the latched direction and target level/above");
            Assert.That(RobotMovementRules.ShouldEdgeJump(true, 0.6f, 0, -1, 0.6f, 0f), Is.False,
                "the 50 % roll");
            Assert.That(RobotMovementRules.ShouldEdgeJump(false, 0.2f, 0, -1, 0.6f, 0f), Is.False,
                "requires stay (grounded)");
            Assert.That(RobotMovementRules.ShouldEdgeJump(true, 0.2f, 1, -1, 0.6f, 0f), Is.False,
                "aiVNapr > 0 means the target is below вЂ” no edge hop");

            RobotMovementRules.WallTurnResult idle = RobotMovementRules.StepWallTurn(0, false, 10, 0.5f, 7);
            Assert.That(idle.Jump, Is.False);
            Assert.That(idle.AiTTurn, Is.EqualTo(10), "no turnX вЂ” timer untouched");

            RobotMovementRules.WallTurnResult press = RobotMovementRules.StepWallTurn(-1, false, 10, 0.5f, 7);
            Assert.That(press.Jump, Is.True, "else _loc1_ = 1");
            Assert.That(press.AiTTurn, Is.EqualTo(9));
            Assert.That(press.NewDirection, Is.EqualTo(0));

            RobotMovementRules.WallTurnResult rush = RobotMovementRules.StepWallTurn(1, true, 10, 0.5f, 7);
            Assert.That(rush.Jump, Is.False, "ceiling bump rushes the timer instead of jumping");
            Assert.That(rush.AiTTurn, Is.EqualTo(7));
            Assert.That(rush.NewDirection, Is.EqualTo(1), "aiTTurn < 0 commits the flip");

            RobotMovementRules.WallTurnResult expired = RobotMovementRules.StepWallTurn(1, false, 0, 0.5f, 12);
            Assert.That(expired.NewDirection, Is.EqualTo(1));
            Assert.That(expired.AiTTurn, Is.EqualTo(12), "aiTTurn = floor(random * 20) + 5");
        }

        [Test]
        public void FootstepVariant_MatchesUnitPonSndStepPhaseTables()
        {
            Assert.That(RobotMovementRules.FootstepVariant("walk", 4), Is.EqualTo(4));
            Assert.That(RobotMovementRules.FootstepVariant("walk", 9), Is.EqualTo(1));
            Assert.That(RobotMovementRules.FootstepVariant("walk", 16), Is.EqualTo(2));
            Assert.That(RobotMovementRules.FootstepVariant("walk", 21), Is.EqualTo(3));
            Assert.That(RobotMovementRules.FootstepVariant("walk", 0), Is.Zero);
            Assert.That(RobotMovementRules.FootstepVariant("walk", 24 + 4), Is.EqualTo(4));

            Assert.That(RobotMovementRules.FootstepVariant("trot", 5), Is.EqualTo(1));
            Assert.That(RobotMovementRules.FootstepVariant("trot", 7), Is.EqualTo(4));
            Assert.That(RobotMovementRules.FootstepVariant("trot", 13), Is.EqualTo(2));
            Assert.That(RobotMovementRules.FootstepVariant("trot", 15), Is.EqualTo(3));

            Assert.That(RobotMovementRules.FootstepVariant("run", 1), Is.EqualTo(4));
            Assert.That(RobotMovementRules.FootstepVariant("run", 2), Is.EqualTo(1));
            Assert.That(RobotMovementRules.FootstepVariant("run", 5), Is.EqualTo(2));
            Assert.That(RobotMovementRules.FootstepVariant("run", 6), Is.EqualTo(3));

            Assert.That(RobotMovementRules.FootstepVariant("stay", 5), Is.Zero);
            Assert.That(RobotMovementRules.FootstepVariant("walk", -1), Is.Zero);
        }

        [Test]
        public void TeleportRules_ChargesCooldownsAmbush_AndDestinationSnapping()
        {
            Assert.That(RobotTeleportRules.ChargesForHeroTier(0), Is.EqualTo(5));
            Assert.That(RobotTeleportRules.ChargesForHeroTier(1), Is.EqualTo(20));
            Assert.That(RobotTeleportRules.ChargesForHeroTier(2), Is.EqualTo(5));

            Assert.That(RobotTeleportRules.CooldownAfterTeleport(true, 0), Is.EqualTo(150));
            Assert.That(RobotTeleportRules.CooldownAfterTeleport(true, 89), Is.EqualTo(239));
            Assert.That(RobotTeleportRules.CooldownAfterTeleport(false, 0), Is.EqualTo(30));
            Assert.That(RobotTeleportRules.CooldownAfterTeleport(false, 89), Is.EqualTo(119));
            Assert.That(RobotTeleportRules.AmbushPauseTicks(0), Is.EqualTo(20));
            Assert.That(RobotTeleportRules.AmbushPauseTicks(29), Is.EqualTo(49));

            // Attempt 1, target (1000,500), facing right, 1920x1000 room, 60x70 body:
            // roll 0.1 в†’ behind (minus), distance 200 в†’ x=800 в†’ snapped 800;
            // y=500 в†’ ceil(500/40)*40-1 = 519. Port-local y = 1000-519 = 481.
            var rolls = new Queue<float>(new[] { 0.1f, 0.0f });
            Vector2 as3 = RobotTeleportRules.PickDestinationAs3(
                1, false, new Vector2(1000f, 500f), 1, 1920f, 1000f, 60f, 70f, 40f, rolls.Dequeue);
            Assert.That(as3, Is.EqualTo(new Vector2(800f, 519f)));

            Vector2 portLocal = RobotTeleportRules.As3ToPortLocal(as3, 1000f);
            Assert.That(portLocal, Is.EqualTo(new Vector2(800f, 481f)));
            Assert.That(RobotTeleportRules.PortToAs3Local(portLocal, 1000f), Is.EqualTo(as3));

            // Attempt 10 ignores the target and rolls room-wide; clamps apply after snapping.
            var roomRolls = new Queue<float>(new[] { 0.0f, 0.0f });
            Vector2 clamped = RobotTeleportRules.PickDestinationAs3(
                10, false, new Vector2(1000f, 500f), 1, 1920f, 1000f, 60f, 70f, 40f, roomRolls.Dequeue);
            Assert.That(clamped.x, Is.EqualTo(60f), "x < scX clamps to scX");
            Assert.That(clamped.y, Is.EqualTo(110f), "y < scY + 40 clamps to scY + 40");

            // randomRoomOnly sends even attempts 1-9 to the room-wide arm.
            var wideRolls = new Queue<float>(new[] { 0.5f, 0.5f });
            Vector2 wide = RobotTeleportRules.PickDestinationAs3(
                1, true, new Vector2(1000f, 500f), 1, 1920f, 1000f, 60f, 70f, 40f, wideRolls.Dequeue);
            Assert.That(wide, Is.EqualTo(new Vector2(960f, 519f)));
        }

        [Test]
        public void WeaponScalingRules_MatchSubclassSetLevelFactors()
        {
            Assert.That(RobotWeaponScalingRules.FlamerSecondaryScale(0), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(RobotWeaponScalingRules.FlamerSecondaryScale(10), Is.EqualTo(2.2f).Within(1e-5f),
                "UnitGutsy.as:58 вЂ” 1 + level * 0.12");
            Assert.That(RobotWeaponScalingRules.RocketSecondaryScale(10), Is.EqualTo(2.0f).Within(1e-5f),
                "UnitSentinel.as:47 вЂ” 1 + level * 0.10");
            Assert.That(RobotWeaponScalingRules.ComposeDamageScale(2f, 2.2f, 1.5f), Is.EqualTo(6.6f).Within(1e-5f));
        }

        // в”Ђв”Ђ Jet-jump fuel integration / Gutsy damping в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ProtectJetJump_RechargesTo90OnGround_HeroTierTo500_AndDrainsInAir()
        {
            UnitDefinition def = MakeDefinition("protect", jumpForce: 12f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(100));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"),
                Is.EqualTo(RobotMovementRules.JumpFuelInitial), "UnitProtect.as:8 jump_n = 100");

            controller.SetGrounded(true);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            Assert.That(InvokeTryRobotJump(brain, 1f), Is.True);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(90),
                "grounded jump resets jump_n = jump_m (default 90)");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(3f).Within(1e-3f),
                "12 * 1 / 4 upward");

            controller.SetGrounded(false);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(89),
                "airborne jump burns one fuel");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(3f).Within(1e-3f));
            InvokeTryRobotJump(brain, 1f);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(6f).Within(1e-3f),
                "sustained thrust accumulates");

            // Fuel exhaustion stops the thrust: the decrement happens before the gate.
            SetPrivate(brain, typeof(RobotBrain), "_jumpFuel", 2);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(1));
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(3f).Within(1e-3f));

            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.Zero);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.Zero.Within(1e-4f),
                "jump_n <= 0 refuses the thrust even at dy > -jumpdy");

            // Hero tier 1 raises the ground recharge to 500.
            UnitDefinition heroDef = MakeDefinition("protect", jumpForce: 12f);
            CreateRobot(heroDef, Vector3.zero, out RobotController heroCtrl, out RobotBrain heroBrain, out _,
                out _, placementHero: "1");
            Assert.That(heroCtrl.HeroTier, Is.EqualTo(1), "precondition");
            heroCtrl.SetGrounded(true);
            heroCtrl.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(heroBrain, 1f);
            Assert.That(GetPrivate<int>(heroBrain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(500),
                "UnitProtect.as:41-44 вЂ” jump_m = 500 at hero tier 1");
        }

        [Test]
        public void SentinelJetJump_RechargesTo90_AndDrainsOnePerAirborneCall()
        {
            UnitDefinition def = MakeDefinition("sentinel", jumpForce: 6f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            controller.SetGrounded(true);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(90),
                "UnitSentinel.as:107 вЂ” jump_n = 90");
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(1.5f).Within(1e-3f));

            controller.SetGrounded(false);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(89));
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(1.5f).Within(1e-3f));
        }

        [Test]
        public void Eqd_InitialFuel100_ButInheritedJumpIsOneShot()
        {
            UnitDefinition def = MakeDefinition("eqd", jumpForce: 18f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"),
                Is.EqualTo(RobotMovementRules.EqdInitialFuel),
                "UnitEqd.as:8 declares jump_n = 100");

            controller.SetGrounded(true);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(18f).Within(1e-3f),
                "UnitAIRobot.jump вЂ” dy = -jumpdy * param1, not the /4 jet thrust");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_jumpFuel"), Is.EqualTo(100),
                "Eqd never consumes jump_n in the oracle");

            controller.SetGrounded(false);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 1f);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.Zero.Within(1e-4f),
                "UnitAIRobot.jump is gated on stay");
        }

        [Test]
        public void GutsyJump_AddsQuarterThrustAirborne_NoFuel_AndHoverDampingApplies()
        {
            UnitDefinition def = MakeDefinition("gutsy", jumpForce: 10f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            controller.SetGrounded(false);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            InvokeTryRobotJump(brain, 0.5f);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(1.25f).Within(1e-3f),
                "UnitGutsy.as:113-119 вЂ” no stay gate, jumpdy * 0.5 / 4");

            controller.SetVelocityPixelsPerFrame(new Vector2(0f, 10f));
            InvokeTryRobotJump(brain, 1f);
            Assert.That(controller.VelocityPixelsPerFrame.y, Is.EqualTo(10f).Within(1e-3f),
                "if(dy > -jumpdy) refuses at the cap");

            Vector2 damped = controller.ApplyPostGravityForcesToPixels(new Vector2(4f, -10f), 1f);
            Assert.That(damped.y, Is.EqualTo(-9f).Within(1e-4f),
                "UnitGutsy.as:44-51 forces() damping through the shared post-gravity seam");
            Vector2 rising = controller.ApplyPostGravityForcesToPixels(new Vector2(4f, 10f), 1f);
            Assert.That(rising.y, Is.EqualTo(10f).Within(1e-4f));

            UnitDefinition robobrainDef = MakeDefinition("robobrain", jumpForce: 10f);
            CreateRobot(robobrainDef, Vector3.zero, out RobotController rbController, out _, out _, out _);
            Vector2 control = rbController.ApplyPostGravityForcesToPixels(new Vector2(4f, -10f), 1f);
            Assert.That(control.y, Is.EqualTo(-10f).Within(1e-4f),
                "negative control: a non-Gutsy robot keeps its fall speed");
        }

        // в”Ђв”Ђ Gutsy wPosGutsy hold table + per-frame mount в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void WPosGutsy_TableTranscribed_AndResolveHoldAppliesOffsetAndRotation()
        {
            Assert.That(WeaponHoldPointMath.WPosGutsyRows.Length, Is.EqualTo(2));
            Assert.That(WeaponHoldPointMath.WPosGutsyRows[0].Length, Is.EqualTo(40));
            Assert.That(WeaponHoldPointMath.WPosGutsyRows[1].Length, Is.EqualTo(20));

            Assert.That(WeaponHoldPointMath.TryResolveWPosGutsy(0, 0, out var stay0), Is.True);
            Assert.That(stay0.X, Is.EqualTo(101));
            Assert.That(stay0.Y, Is.EqualTo(94));
            Assert.That(stay0.R, Is.EqualTo(160f).Within(1e-5f));

            Assert.That(WeaponHoldPointMath.TryResolveWPosGutsy(0, 39, out var stayLast), Is.True);
            Assert.That(stayLast.X, Is.EqualTo(101));
            Assert.That(stayLast.Y, Is.EqualTo(93));

            Assert.That(WeaponHoldPointMath.TryResolveWPosGutsy(1, 19, out var dieLast), Is.True);
            Assert.That(dieLast.X, Is.EqualTo(74));
            Assert.That(dieLast.Y, Is.EqualTo(106));
            Assert.That(dieLast.R, Is.EqualTo(75f).Within(1e-5f));

            Assert.That(WeaponHoldPointMath.TryResolveWPosGutsy(1, 999, out var clampedDie), Is.True);
            Assert.That(clampedDie.X, Is.EqualTo(74), "frame clamps to the row's last authored cell");
            Assert.That(WeaponHoldPointMath.TryResolveWPosGutsy(2, 0, out _), Is.False);

            // Gutsy's cell is 130x130 with no declared registration (-1,-1): visBmp = (-65, -120).
            // stay[0] в†’ (101-65)=36 px right, -(94-120)=26 px up from the feet.
            Vector2 hold = WeaponHoldPointMath.ResolveWPosGutsyHold(
                1f, 2f, 1f, new Vector2Int(130, 130), new Vector2Int(-1, -1), stay0, out float rot);
            Assert.That(hold.x, Is.EqualTo(1.36f).Within(1e-4f));
            Assert.That(hold.y, Is.EqualTo(2.26f).Within(1e-4f));
            Assert.That(rot, Is.EqualTo(160f).Within(1e-4f));

            Vector2 left = WeaponHoldPointMath.ResolveWPosGutsyHold(
                1f, 2f, -1f, new Vector2Int(130, 130), new Vector2Int(-1, -1), stay0, out _);
            Assert.That(left.x, Is.EqualTo(0.64f).Within(1e-4f), "x offset mirrors with storona");
            Assert.That(left.y, Is.EqualTo(2.26f).Within(1e-4f), "y does not mirror");

            Vector2 dieHold = WeaponHoldPointMath.ResolveWPosGutsyHold(
                1f, 2f, 1f, new Vector2Int(130, 130), new Vector2Int(-1, -1), dieLast, out float dieRot);
            Assert.That(dieHold.x, Is.EqualTo(1.09f).Within(1e-4f));
            Assert.That(dieHold.y, Is.EqualTo(2.14f).Within(1e-4f));
            Assert.That(dieRot, Is.EqualTo(75f).Within(1e-4f));
        }

        [Test]
        public void GutsyMount_ResolvesPerFrameHoldAndWeaponR_ForStayAndDieRows()
        {
            WeaponChance[] weapons =
            {
                new WeaponChance { weaponId = "roboplasma", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition def = MakeDefinition("gutsy", jumpForce: 10f, weapons: weapons);
            CreateRobot(def, new Vector3(1f, 2f, 0f),
                out RobotController controller, out _, out UnitAnimator animator,
                out _, withAnimator: true, factory: new StubProjectileFactory());

            EnemyWeaponMount primary = controller.WeaponMount;
            EnemyWeaponMount secondary = controller.SecondaryMount;
            Assert.That(primary, Is.Not.Null, "roboplasma mount built");
            Assert.That(secondary, Is.Not.Null, "robofire secondary built");
            Assert.That(primary.HoldRule, Is.EqualTo(WeaponHoldRule.WPosTable));

            animator.SetState("stay");
            Assert.That(animator.CurrentFrame, Is.Zero);

            Vector2 hold0 = primary.ResolveHoldPoint();
            Assert.That(hold0.x, Is.EqualTo(1.36f).Within(1e-4f));
            Assert.That(hold0.y, Is.EqualTo(2.26f).Within(1e-4f),
                "the gun sits at the authored hover offset, not the body centre");

            primary.Tick(1f / 30f);
            secondary.Tick(1f / 30f);
            Assert.That(primary.Controller.State.WeaponRDeg, Is.EqualTo(160f).Within(1e-4f),
                "weaponR = wPosGutsy frame 0 r = 160");
            Assert.That(secondary.Controller.State.WeaponRDeg, Is.EqualTo(160f).Within(1e-4f));

            animator.AdvanceFrame(); // frame 1
            Assert.That(animator.CurrentFrame, Is.EqualTo(1));
            Vector2 hold1 = primary.ResolveHoldPoint();
            Assert.That(hold1.x, Is.EqualTo(1.36f).Within(1e-4f));
            Assert.That(hold1.y, Is.EqualTo(2.27f).Within(1e-4f),
                "stay frame 1 is (101,93) вЂ” one pixel higher than frame 0");

            // Die row: row 1, frame 19 в†’ (74,106,75), offset 9 px right / 14 px up.
            animator.SetState("die");
            Assert.That(animator.CurrentFrame, Is.Zero);
            for (int i = 0; i < 19; i++) animator.AdvanceFrame();
            Assert.That(animator.CurrentFrame, Is.EqualTo(19));

            Vector2 dieHold = primary.ResolveHoldPoint();
            Assert.That(dieHold.x, Is.EqualTo(1.09f).Within(1e-4f));
            Assert.That(dieHold.y, Is.EqualTo(2.14f).Within(1e-4f));

            primary.Tick(1f / 30f);
            Assert.That(primary.Controller.State.WeaponRDeg, Is.EqualTo(75f).Within(1e-4f),
                "die frame 19 r = 75");
        }

        // в”Ђв”Ђ Metal impacts в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ImpactSoundResolver_ReturnsMetalForMechanical_AndFleshForLiving()
        {
            UnitDefinition robotDef = MakeDefinition("robobrain", jumpForce: 0f, mechanical: true);
            GameObject robotGo = CreateRobot(robotDef, Vector3.zero,
                out RobotController robot, out _, out _, out _);
            var robotCollider = robotGo.GetComponent<Collider2D>();
            Assert.That(robotCollider, Is.Not.Null, "precondition");
            Assert.That(ImpactSoundResolver.DetectMaterial(robotCollider), Is.EqualTo(SurfaceMaterial.Metal),
                "UnitAIRobot.as:54 sets mat = 1 в†’ hit_metal + iskr_bul");

            UnitDefinition livingDef = MakeDefinition("living", jumpForce: 0f, mechanical: false);
            GameObject livingGo = CreateRobot(livingDef, Vector3.zero,
                out RobotController _, out _, out _, out _);
            Assert.That(ImpactSoundResolver.DetectMaterial(livingGo.GetComponent<Collider2D>()),
                Is.EqualTo(SurfaceMaterial.Flesh));

            Assert.That(ImpactSoundResolver.DetectMaterial(null), Is.EqualTo(SurfaceMaterial.Default));
        }

        // в”Ђв”Ђ Secondary level scaling в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void SecondaryWeaponLevelScaling_GutsyFlamer12PercentVariantDoubles_SentinelRocket10Percent()
        {
            WeaponChance[] gutsyWeapons =
            {
                new WeaponChance { weaponId = "roboplasma", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition gutsyDef = MakeDefinition("gutsy", jumpForce: 10f, weapons: gutsyWeapons);
            CreateRobot(gutsyDef, Vector3.zero,
                out RobotController gutsy, out _, out _, out _, factory: new StubProjectileFactory(), level: 10);

            Assert.That(gutsy.WeaponMount, Is.Not.Null);
            Assert.That(gutsy.SecondaryMount, Is.Not.Null);
            Assert.That(gutsy.WeaponMount.Controller.State.DamageScale, Is.EqualTo(1f + 10f * 0.07f).Within(1e-4f),
                "primary roboplasma keeps the base 7 % level scale");
            Assert.That(gutsy.SecondaryMount.Controller.State.DamageScale, Is.EqualTo(1f + 10f * 0.12f).Within(1e-4f),
                "UnitGutsy.as:58 вЂ” robofire scales Г—(1 + level * 0.12)");

            UnitDefinition gutsyOneDef = MakeDefinition("gutsy1", jumpForce: 12f, weapons: gutsyWeapons);
            CreateRobot(gutsyOneDef, Vector3.zero,
                out RobotController gutsyOne, out _, out _, out _,
                factory: new StubProjectileFactory(), level: 10);
            Assert.That(gutsyOne.SecondaryMount.Controller.State.DamageScale,
                Is.EqualTo(2f * (1f + 10f * 0.12f)).Within(1e-4f),
                "gutsy1 doubles robofire and composes with the 12 % level factor");

            WeaponChance[] sentinelWeapons =
            {
                new WeaponChance { weaponId = "robogatl", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition sentinelDef = MakeDefinition("sentinel", jumpForce: 6f, weapons: sentinelWeapons);
            CreateRobot(sentinelDef, Vector3.zero,
                out RobotController sentinel, out _, out _, out _,
                factory: new StubProjectileFactory(), level: 10);
            Assert.That(sentinel.SecondaryMount, Is.Not.Null);
            Assert.That(sentinel.WeaponMount.Controller.State.DamageScale, Is.EqualTo(1f + 10f * 0.07f).Within(1e-4f));
            Assert.That(sentinel.SecondaryMount.Controller.State.DamageScale, Is.EqualTo(1f + 10f * 0.10f).Within(1e-4f),
                "UnitSentinel.as:47 вЂ” robomlau scales Г—(1 + level * 0.10)");
        }

        // в”Ђв”Ђ Death: hide weapons + metal debris / explosions в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void StandardRobotDeath_RemovedCorpse_HidesBothWeapons_AndEmitsFourMetalPlusMiniexpl()
        {
            WeaponChance[] weapons =
            {
                new WeaponChance { weaponId = "robolaser", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition def = MakeDefinition("robobrain", jumpForce: 0f, leavesCorpse: false, weapons: weapons);
            GameObject go = CreateRobot(def, new Vector3(2f, 3f, 0f),
                out RobotController controller, out _, out _, out _,
                factory: new StubProjectileFactory());
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            ITileQueryService query = EmptyQuery(20, 25);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);

            EnemyWeaponMount mount = controller.WeaponMount;
            Assert.That(mount, Is.Not.Null);
            AssertHiddenWeapons(mount, null, expectedHidden: false);

            controller.TakeDamage(1000f);

            Assert.That(controller.IsCorpseRemoved, Is.True, "trup='0' removes the corpse");
            AssertHiddenWeapons(mount, null, expectedHidden: true);
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(4), "UnitAIRobot.as:112 newPart('metal', 4)");
            Assert.That(CountEmits(world, "miniexpl"), Is.EqualTo(1), "UnitAIRobot.as:113 newPart('miniexpl')");
            Assert.That(CountEmits(world, "expl"), Is.Zero);

            Vector2 expected = BodyCentreAs3(go, 2f, 3f, 0.7f, query);
            foreach (var emit in world.Emits)
            {
                if (emit.Id == "metal" || emit.Id == "miniexpl")
                {
                    Assert.That(emit.X, Is.EqualTo(expected.x).Within(0.01f), emit.Id + " anchors at body centre X");
                    Assert.That(emit.Y, Is.EqualTo(expected.y).Within(0.01f), emit.Id + " anchors at body centre Y");
                }
            }
        }

        [Test]
        public void SentinelDeath_RemovedCorpse_HidesBothWeapons_EmitsTwelveMetalAndExpl_NoMiniexpl()
        {
            WeaponChance[] weapons =
            {
                new WeaponChance { weaponId = "robogatl", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition def = MakeDefinition("sentinel", jumpForce: 6f, leavesCorpse: false, weapons: weapons);
            GameObject go = CreateRobot(def, new Vector3(2f, 3f, 0f),
                out RobotController controller, out _, out _, out _,
                factory: new StubProjectileFactory());
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            ITileQueryService query = EmptyQuery(20, 25);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);

            EnemyWeaponMount primary = controller.WeaponMount;
            EnemyWeaponMount secondary = controller.SecondaryMount;
            Assert.That(primary, Is.Not.Null);
            Assert.That(secondary, Is.Not.Null);
            AssertHiddenWeapons(primary, secondary, expectedHidden: false);

            controller.TakeDamage(1000f);

            Assert.That(controller.IsCorpseRemoved, Is.True);
            AssertHiddenWeapons(primary, secondary, expectedHidden: true);
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(12), "UnitSentinel.as:53 newPart('metal', 12)");
            Assert.That(CountEmits(world, "expl"), Is.EqualTo(1), "UnitSentinel.as:37 dropLoot newPart('expl')");
            Assert.That(CountEmits(world, "miniexpl"), Is.Zero, "Sentinel.expl() replaces the base burst");

            Vector2 expected = BodyCentreAs3(go, 2f, 3f, 0.7f, query);
            foreach (var emit in world.Emits)
            {
                Assert.That(emit.X, Is.EqualTo(expected.x).Within(0.01f), emit.Id);
                Assert.That(emit.Y, Is.EqualTo(expected.y).Within(0.01f), emit.Id);
            }
        }

        [Test]
        public void SentinelDeath_NormalCorpse_HidesWeapons_EmitsExplOnly()
        {
            WeaponChance[] weapons =
            {
                new WeaponChance { weaponId = "robogatl", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition def = MakeDefinition("sentinel", jumpForce: 6f, leavesCorpse: true, weapons: weapons);
            CreateRobot(def, new Vector3(2f, 3f, 0f),
                out RobotController controller, out _, out _, out _,
                factory: new StubProjectileFactory());
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(EmptyQuery(20, 25));
            controller.SetParticleEmitter(emitter);

            controller.TakeDamage(controller.CurrentHealth);

            Assert.That(controller.IsCorpseRemoved, Is.False, "ordinary death leaves a body");
            AssertHiddenWeapons(controller.WeaponMount, controller.SecondaryMount, expectedHidden: true);
            Assert.That(CountEmits(world, "expl"), Is.EqualTo(1),
                "dropLoot's expl runs even when the body remains");
            Assert.That(CountEmits(world, "metal"), Is.Zero, "expl() only runs on the exterminate arm");
            Assert.That(CountEmits(world, "miniexpl"), Is.Zero);
        }

        [Test]
        public void StandardRobotDeath_NormalCorpse_HidesWeapon_NoDebris()
        {
            WeaponChance[] weapons =
            {
                new WeaponChance { weaponId = "robolaser", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            UnitDefinition def = MakeDefinition("robobrain", jumpForce: 0f, leavesCorpse: true, weapons: weapons);
            CreateRobot(def, Vector3.zero, out RobotController controller, out _, out _, out _,
                factory: new StubProjectileFactory());
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(EmptyQuery(20, 25));
            controller.SetParticleEmitter(emitter);

            controller.TakeDamage(controller.CurrentHealth);

            Assert.That(controller.IsCorpseRemoved, Is.False);
            AssertHiddenWeapons(controller.WeaponMount, null, expectedHidden: true);
            Assert.That(world.Emits.Count, Is.Zero, "a body that remains throws no metal");
        }

        // в”Ђв”Ђ Traversal integration в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Alert_WhenTargetAbove_RobotJumps()
        {
            UnitDefinition def = MakeDefinition("protect", jumpForce: 12f);
            GameObject go = CreateRobot(def, new Vector3(0f, 10f, 0f),
                out RobotController controller, out RobotBrain brain, out _, out _);
            controller.SetGrounded(true);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);

            // Target aim point 1535 px (feet 1500 + mid-height 35) is well above self top 1070.
            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLastKnownTargetPosition = true;
            brain.Blackboard.LastKnownTargetPosition = new Vector2(200f, 1535f);
            brain.Blackboard.AlertTimerTicks = 0;
            brain.Blackboard.StateTimerTicks = 100;
            brain.SetState(EnemyAIState.Alert);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);
            SetPrivate(brain, typeof(RobotBrain), "_tPort", 0);

            brain.SimTick(2);

            Assert.That(controller.VelocityPixelsPerFrame.y, Is.GreaterThan(0f),
                "UnitAIRobot.as:413-414 + 476-479 вЂ” state 2 with aiVNapr < 0 calls jump(1)");
        }

        [Test]
        public void CombatChase_WhenTargetMoreThan80Below_SetsDropThroughLevel()
        {
            UnitDefinition def = MakeDefinition("robobrain", jumpForce: 0f);
            GameObject go = CreateRobot(def, new Vector3(0f, 10f, 0f),
                out RobotController controller, out RobotBrain brain, out _, out _);
            UnitController target = CreateTarget(new Vector3(5f, 7f, 0f));
            // target centre 735; self top 1000+70 = 1070 в†’ celDY = 335 > 80.

            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.TargetDistance = 500f;
            brain.Blackboard.TargetDeltaX = 500f;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.SetState(EnemyAIState.CombatChase);

            bool dropped = false;
            for (int i = 0; i < 40 && !dropped; i++)
            {
                SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 2); // SimTick ticks it to 1, the %15 phase
                brain.SimTick(2);
                dropped = controller.UnitState.DropThroughPlatforms;
            }

            Assert.That(dropped, Is.True,
                "UnitAIRobot.as:375-383 вЂ” aiTCh % 15 == 1, isrnd(0.9), celDY > 80 в†’ throu = true; " +
                "SetDropThroughPlatforms carries it to the unit");
        }

        [Test]
        public void ProtectFootsteps_PlayMetalstepOnWalkFootfallFramesOnly()
        {
            UnitDefinition def = MakeDefinition("protect", jumpForce: 12f);
            var sound = new RecordingSoundService();
            CreateRobot(def, new Vector3(1f, 2f, 0f),
                out RobotController controller, out RobotBrain brain, out UnitAnimator animator,
                out _, withAnimator: true, sound: sound);

            controller.SetGrounded(true);
            animator.SetState("walk");
            for (int i = 0; i < 4; i++) animator.AdvanceFrame();
            Assert.That(animator.CurrentFrame, Is.EqualTo(4));

            InvokePrivate(brain, typeof(RobotBrain), "UpdateRobotFootsteps");
            Assert.That(sound.Plays.Count, Is.EqualTo(1));
            Assert.That(sound.Plays[0].Id, Does.StartWith("metalstep4"),
                "UnitPon.as:91-94 + UnitProtect.as:84 вЂ” walk frame 4 selects metalstep4");
            Assert.That(sound.Plays[0].Volume, Is.EqualTo(0.25f).Within(1e-4f));

            // Same frame again is held: no replay.
            InvokePrivate(brain, typeof(RobotBrain), "UpdateRobotFootsteps");
            Assert.That(sound.Plays.Count, Is.EqualTo(1), "a held frame does not replay the sample");

            // Frame 5 is not a footfall for the walk group.
            animator.AdvanceFrame();
            Assert.That(animator.CurrentFrame, Is.EqualTo(5));
            InvokePrivate(brain, typeof(RobotBrain), "UpdateRobotFootsteps");
            Assert.That(sound.Plays.Count, Is.EqualTo(1), "frame 5 is not a walk footfall");

            // Sentinel does not call sndStep in animate() в†’ no metalstep.
            UnitDefinition sentinelDef = MakeDefinition("sentinel", jumpForce: 6f);
            var sentinelSound = new RecordingSoundService();
            CreateRobot(sentinelDef, Vector3.zero,
                out RobotController sCtrl, out RobotBrain sBrain, out UnitAnimator sAnim,
                out _, withAnimator: true, sound: sentinelSound);
            sCtrl.SetGrounded(true);
            sAnim.SetState("walk");
            for (int i = 0; i < 4; i++) sAnim.AdvanceFrame();
            InvokePrivate(sBrain, typeof(RobotBrain), "UpdateRobotFootsteps");
            Assert.That(sentinelSound.Plays.Count, Is.Zero);
        }

        // в”Ђв”Ђ Eqd actPort в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void EqdActPort_Teleports_ConsumesCharge_ArmsCooldownAmbush_AndEmitsTeleFx()
        {
            UnitDefinition def = MakeDefinition("eqd", jumpForce: 18f);
            GameObject go = CreateRobot(def, new Vector3(5f, 5f, 0f),
                out RobotController controller, out RobotBrain brain, out _, out _,
                tileQuery: EmptyQuery(20, 25));

            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(EmptyQuery(20, 25));
            controller.SetParticleEmitter(emitter);
            var sound = new RecordingSoundService();
            controller.SetWeaponServices(null, null, sound);

            UnitController target = CreateTarget(new Vector3(5f, 8f, 0f));
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;

            Vector3 before = go.transform.position;
            object result = InvokePrivateResult(brain, typeof(RobotBrain), "TryActPort",
                false, 2);
            Assert.That(result, Is.EqualTo(true), "an empty room has a free destination within 20 tries");

            Assert.That(Vector2.Distance(go.transform.position, before), Is.GreaterThan(0.01f),
                "the Eqd moved to the chosen snapping point");
            Assert.That(controller.VelocityPixelsPerFrame, Is.EqualTo(Vector2.zero));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_kolPort"), Is.EqualTo(4),
                "kol_port starts at 5 and decrements per teleport");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_tPort"),
                Is.InRange(150, 239), "found-target cooldown = floor(random * 90) + 150");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_familyState"), Is.EqualTo(5),
                "aiState = 5 ambush pause");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_aiTCh"),
                Is.InRange(20, 49), "aiTCh = floor(random * 30) + 20");
            Assert.That(brain.Blackboard.AlertTimerTicks, Is.Zero, "aiSpok = 0 after teleport");
            Assert.That(GetPrivate<bool>(brain, typeof(RobotBrain), "_portAmbush"), Is.True);

            Assert.That(CountEmits(world, "tele"), Is.EqualTo(1), "departure flash");
            Assert.That(CountEmits(world, "teleport"), Is.EqualTo(1), "arrival flash");
            var tele = world.Emits.Find(e => e.Id == "tele");
            Assert.That(tele.Spec, Is.Not.Null);
            Assert.That(tele.Spec.Kol, Is.EqualTo(30), "kol: 30");
            Assert.That(tele.Spec.RX, Is.EqualTo(60f).Within(1e-3f), "rx: scX");
            Assert.That(tele.Spec.RY, Is.EqualTo(70f).Within(1e-3f), "ry: scY");
            Assert.That(sound.Plays.Exists(p => p.Id == "teleport"), Is.True,
                "arrival plays the teleport sample");

            // Cooldown blocks an immediate second teleport.
            Assert.That(InvokePrivateResult(brain, typeof(RobotBrain), "TryActPort", false, 3),
                Is.EqualTo(false));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_kolPort"), Is.EqualTo(4));

            // t_port drains at the head of SimTick.
            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLineOfSight = false;
            SetPrivate(brain, typeof(RobotBrain), "_tPort", 10);
            brain.SetState(EnemyAIState.Idle);
            brain.SimTick(4);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_tPort"), Is.EqualTo(9));
        }

        [Test]
        public void EqdActPort_HeroTierStartsWithTwentyCharges_AndNoTargetUses30_119Cooldown()
        {
            UnitDefinition def = MakeDefinition("eqd", jumpForce: 18f);
            CreateRobot(def, new Vector3(5f, 5f, 0f),
                out RobotController controller, out RobotBrain brain, out _, out _,
                tileQuery: EmptyQuery(20, 25), placementHero: "1");

            Assert.That(controller.HeroTier, Is.EqualTo(1));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_kolPort"), Is.EqualTo(20),
                "UnitAIRobot.as:64-67 вЂ” hero == 1 sets kol_port = 20");

            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLastKnownTargetPosition = false;
            brain.Blackboard.HasHeardNoise = false;

            Assert.That(InvokePrivateResult(brain, typeof(RobotBrain), "TryActPort", true, 2),
                Is.EqualTo(true));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_kolPort"), Is.EqualTo(19));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_tPort"),
                Is.InRange(30, 119), "no target: floor(random * 90) + 30");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_familyState"), Is.Not.EqualTo(5),
                "the ambush pause only arms when a target is found");
        }

        [Test]
        public void EqdActPort_BlockedRoom_DoesNotTeleport_OrConsumeCharge()
        {
            UnitDefinition def = MakeDefinition("eqd", jumpForce: 18f);
            string[] walls = new string[25];
            for (int i = 0; i < walls.Length; i++) walls[i] = "####################";
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(walls);
            var query = new UnifiedTileQueryService(room);

            GameObject go = CreateRobot(def, new Vector3(5f, 5f, 0f),
                out RobotController controller, out RobotBrain brain, out _, out _,
                tileQuery: query);

            Vector3 before = go.transform.position;
            object result = InvokePrivateResult(brain, typeof(RobotBrain), "TryActPort", false, 2);

            Assert.That(result, Is.EqualTo(false), "every one of the 20 candidates collides with wall tiles");
            Assert.That(go.transform.position, Is.EqualTo(before), "a refused teleport does not move the body");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_kolPort"), Is.EqualTo(5));
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_tPort"), Is.Zero);
        }

        // в”Ђв”Ђ Fixtures & doubles в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private sealed class TestRobotController : RobotController
        {
            protected override bool DropsLootOnDeath => false;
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
                trot = Anim(17),
                run = Anim(8),
                jump = Anim(1),
                die = Anim(20, replay: false, row: 1),
                death = Anim(1, replay: false, row: 1),
                fall = Anim(0, replay: false, row: 1),
            };
        }

        private UnitDefinition MakeDefinition(
            string id,
            float jumpForce = 10f,
            bool leavesCorpse = true,
            WeaponChance[] weapons = null,
            bool mechanical = true)
        {
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = id;
            def.moveSpeed = 4f;
            def.runMultiplier = 2f;
            def.ear = 1f;
            def.fraction = FactionType.Robot;
            def.isMechanical = mechanical;
            def.isMech = false;
            def.health = 100;
            def.armor = 0;
            def.magicArmor = 0;
            def.armorHealth = 0;
            def.armourQuality = 0f;
            def.aiDistance = 1000;
            def.detectionDistance = 400;
            def.width = 0.6f;
            def.height = 0.7f;
            def.jumpForce = jumpForce;
            def.canSwim = false;
            def.leavesCorpse = leavesCorpse;
            def.bloodType = BloodType.None;
            def.spriteDimensions = new Vector2Int(130, 130);
            def.registrationPoint = new Vector2Int(-1, -1);
            def.weapons = weapons ?? Array.Empty<WeaponChance>();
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
            string placementHero = null,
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

            if (!string.IsNullOrEmpty(placementHero))
            {
                var placement = new UnitInstance { unitId = definition.id };
                placement.attributes.Add(new MapObjectAttributeData { key = "hero", value = placementHero });
                controller.ApplyPlacement(placement);
            }

            if (tileQuery != null)
            {
                controller.SetTileQuery(tileQuery);
            }

            brain.Initialize(tileQuery, null);
            return go;
        }

        private UnitController CreateTarget(Vector3 position)
        {
            var go = new GameObject("TargetUnit");
            go.transform.position = position;
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();

            UnitDefinition def = MakeDefinition("target", jumpForce: 0f, mechanical: false);
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(def, new UnitStats(100f, 0f));
            return controller;
        }

        private static ITileQueryService EmptyQuery(int width, int height)
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(width, height);
            return new UnifiedTileQueryService(room);
        }

        private static Vector2 BodyCentreAs3(GameObject go, float x, float y, float heightUnits,
                                             ITileQueryService query)
        {
            Vector3 world = new Vector3(x, y + heightUnits * 0.5f, 0f);
            return WorldCoordinates.UnityWorldToAs3RoomLocal(
                world, query.OriginPixel, query.Room.height);
        }

        private static void AssertHiddenWeapons(EnemyWeaponMount primary, EnemyWeaponMount secondary,
                                                bool expectedHidden)
        {
            AssertWeaponPresenterState(primary, expectedHidden);
            AssertWeaponPresenterState(secondary, expectedHidden);
        }

        private static void AssertWeaponPresenterState(EnemyWeaponMount mount, bool expectedHidden)
        {
            if (mount == null) return;

            WeaponPresenter[] presenters = mount.GetComponentsInChildren<WeaponPresenter>(true);
            Assert.That(presenters.Length, Is.GreaterThan(0), "the mount has a held-weapon presenter");
            foreach (WeaponPresenter presenter in presenters)
            {
                Assert.That(presenter.gameObject.activeSelf, Is.EqualTo(!expectedHidden),
                    "SetHeldVisualVisible(" + (!expectedHidden) + ") must drive the vis child");
            }
        }

        private static int CountEmits(RecordingParticleWorld world, string id)
            => world.Emits.FindAll(e => e.Id == id).Count;

        private static bool InvokeTryRobotJump(RobotBrain brain, float force)
        {
            MethodInfo method = typeof(RobotBrain).GetMethod(
                "TryRobotJump", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, "RobotBrain.TryRobotJump was renamed");
            return (bool)method.Invoke(brain, new object[] { force });
        }

        private static object InvokePrivateResult(object target, Type declaring, string name, params object[] args)
        {
            MethodInfo method = declaring.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"{declaring.Name}.{name} was renamed");
            return method.Invoke(target, args);
        }

        private static void InvokePrivate(object target, Type declaring, string name)
            => InvokePrivateResult(target, declaring, name);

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


