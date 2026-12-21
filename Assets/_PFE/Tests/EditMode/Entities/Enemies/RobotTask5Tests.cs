using System;
using System.Collections.Generic;
using System.Reflection;
using MessagePipe;
using NUnit.Framework;
using PFE.Core;
using PFE.Core.Messages;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Combat;
using PFE.Sim.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Physics;
using PFE.Systems.Weapons;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using PFE.Tests.Editor.Core;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-05 вЂ” bespoke flying robot <c>UnitDron</c> (<c>dron1..3</c>, <c>dront</c>): the ported
    /// <c>control()</c> state machine, the <c>forces()</c> clamp without the base flyer deadzone,
    /// <c>dron3</c>'s bullet deflection, and the mega drone's <c>visualMegaDron</c> + 1.5Г— scale.
    /// </summary>
    [TestFixture]
    public class RobotTask5Tests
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
            DamageEventFeed.Default.Clear();
        }

        // в”Ђв”Ђ Pure rules в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void DroneRules_IdentitySpeedsAndStateDerivation()
        {
            Assert.That(DroneRules.AttackDistancePixels, Is.EqualTo(250f), "UnitDron.as:21 atkDist = 250");
            Assert.That(DroneRules.MaxSpok, Is.EqualTo(30), "Unit.as:362 maxSpok = 30");
            Assert.That(DroneRules.BulletDeflectionCooldownTicks, Is.EqualTo(45), "UnitDron.as:353 t_krut = 45");
            Assert.That(DroneRules.MegaDronVisualScale, Is.EqualTo(1.5f), "UnitDron.as:74 scale 1.5");
            Assert.That(DroneRules.RunSpeedRatio, Is.EqualTo(3f), "UnitDron.as:66 runSpeed = maxSpeed * 3");

            // tr recovery from the composed unit id (UnitDron.as:54-57).
            Assert.That(DroneRules.VariantFor("dront"), Is.EqualTo(100));
            Assert.That(DroneRules.VariantFor("dron1"), Is.EqualTo(1));
            Assert.That(DroneRules.VariantFor("dron2"), Is.EqualTo(2));
            Assert.That(DroneRules.VariantFor("dron3"), Is.EqualTo(3));
            Assert.That(DroneRules.VariantFor("dron"), Is.EqualTo(0));
            Assert.That(DroneRules.VariantFor("dronx"), Is.EqualTo(0));
            Assert.That(DroneRules.VariantFor(null), Is.EqualTo(0));

            // aiAgr: only dron2 and dront (UnitDron.as:72-81).
            Assert.That(DroneRules.IsAggressive(2), Is.True);
            Assert.That(DroneRules.IsAggressive(100), Is.True);
            Assert.That(DroneRules.IsAggressive(1), Is.False);
            Assert.That(DroneRules.IsAggressive(3), Is.False);
            Assert.That(DroneRules.IsMegaDron(100), Is.True);
            Assert.That(DroneRules.IsMegaDron(3), Is.False);
            Assert.That(DroneRules.HasBulletDeflection(3), Is.True);
            Assert.That(DroneRules.HasBulletDeflection(1), Is.False);
            Assert.That(DroneRules.HidesUnitName("dront"), Is.True, "UnitDron.as:76 nazv = \"\"");
            Assert.That(DroneRules.HidesUnitName("dron1"), Is.False);

            // walkSpeed = maxSpeed, runSpeed = 3Г—; idle walks, every other state runs.
            Assert.That(DroneRules.WalkSpeed(6f), Is.EqualTo(6f));
            Assert.That(DroneRules.RunSpeed(6f), Is.EqualTo(18f));
            Assert.That(DroneRules.MaxSpeedForState(6f, 18f, 0), Is.EqualTo(6f));
            Assert.That(DroneRules.MaxSpeedForState(6f, 18f, 1), Is.EqualTo(18f));
            Assert.That(DroneRules.MaxSpeedForState(6f, 18f, 2), Is.EqualTo(18f));
            Assert.That(DroneRules.MaxSpeedForState(6f, 18f, 3), Is.EqualTo(18f));

            // aiSpok -> aiState (UnitDron.as:163-172): 0 idle, 1..29 investigate, >=30 aggro.
            Assert.That(DroneRules.StateFromSpok(0), Is.EqualTo(DroneRules.StateIdle));
            Assert.That(DroneRules.StateFromSpok(1), Is.EqualTo(DroneRules.StateInvestigate));
            Assert.That(DroneRules.StateFromSpok(29), Is.EqualTo(DroneRules.StateInvestigate));
            Assert.That(DroneRules.StateFromSpok(30), Is.EqualTo(DroneRules.StateAggro));
            Assert.That(DroneRules.StateFromSpok(40), Is.EqualTo(DroneRules.StateAggro));

            // Attack distance gates are strict > / < at 250 px.
            Assert.That(DroneRules.IsBeyondAttackDistance(250f * 250f + 1f), Is.True);
            Assert.That(DroneRules.IsBeyondAttackDistance(250f * 250f), Is.False);
            Assert.That(DroneRules.IsBeyondAttackDistance(250f * 250f - 1f), Is.False);
        }

        [Test]
        public void DroneRules_ThrustFloatDriftForcesLeanAndSpinner()
        {
            // AS3 norma(spd, max): shortens to the cap, leaves a shorter vector alone.
            Vector2 clamped = DroneRules.ClampThrust(new Vector2(300f, 400f), 2f);
            Assert.That(clamped.magnitude, Is.EqualTo(2f).Within(1e-5f));
            Assert.That(clamped.x, Is.EqualTo(1.2f).Within(1e-5f));
            Assert.That(clamped.y, Is.EqualTo(1.6f).Within(1e-5f));
            Assert.That(DroneRules.ClampThrust(new Vector2(1f, 0f), 4f), Is.EqualTo(new Vector2(1f, 0f)));

            // Steering branch (UnitDron.as:250-267).
            Assert.That(DroneRules.ShouldCloseIn(true, 1_000_000f, DroneRules.StateAggro), Is.True,
                "aiAgr always closes in, however far");
            Assert.That(DroneRules.ShouldCloseIn(false, 100f * 100f, DroneRules.StateIdle), Is.True,
                "inside 250 px the idle drone closes in");
            Assert.That(DroneRules.ShouldCloseIn(false, 250f * 250f, DroneRules.StateIdle), Is.False,
                "at exactly 250 px the strict < fails and the drone floats");
            Assert.That(DroneRules.ShouldCloseIn(false, 300f * 300f, DroneRules.StateInvestigate), Is.True,
                "aiState 2 always closes in");
            Assert.That(DroneRules.ShouldCloseIn(false, 300f * 300f, DroneRules.StateAggro), Is.False,
                "a non-aggressive aggro drone outside 250 px floats");

            // Sinusoidal float drift (UnitDron.as:260-267) вЂ” AS3 y-down pair.
            Vector2 drift = DroneRules.FloatDrift(0.97f, 2f);
            Assert.That(drift.x, Is.EqualTo(Mathf.Sin(0.97f) * 2f).Within(1e-5f));
            Assert.That(drift.y, Is.EqualTo(Mathf.Cos(0.97f) * 2f).Within(1e-5f));

            // UnitDron.forces(): NO brake deadzone; clamps the speed vector to maxSpeed and damps 0.9 in water.
            Vector2 bob = DroneRules.ApplyDroneForces(new Vector2(0f, 0.5f), 8f, isPlav: false, rateFrames: 1f);
            Assert.That(bob, Is.EqualTo(new Vector2(0f, 0.5f)),
                "a 0.5 px/frame bob survives: the drone arm has no brake deadzone (dron3 brake = 2)");
            Vector2 over = DroneRules.ApplyDroneForces(new Vector2(30f, 40f), 10f, isPlav: false, rateFrames: 1f);
            Assert.That(over.magnitude, Is.EqualTo(10f).Within(1e-4f));
            Assert.That(over.x, Is.EqualTo(6f).Within(1e-4f));
            Assert.That(over.y, Is.EqualTo(8f).Within(1e-4f));
            Vector2 wet = DroneRules.ApplyDroneForces(new Vector2(10f, 0f), 10f, isPlav: true, rateFrames: 1f);
            Assert.That(wet.x, Is.EqualTo(9f).Within(1e-4f), "isPlav damps 0.9 per frame");

            // Lean (UnitDron.as:154-155).
            Assert.That(DroneRules.StepLean(0f, 4f), Is.EqualTo(1.5f).Within(1e-5f), "(dx * 1.5 - 0) / 4");
            Assert.That(DroneRules.StepLean(1.5f, 4f), Is.EqualTo(2.625f).Within(1e-5f));
            Assert.That(DroneRules.VisualRotationDegrees(2f, 1), Is.EqualTo(2f));
            Assert.That(DroneRules.VisualRotationDegrees(2f, -1), Is.EqualTo(-2f));

            // vis.dis spinner (UnitDron.as:157-170).
            Assert.That(DroneRules.DisSpinnerTriggers(true, 16), Is.True, "aiTCh % 15 == 1");
            Assert.That(DroneRules.DisSpinnerTriggers(true, 15), Is.False);
            Assert.That(DroneRules.DisSpinnerTriggers(false, 16), Is.False, "needs a celUnit");
            Assert.That(DroneRules.StepDisAlpha(1f), Is.EqualTo(0.8f).Within(1e-5f));
            Assert.That(DroneRules.StepDisAlpha(0.2f), Is.EqualTo(0f).Within(1e-5f));
            Assert.That(DroneRules.StepDisAlpha(0.1f), Is.EqualTo(0.1f).Within(1e-5f),
                "alpha > 0.1 is the strict gate; below it the spinner hides without further decrement");
        }

        [Test]
        public void DroneRules_BulletDeflectionGatesAndImpulse()
        {
            // Gates in the oracle's order (UnitDron.as:323-329).
            Assert.That(DroneRules.ShouldDeflectBullet(1, 0, false, 30f, false, true, 5f, () => 0.9f), Is.False,
                "only tr == 3 deflects");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 1, false, 30f, false, true, 5f, () => 0.9f), Is.False,
                "t_krut > 0 makes the drone immune to deflection (hits land normally)");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, true, 30f, false, true, 5f, () => 0.9f), Is.False,
                "param1.targetObj == this always lands");

            int rolls = 0;
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 1000f, false, true, 5f, () => { rolls++; return 0f; }),
                Is.False, "vel >= 1000 cannot be deflected");
            Assert.That(rolls, Is.Zero, "the vel >= 1000 arm short-circuits before any Math.random() draw");

            // Ranged: bypass chance = vel / 300 (tipBullet == 0).
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 150f, false, true, 5f, () => 0.49f), Is.False,
                "150 / 300 = 0.5; 0.49 < 0.5 в†’ the round lands normally");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 150f, false, true, 5f, () => 0.51f), Is.True,
                "0.51 > 0.5 в†’ deflected");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 30f, false, true, 5f, () => 0.09f), Is.False);
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 30f, false, true, 5f, () => 0.11f), Is.True);
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 0f, false, false, 0f, () => 0f), Is.True,
                "zero-speed / contextless shots are always deflected");

            // Melee: bypass chance = 6 / weapon.rapid (tipBullet == 1).
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 0f, true, true, 10f, () => 0.59f), Is.False,
                "rapid 10 в†’ 6/10 = 0.6; 0.59 lands");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 0f, true, true, 10f, () => 0.61f), Is.True,
                "0.61 deflects the swing");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 0f, true, true, 0f, () => 0f), Is.False,
                "6 / 0 = Infinity в†’ always lands (rapid 0 is unreachable in data but the oracle divides)");
            Assert.That(DroneRules.ShouldDeflectBullet(3, 0, false, 0f, true, false, 0f, () => 0f), Is.True,
                "no weapon: the 6/rapid term short-circuits false and the swing is deflected");

            // Deflection impulse (UnitDron.as:330-336). Port frame is y-up: the perpendicular of a
            // rightward bullet is vertical; that of a downward bullet is horizontal.
            Vector2 up = DroneRules.DeflectionImpulse(new Vector2(100f, 0f), 8f, 1f);
            Assert.That(up, Is.EqualTo(new Vector2(0f, 24f)), "clamped to maxSpeed * 3 = 24");
            Assert.That(DroneRules.DeflectionImpulse(new Vector2(100f, 0f), 8f, -1f),
                Is.EqualTo(new Vector2(0f, -24f)), "the random sign flips both components");
            Vector2 right = DroneRules.DeflectionImpulse(new Vector2(0f, -50f), 8f, 1f);
            Assert.That(right, Is.EqualTo(new Vector2(24f, 0f)), "downward bullet в†’ rightward slip");
            Assert.That(DroneRules.DeflectionImpulse(new Vector2(3f, 4f), 8f, 1f),
                Is.EqualTo(new Vector2(-4f, 3f)), "under the cap norma leaves the perpendicular length alone");
        }

        // в”Ђв”Ђ RobotBrain state/behaviour в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Drone_Alarma_SetsInvestigateAndTimer3()
        {
            UnitDefinition def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16, height: 0.38f, width: 0.35f);
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _, out _);
            brain.SimTick(2);

            brain.Alarma(100f, 250f);

            Assert.That(brain.DroneAiState, Is.EqualTo(2), "UnitDron.as:142-150 вЂ” aiState = 2");
            Assert.That(brain.DroneTimer, Is.EqualTo(3), "UnitDron.as:147 вЂ” aiTCh = 3");
            Assert.That(brain.DroneCelX, Is.EqualTo(100f).Within(1e-3f));
            Assert.That(brain.DroneCelY, Is.EqualTo(-250f).Within(1e-3f),
                "Alarma's port y-up source becomes AS3 y-down celY");
        }

        [Test]
        public void Drone_StateTimerExpiry_DerivesStateFromSpok_AndPicksIdleWanderPoint()
        {
            UnitDefinition def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16, height: 0.38f, width: 0.35f);
            CreateRobot(def, new Vector3(1f, 2f, 0f), out _, out RobotBrain brain, out _, out _);
            brain.SimTick(2);

            // aiSpok == 0 в†’ idle, timer re-rolled 100..199, cel 400..700 px to one side at body mid.
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneSpok", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 2);
            SetPrivate(brain, typeof(RobotBrain), "_droneCelX", 0f);
            brain.SimTick(2);

            Assert.That(brain.DroneAiState, Is.EqualTo(0), "aiSpok == 0 в†’ aiState = 0");
            Assert.That(brain.DroneTimer, Is.InRange(100, 199), "aiTCh = floor(random*100)+100");
            float offset = brain.DroneCelX - 100f;   // feet X = 1.0 unit = 100 px
            Assert.That(Mathf.Abs(offset), Is.InRange(400f, 700f), "400 + random*300 on one side");
            Assert.That(brain.DroneCelY, Is.EqualTo(-200f - 19f).Within(1e-3f),
                "celY = Y - scY/2 в†’ AS3 frame -(200 + 38/2)");

            // aiSpok >= maxSpok в†’ aggro.
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneSpok", 30);
            brain.SimTick(2);
            Assert.That(brain.DroneAiState, Is.EqualTo(1), "aiSpok >= 30 в†’ aiState = 1");
            Assert.That(brain.DroneTimer, Is.InRange(100, 199));

            // 1..29 в†’ investigate.
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneSpok", 5);
            brain.SimTick(2);
            Assert.That(brain.DroneAiState, Is.EqualTo(2), "0 < aiSpok < 30 в†’ aiState = 2");
            Assert.That(brain.DroneTimer, Is.InRange(100, 199));
        }

        [Test]
        public void Drone_FlightForces_BrakeDeadzoneDoesNotEraseBob_AndClampsToStateSpeed()
        {
            UnitDefinition def = MakeDefinition("dron3", moveSpeed: 8f, damage: 24,
                height: 0.38f, width: 0.35f, acceleration: 4f, braking: 2f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            Assert.That(controller.IsFlyingUnit, Is.True, "UnitDron.as:67 вЂ” isFly = true");
            Assert.That(brain.DroneVariant, Is.EqualTo(3));
            Assert.That(brain.DroneWalkSpeed, Is.EqualTo(8f), "walkSpeed = maxSpeed");
            Assert.That(brain.DroneRunSpeed, Is.EqualTo(24f), "runSpeed = maxSpeed * 3");
            Assert.That(brain.DroneMaxSpeedPixelsPerFrame, Is.EqualTo(8f), "state 0 uses walkSpeed");

            // The bug: the generic UnitFlyPhysics.ApplyBrake deadzone (|dy| < brake = 2 on dron3)
            // zeroes a 0.5 px/frame hover. UnitDron.forces() has no deadzone вЂ” the bob must survive.
            Vector2 slow = controller.ApplyFlightBrakeToPixels(new Vector2(0f, 0.5f), 1f);
            Assert.That(slow.y, Is.EqualTo(0.5f).Within(1e-5f),
                "dron3 brake = 2 must NOT deadzone the drone's 0.5 px/frame bob");
            Assert.That(slow.x, Is.EqualTo(0f));

            // Aggro switches the cap to runSpeed; the vector is clamped, not decayed.
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            Assert.That(brain.DroneMaxSpeedPixelsPerFrame, Is.EqualTo(24f));
            Vector2 overAggro = controller.ApplyFlightBrakeToPixels(new Vector2(100f, 0f), 1f);
            Assert.That(overAggro.x, Is.EqualTo(24f).Within(1e-4f), "clamped to runSpeed 24");

            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 0);
            Vector2 overIdle = controller.ApplyFlightBrakeToPixels(new Vector2(-100f, 0f), 1f);
            Assert.That(overIdle.x, Is.EqualTo(-8f).Within(1e-4f), "idle clamps to walkSpeed 8");

            // isPlav (upper body submerged) damps 0.9 per frame.
            controller.SetSubmergedOverride(true);
            Vector2 wet = controller.ApplyFlightBrakeToPixels(new Vector2(4f, 0f), 1f);
            Assert.That(wet.x, Is.EqualTo(4f * 0.9f).Within(1e-4f));
            controller.SetSubmergedOverride(false);

            // Variant gates: aiAgr for dron2 and dront only (UnitDron.as:72-81).
            CreateRobot(MakeDefinition("dron1", moveSpeed: 4f, height: 0.38f, width: 0.35f),
                Vector3.zero, out _, out RobotBrain dron1, out _, out _);
            Assert.That(dron1.DroneAggressive, Is.False);

            CreateRobot(MakeDefinition("dron2", moveSpeed: 6f, height: 0.38f, width: 0.35f),
                Vector3.zero, out _, out RobotBrain dron2, out _, out _);
            Assert.That(dron2.DroneAggressive, Is.True, "tr == 2 в†’ aiAgr");
            Assert.That(dron2.DroneWalkSpeed, Is.EqualTo(6f));
            Assert.That(dron2.DroneRunSpeed, Is.EqualTo(18f));

            CreateRobot(MakeDefinition("dront", moveSpeed: 15f, damage: 2000, health: 7000,
                    height: 1.2f, width: 1.2f, acceleration: 6f, braking: 3f, leavesCorpse: false),
                Vector3.zero, out _, out RobotBrain dront, out _, out _);
            Assert.That(dront.DroneVariant, Is.EqualTo(100));
            Assert.That(dront.DroneAggressive, Is.True, "tr == 100 в†’ aiAgr");
            Assert.That(dront.DroneWalkSpeed, Is.EqualTo(15f));
            Assert.That(dront.DroneRunSpeed, Is.EqualTo(45f));
        }

        [Test]
        public void Drone_Tick_FiresOnlyBeyond250Px_AndRespectsStateShockActivityGates()
        {
            UnitDefinition dront = MakeDefinition("dront", moveSpeed: 15f, damage: 2000, health: 7000,
                height: 1.2f, width: 1.2f, acceleration: 6f, braking: 3f, leavesCorpse: false);
            CreateRobot(dront, new Vector3(0f, 2f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _, factory: new StubProjectileFactory());

            EnemyWeaponMount mount = controller.WeaponMount;
            Assert.That(mount, Is.Not.Null, "dront's hard-coded ttweap1..6 mount");
            Assert.That(controller.EquippedWeaponId, Does.StartWith("ttweap"));
            Assert.That(mount.HoldRule, Is.EqualTo(WeaponHoldRule.DronHeavy),
                "tr >= 100 gets the +40 mega-drone hold lift");

            brain.SimTick(2);   // warm up with no target

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0, health: 100000,
                height: 0.5f, width: 0.5f, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(3f, 2f, 0f));

            EnemyActivity.Set(EnemyActivity.Full);
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 0;

            // 300 px away: the %10 cadence block recomputes atkRasst > 250ВІ, and the attack block
            // holds the trigger (UnitDron.as:303-310).
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 12);   // в†’ 11, 11 % 10 == 1
            brain.SimTick(2);
            Assert.That(brain.DroneTimer, Is.Not.Zero);
            Assert.That(brain.DroneAttackDistanceSq, Is.GreaterThan(250f * 250f));
            Assert.That(mount.IsFiring, Is.True, "beyond 250 px an aggro drone fires");

            // Inside 250 px: no shot.
            target.transform.position = new Vector3(1.5f, 2f, 0f);
            Physics2D.SyncTransforms();
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 12);
            brain.SimTick(2);
            Assert.That(brain.DroneAttackDistanceSq, Is.LessThan(250f * 250f),
                "162.5 px horizontal + 95 px from the body top в†’ в‰€35 431 < 62 500");
            Assert.That(mount.IsFiring, Is.False, "UnitDron.as:309 вЂ” atkRasst > atkDistВІ is the fire gate");

            // Shock gates the attack block (shok <= 0).
            target.transform.position = new Vector3(3f, 2f, 0f);
            Physics2D.SyncTransforms();
            brain.Blackboard.ShockTimerTicks = 5;
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 12);
            brain.SimTick(2);
            Assert.That(brain.DroneAttackDistanceSq, Is.GreaterThan(250f * 250f));
            Assert.That(mount.IsFiring, Is.False, "shok <= 0 gates the whole attack block");

            // aiState must be 1 (aggro): an investigate drone does not fire even when the cached
            // atkRasst is beyond 250 px (no cadence tick to refresh or promote it).
            brain.Blackboard.ShockTimerTicks = 0;
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 2);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 50);   // в†’ 49, not the cadence phase
            brain.SimTick(2);
            Assert.That(brain.DroneAiState, Is.EqualTo(2));
            Assert.That(mount.IsFiring, Is.False, "aiState == 1 gates the attack block");

            // Back in aggro with the cached atkRasst still > 250ВІ в†’ fires.
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 50);
            brain.SimTick(2);
            Assert.That(mount.IsFiring, Is.True, "atkRasst is recomputed only on the %10 cadence");

            // enemyAct >= 3 gates the attack block.
            EnemyActivity.Set(1);
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 50);
            brain.SimTick(2);
            Assert.That(mount.IsFiring, Is.False, "UnitDron.as:303 вЂ” enemyAct >= 3");
            EnemyActivity.Reset();
        }

        [Test]
        public void Drone_Tick_ContactAttackEntersRetreat_AndFliesAway()
        {
            UnitDefinition def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16, height: 0.38f, width: 0.35f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0, health: 100,
                height: 0.5f, width: 0.5f, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, Vector3.zero);
            Physics2D.SyncTransforms();

            brain.SimTick(2);   // warm up with no target

            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 0;
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 50);
            float celYBefore = brain.DroneCelY;

            brain.SimTick(2);

            Assert.That(target.CurrentHealth, Is.LessThan(100f), "attKorp(celUnit, 1) landed");
            Assert.That(brain.DroneAiState, Is.EqualTo(3), "contact sets aiState = 3 (retreat)");
            Assert.That(brain.DroneTimer, Is.InRange(20, 39), "aiTCh = floor(rand*20) + 20");
            Assert.That(brain.DroneCelY, Is.EqualTo(celYBefore + 20f).Within(1e-3f),
                "UnitDron.as:311 вЂ” celY += 20 (AS3 y-down)");

            // Retreat flies AWAY from the cel: on the cadence tick the thrust is subtracted.
            target.transform.position = new Vector3(3f, 0f, 0f);
            Physics2D.SyncTransforms();
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 12);   // в†’ 11, cadence phase
            brain.SimTick(2);

            Assert.That(brain.DroneAiState, Is.EqualTo(3),
                "a sighting must not promote a retreating drone back to aggro (UnitDron.as:230)");
            Assert.That(controller.VelocityPixelsPerFrame.x, Is.LessThan(-0.5f),
                "aiState == 3 does `dx -= spd.x` вЂ” it backs away from the target at +x");
        }

        [Test]
        public void Drone_Tick_IdleFloatsSinusoidally_AndWallAndCeilingTurnsReachSetVerticalSpeed()
        {
            UnitDefinition def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16,
                height: 0.38f, width: 0.35f, acceleration: 2f);
            CreateRobot(def, new Vector3(0f, 2f, 0f), out RobotController controller, out RobotBrain brain,
                out _, out _);
            brain.SimTick(2);

            // Far cel, idle, not aggressive в†’ the sinusoidal float branch (UnitDron.as:257-267).
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneSpok", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 12);   // в†’ 11, cadence phase
            SetPrivate(brain, typeof(RobotBrain), "_droneCelX", 1000f);
            SetPrivate(brain, typeof(RobotBrain), "_droneCelY", -219f);
            SetPrivate(brain, typeof(RobotBrain), "_droneFloatT", 0f);
            controller.SetVelocityPixelsPerFrame(Vector2.zero);

            brain.SimTick(2);

            Vector2 velocity = controller.VelocityPixelsPerFrame;
            const float accel = 2f;
            Assert.That(velocity.x, Is.EqualTo(Mathf.Sin(0.97f) * accel).Within(1e-3f),
                "t_float += 0.97; dx += sin(t_float) * accel");
            Assert.That(velocity.y, Is.EqualTo(-Mathf.Cos(0.97f) * accel).Within(1e-3f),
                "dy += cos(t_float) * accel in AS3 y-down в†’ negated into the port's y-up velocity");

            // Wall/ceiling signals come from the motor's latched state; drive a fake motor to prove
            // the ceiling arm goes through SetVerticalSpeed (and never JumpVertical).
            var motor = new FakeMotor();
            SetPrivate(brain, typeof(EnemyBrain), "_motor", motor);
            SetPrivate(brain, typeof(RobotBrain), "_droneTimer", 50);   // no cadence this tick
            motor.SetState(hitCeiling: true);

            brain.SimTick(2);

            Assert.That(motor.LastDesiredVerticalSpeed, Is.EqualTo(6f).Within(1e-5f),
                "UnitDron.as:297-300 вЂ” turnY < 0 sets dy = -6 (upward), via SetVerticalSpeed");
            Assert.That(motor.JumpCalls, Is.Zero, "hover/ceiling impulse must never use JumpVertical");

            // turnX: bump increments stuk, turns the facing, and an idle drone points its cel 400 px
            // the other way; after stuk > 5 the cel is re-rolled.
            motor.SetState(wallLeft: true);
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneStuk", 0);
            SetPrivate(brain, typeof(RobotBrain), "_droneCelX", 0f);
            brain.SimTick(2);
            Assert.That(controller.FacingDirection, Is.EqualTo(1), "turnX = 1 turns the body right");
            Assert.That(brain.DroneCelX, Is.EqualTo(400f).Within(1e-3f),
                "idle turnX sets celX = X + 400 * storona");
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_droneStuk"), Is.EqualTo(1));

            for (int i = 0; i < 5; i++) brain.SimTick(2);

            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_droneStuk"), Is.EqualTo(6));
            Assert.That(brain.DroneCelX, Is.Not.EqualTo(400f),
                "stuk > 5 re-rolls the cel by (random*80 + 40) * storona past the 400 px point");
            Assert.That(brain.DroneCelX, Is.InRange(440f, 520f));
        }

        // в”Ђв”Ђ dron3 deflection в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Drone3_DeflectsBullet_AppliesPerpendicularImpulse_AndArms45TickTKrut()
        {
            UnitDefinition def = MakeDefinition("dron3", moveSpeed: 8f, damage: 24,
                height: 0.38f, width: 0.35f, acceleration: 4f, braking: 2f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            // A slow round (projectileSpeed 30 < 1000). With the weapon speed driving the
            // `vel / 300` bypass chance, the gate is reached, then the perpendicular is clamped.
            var weapon = new WeaponSpec
            {
                weaponId = "dron_plasma_test",
                rapid = 5f,
                projectileSpeed = 30f,
                damageType = DamageType.Plasma,
            };
            DamageContext plasmaShot = DamageContext.FromWeapon(weapon, ownerFaction: FactionType.Player);

            UnityEngine.Random.InitState(SeedClearingBypass(30f / 300f));
            bool deflected = ((IProjectileDeflector)controller).TryDeflectProjectile(
                in plasmaShot, new Vector2(30f * ProjectilePhysicsMath.VelocityScale, 0f));

            Assert.That(deflected, Is.True, "a slow round is deflected once the 0.1 bypass roll fails");
            Assert.That(brain.DroneTKrut, Is.EqualTo(45), "UnitDron.as:353 вЂ” t_krut = 45");

            Vector2 velocity = controller.VelocityPixelsPerFrame;
            Assert.That(Mathf.Abs(velocity.x), Is.LessThan(1e-3f),
                "a rightward round's perpendicular in the port's y-up frame is vertical");
            Assert.That(Mathf.Abs(velocity.y), Is.EqualTo(24f).Within(1e-3f),
                "clamped to maxSpeed * 3 = idle walkSpeed 8 * 3 = 24 px/frame");

            // While t_krut > 0 the drone is immune to deflection: the shot lands normally.
            bool second = ((IProjectileDeflector)controller).TryDeflectProjectile(
                in plasmaShot, new Vector2(30f * ProjectilePhysicsMath.VelocityScale, 0f));
            Assert.That(second, Is.False, "t_krut > 0 returns to super.udarBullet");
            Assert.That(controller.VelocityPixelsPerFrame, Is.EqualTo(velocity), "no second impulse while cooling down");

            // The 45 ticks drain through TickDrone (UnitDron.as:197-200).
            for (int i = 0; i < 45; i++) brain.SimTick(2);
            Assert.That(brain.DroneTKrut, Is.Zero, "45 ticks after the deflect the shield is down again");

            // Aggro raises the cap to runSpeed (24) в†’ impulse ceiling 72, horizontal for a downward round.
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            SetPrivate(brain, typeof(RobotBrain), "_droneAiState", 1);
            UnityEngine.Random.InitState(SeedClearingBypass(0.1f));
            bool third = ((IProjectileDeflector)controller).TryDeflectProjectile(
                in plasmaShot, new Vector2(0f, -200f * ProjectilePhysicsMath.VelocityScale));
            Assert.That(third, Is.True);
            velocity = controller.VelocityPixelsPerFrame;
            Assert.That(velocity.y, Is.EqualTo(0f).Within(1e-3f));
            Assert.That(Mathf.Abs(velocity.x), Is.EqualTo(72f).Within(1e-3f),
                "aggro maxSpeed 24 * 3 = 72, perpendicular to a downward round is horizontal");

            // Fast rounds (vel >= 1000) cannot be deflected at all.
            controller.SetVelocityPixelsPerFrame(Vector2.zero);
            var fastWeapon = new WeaponSpec { weaponId = "fast", rapid = 1f, projectileSpeed = 2000f };
            DamageContext fastShot = DamageContext.FromWeapon(fastWeapon, ownerFaction: FactionType.Player);
            Assert.That(((IProjectileDeflector)controller).TryDeflectProjectile(
                    in fastShot, new Vector2(2000f * ProjectilePhysicsMath.VelocityScale, 0f)), Is.False,
                "vel >= 1000 short-circuits before the roll");
            Assert.That(controller.VelocityPixelsPerFrame, Is.EqualTo(Vector2.zero));
            Assert.That(brain.DroneTKrut, Is.EqualTo(45), "a fast round leaves the cooldown untouched");

            // Only dron3 deflects: the same shot against dron1 returns false and leaves it untouched.
            UnitDefinition dron1Def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16, height: 0.38f, width: 0.35f);
            CreateRobot(dron1Def, new Vector3(3f, 0f, 0f), out RobotController ctrl1, out RobotBrain brain1, out _, out _);
            var slowWeapon = new WeaponSpec { weaponId = "slow", rapid = 5f, projectileSpeed = 0f };
            DamageContext slowShot = DamageContext.FromWeapon(slowWeapon, ownerFaction: FactionType.Player);
            Assert.That(((IProjectileDeflector)ctrl1).TryDeflectProjectile(
                    in slowShot, new Vector2(0f, 30f * ProjectilePhysicsMath.VelocityScale)), Is.False,
                "tr != 3");
            Assert.That(ctrl1.VelocityPixelsPerFrame, Is.EqualTo(Vector2.zero));
            Assert.That(brain1.DroneTKrut, Is.Zero);
        }

        [Test]
        public void Drone3_MeleeDeflection_UsesSixOverRapidBypass()
        {
            UnitDefinition def = MakeDefinition("dron3", moveSpeed: 8f, damage: 24,
                height: 0.38f, width: 0.35f, acceleration: 4f, braking: 2f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _, out _);

            var club = new WeaponSpec
            {
                weaponId = "club",
                weaponType = WeaponType.Melee,
                rapid = 10f,
                projectileSpeed = 0f,
            };
            DamageContext meleeShot = DamageContext.FromWeapon(club, ownerFaction: FactionType.Player);
            Assert.That(meleeShot.IsMelee, Is.True, "precondition: WeaponType.Melee в†’ tipBullet == 1");

            // 6 / rapid 10 = 0.6 bypass chance: find a seed whose first roll clears it в†’ deflected.
            // WClub's bullet has dx = dy = vel = 0, so the perpendicular impulse is zero, while
            // t_krut is still armed.
            UnityEngine.Random.InitState(SeedClearingBypass(6f / 10f));
            bool deflected = ((IProjectileDeflector)controller).TryDeflectProjectile(in meleeShot, Vector2.zero);
            Assert.That(deflected, Is.True);
            Assert.That(brain.DroneTKrut, Is.EqualTo(45));
            Assert.That(controller.VelocityPixelsPerFrame, Is.EqualTo(Vector2.zero),
                "a melee swing carries no bullet velocity в†’ zero deflection impulse");
        }

        [Test]
        public void DamageSystem_PublishDeflectedMiss_EmitsMissMessageAndFeed()
        {
            var publisher = new FakePublisher();
            var settings = OfflineScriptableObject.Create<PfeDebugSettings>();
            SetPrivateField(settings, "simTickEnabled", true);
            SetPrivateField(settings, "simTickDamage", false);
            SetPrivateField(settings, "applyVulnerabilities", false);
            SetPrivateField(settings, "testDamage", false);

            var system = new DamageSystem(
                new DamageCalculator(new CombatCalculator()),
                new PcgRngService(0xC0FFEEUL),
                publisher,
                settings,
                new SimLoop(new SimClock(), settings));
            system.Start();

            UnitDefinition targetDef = MakeDefinition("target", moveSpeed: 0f, damage: 0, health: 100,
                height: 0.5f, width: 0.5f, fraction: FactionType.Neutral);
            UnitController target = CreateUnit(targetDef, new Vector3(1f, 0f, 0f));

            DamageEventFeed.Default.Clear();
            system.PublishDeflectedMiss(target, new Vector3(1f, 0.5f, 0f));

            Assert.That(publisher.Messages.Count, Is.EqualTo(1));
            Assert.That(publisher.Messages[0].isMiss, Is.True, "UnitDron.as:341-346 вЂ” txtMiss");
            Assert.That(publisher.Messages[0].damage, Is.EqualTo(0f));
            Assert.That(publisher.Messages[0].isCritical, Is.False);
            Assert.That(publisher.Messages[0].position, Is.EqualTo(new Vector3(1f, 0.5f, 0f)));

            var numbers = new List<DamageNumber>();
            int count = DamageEventFeed.Default.AdvanceAndSnapshot(0.01f, numbers);
            Assert.That(count, Is.GreaterThanOrEqualTo(1), "the overlay feed also records the miss");
            Assert.That(numbers.Exists(n => n.IsMiss), Is.True);
            DamageEventFeed.Default.Clear();
        }

        // в”Ђв”Ђ dront visuals, scale, name, death в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Dront_MegaDronVisual_1Point5Scale_NoName_AndHoldRule()
        {
            UnitDefinition dront = Resources.Load<UnitDefinition>("Units/dront");
            Assert.That(dront, Is.Not.Null);
            Assert.That(dront.visualClassName, Is.EqualTo("visualMegaDron"), "UnitDron.as:60-64");
            Assert.That(dront.sprite, Is.Not.Null, "the imported visualMegaDron frame");
            Assert.That(string.IsNullOrEmpty(dront.displayName), Is.True, "UnitDron.as:76 вЂ” nazv = \"\"");
            Assert.That(ThunderHeadBrain.ChildUnitId, Is.EqualTo("dront"),
                "Thunder Head's emit() spawns the tr == 100 mega drone");

            // Dron visuals resolve through the naming helper with or without a declared vclass.
            Assert.That(UnitVisualNaming.CandidatesFor("dront", dront.visualClassName), Does.Contain("visualMegaDron"));
            Assert.That(UnitVisualNaming.CandidatesFor("dront", null), Does.Contain("visualMegaDron"),
                "the code-assigned dront в†’ visualMegaDron mapping");
            Assert.That(UnitVisualNaming.VisualScaleFor("dront"), Is.EqualTo(1.5f));
            Assert.That(UnitVisualNaming.VisualScaleFor("dron1", "visualDron3"), Is.EqualTo(1f));

            CreateRobot(dront, Vector3.zero, out RobotController controller, out RobotBrain brain,
                out UnitAnimator animator, out _, withAnimator: true, factory: new StubProjectileFactory());

            Assert.That(controller.VariantTr, Is.EqualTo(100));
            Assert.That(brain.Kind, Is.EqualTo(RobotKind.Drone));
            Assert.That(brain.DroneVariant, Is.EqualTo(100));
            Assert.That(brain.DroneAggressive, Is.True, "UnitDron.as:72-77 вЂ” aiAgr = true for tr == 100");
            Assert.That(brain.DroneWalkSpeed, Is.EqualTo(15f));
            Assert.That(brain.DroneRunSpeed, Is.EqualTo(45f));
            Assert.That(animator.transform.localScale.x, Is.EqualTo(1.5f).Within(1e-4f),
                "UnitDron.as:74 вЂ” vis.osn.scaleX = scaleY = 1.5");
            Assert.That(animator.transform.localScale.y, Is.EqualTo(1.5f).Within(1e-4f));
            Assert.That(controller.EquippedWeaponId, Does.StartWith("ttweap"), "ttweap1..6 by name");
            Assert.That(controller.WeaponMount, Is.Not.Null);
            Assert.That(controller.WeaponMount.HoldRule, Is.EqualTo(WeaponHoldRule.DronHeavy),
                "tr >= 100 weaponY += 40 (DronHeavy)");
            Assert.That(controller.DisplayNameOrSpecies, Is.EqualTo(string.Empty),
                "nazv = \"\" вЂ” no *unit_dront marker on the nameplate");

            // UnitView applies the same 1.5Г— scale to the resting frame it draws before the animator.
            var viewGo = new GameObject("DronView");
            viewGo.transform.SetParent(controller.transform, false);
            _objects.Add(viewGo);
            var view = viewGo.AddComponent<UnitView>();
            view.Configure(dront, new UnitInstance { unitId = "dront" }, 0);
            Assert.That(view.transform.localScale.x, Is.EqualTo(1.5f).Within(1e-4f));
            Assert.That(view.transform.localScale.y, Is.EqualTo(1.5f).Within(1e-4f));
            Assert.That(view.Animator.VisualScale.x, Is.EqualTo(1.5f).Within(1e-4f));
            Assert.That(view.Animator.VisualScale.y, Is.EqualTo(1.5f).Within(1e-4f));

            // A normal drone stays at 1Г—.
            UnitDefinition dron1Def = MakeDefinition("dron1", moveSpeed: 4f, height: 0.38f, width: 0.35f);
            CreateRobot(dron1Def, new Vector3(4f, 0f, 0f), out _, out _, out UnitAnimator dronAnimator, out _,
                withAnimator: true);
            Assert.That(dronAnimator.transform.localScale.x, Is.EqualTo(1f).Within(1e-4f));

            float expectedHeavyHold =
                (1.2f * 0.5f * WeaponHoldPointMath.FlashPixelsPerUnit - WeaponHoldPointMath.DronHeavyExtraLiftPixels)
                / WeaponHoldPointMath.FlashPixelsPerUnit;
            Assert.That(WeaponHoldPointMath.ResolveHold(WeaponHoldRule.DronHeavy, 0f, 0f, 1.2f).y,
                Is.EqualTo(expectedHeavyHold).Within(1e-4f),
                "DronHeavy holds 40 px lower than the plain Dron rule in AS3's y-down frame");
        }

        [Test]
        public void Drone_Death_RemovedCorpse_EmitsFourMetalAndMiniexpl()
        {
            UnitDefinition def = MakeDefinition("dron1", moveSpeed: 4f, damage: 16, health: 100,
                height: 0.38f, width: 0.35f, leavesCorpse: false);
            CreateRobot(def, new Vector3(2f, 3f, 0f), out RobotController controller, out _, out _, out _);

            ITileQueryService query = EmptyQuery(20, 25);
            var world = new RecordingParticleWorld();
            var emitter = new RoomParticleEmitter(world);
            emitter.SetTileQuery(query);
            controller.SetParticleEmitter(emitter);

            controller.TakeDamage(1000f);

            Assert.That(controller.IsCorpseRemoved, Is.True, "dron1 authors trup='0'");
            Assert.That(CountEmits(world, "metal"), Is.EqualTo(4), "UnitDron.as:112-116 вЂ” newPart(\"metal\", 4)");
            Assert.That(CountEmits(world, "miniexpl"), Is.EqualTo(1), "newPart(\"miniexpl\")");
        }

        // в”Ђв”Ђ Helpers в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// A seed whose first <see cref="UnityEngine.Random.value"/> clears
        /// <paramref name="bypassChance"/> вЂ” so a deflection test does not depend on a lucky draw.
        /// </summary>
        private static int SeedClearingBypass(float bypassChance)
        {
            for (int seed = 1; seed < 10000; seed++)
            {
                UnityEngine.Random.InitState(seed);
                if (UnityEngine.Random.value >= bypassChance) return seed;
            }

            Assert.Fail("no seed found clearing bypass chance " + bypassChance);
            return 1;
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
            float braking = 0.5f,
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
            def.braking = braking;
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

            if (factory != null)
            {
                controller.SetWeaponServices(factory, null, null);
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

        private sealed class FakePublisher : IPublisher<DamageDealtMessage>
        {
            public readonly List<DamageDealtMessage> Messages = new List<DamageDealtMessage>();

            public void Publish(DamageDealtMessage message) => Messages.Add(message);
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

        /// <summary>
        /// Minimal <see cref="IMovementMotor"/> for the drone's wall/ceiling turn test: records the
        /// post-brake vertical channel (<see cref="SetDesiredVerticalSpeed"/>) and fails if
        /// <see cref="Jump"/> is ever called for a hover/ceiling impulse.
        /// </summary>
        private sealed class FakeMotor : IMovementMotor
        {
            private MovementMotorState _state = new MovementMotorState(
                isGrounded: true, isInWater: false, isFullySubmerged: false, isOnLadder: false,
                isCrouching: false, hitCeiling: false, wallLeft: false, wallRight: false,
                velocity: Vector2.zero, position: Vector2.zero, facingDirection: 1);

            public float LastDesiredVerticalSpeed { get; private set; }
            public int JumpCalls { get; private set; }

            public void SetState(bool hitCeiling = false, bool wallLeft = false, bool wallRight = false)
            {
                _state = new MovementMotorState(
                    isGrounded: true, isInWater: false, isFullySubmerged: false, isOnLadder: false,
                    isCrouching: false, hitCeiling: hitCeiling, wallLeft: wallLeft, wallRight: wallRight,
                    velocity: Vector2.zero, position: Vector2.zero, facingDirection: 1);
            }

            public void SetDesiredHorizontalSpeed(float speed) { }
            public void SetDesiredVerticalSpeed(float speed) => LastDesiredVerticalSpeed = speed;
            public void SetAccelerationMultiplier(float multiplier) { }
            public void SetLadderInput(float verticalInput, bool wantsToClimb) { }
            public void SetDropThroughPlatforms(bool shouldDrop) { }
            public void SetCrouching(bool isCrouching) { }
            public void SetUpHeld(bool upHeld) { }
            public void Jump(float force) => JumpCalls++;
            public void Dash(Vector2 direction, float speed, float duration) { }
            public void SetGravityScale(float scale) { }
            public void AddForce(Vector2 force) { }
            public void AddVerticalImpulse(float impulsePixelsPerFrame) { }
            public bool CanTeleportTo(float targetPixelX, float targetPixelY, float halfWidth, float halfHeight) => false;
            public void TeleportTo(float targetPixelX, float targetPixelY) { }
            public void SetUnityPosition(Vector3 worldPos) { }
            public void RepositionForRoom(RoomInstance room, Vector3 worldPos) { }
            public RoomInstance CurrentRoom => null;
            public MovementMotorState State => _state;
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
    }
}

