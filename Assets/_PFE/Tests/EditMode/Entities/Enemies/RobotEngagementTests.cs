using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Security;
using PFE.Systems.Weapons;
using PFE.Sim.Units;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-02 вЂ” the <c>UnitAIRobot</c> family's engagement loop, alarm network, speeds, silent
    /// pinning, aiming, levitation panic and animations.
    ///
    /// <para>Each test pins one oracle rule from <c>UnitAIRobot.as</c> / the five subclasses that the
    /// port previously contradicted: the alarm path that never reached <c>CombatChase</c> (60/90-tick
    /// budgets against a 300-tick chase threshold), <c>budilo</c> alerting itself and everything in
    /// the radius regardless of faction, a fabricated 400 px combat range, swapped chase/alert
    /// speeds, <c>quiet</c> robots patrolling, <c>aiTCh</c> draining while <c>enemyAct == 0</c>, and
    /// <c>ResolveAnimState</c> returning a non-existent <c>run</c> row for archetypes that have none.</para>
    /// </summary>
    [TestFixture]
    public class RobotEngagementTests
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

        // в”Ђв”Ђ Fixtures в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private UnitDefinition MakeDefinition(
            string id,
            float moveSpeed = 2f,
            float ear = 1f,
            FactionType fraction = FactionType.Robot,
            bool mechanical = true,
            int aiDistance = 1000,
            int detectionDistance = 400,
            AnimationSet animations = null)
        {
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = id;
            def.moveSpeed = moveSpeed;
            def.runMultiplier = 2f;
            def.ear = ear;
            def.fraction = fraction;
            def.isMechanical = mechanical;
            def.isMech = false;
            def.health = 100;
            def.armor = 0;
            def.magicArmor = 0;
            def.armorHealth = 0;
            def.armourQuality = 0f;
            def.aiDistance = aiDistance;
            def.detectionDistance = detectionDistance;
            def.width = 0.55f;
            def.height = 0.7f;
            def.jumpForce = 0f;
            def.weapons = Array.Empty<WeaponChance>();
            if (animations != null) def.animations = animations;
            _definitions.Add(def);
            return def;
        }

        private GameObject CreateRobot(
            UnitDefinition definition,
            Vector3 position,
            out RobotController controller,
            out RobotBrain brain,
            out UnitAnimator animator,
            bool withAnimator = false,
            IProjectileFactory factory = null)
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

            controller = go.AddComponent<RobotController>();
            if (factory != null)
            {
                controller.SetWeaponServices(factory);
            }

            brain = go.GetComponent<RobotBrain>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));
            brain.Initialize(null, null);
            return go;
        }

        private UnitController CreateUnit(Vector3 position, FactionType faction = FactionType.Player)
        {
            var go = new GameObject("TargetUnit");
            go.transform.position = position;
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(MakeDefinition("target", fraction: faction, mechanical: false),
                new UnitStats(100f, 0f));
            return controller;
        }

        /// <summary>
        /// A same-faction non-robot enemy вЂ” proves <c>budilo</c> reaches ordinary <c>EnemyBrain</c>s
        /// and not only <c>RobotController</c>s.
        /// </summary>
        private GameObject CreateNonRobotEnemy(
            UnitDefinition definition,
            Vector3 position,
            out EnemyController controller,
            out DummyEnemyBrain brain)
        {
            var go = new GameObject("NonRobotEnemy");
            go.transform.position = position;
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();

            brain = go.AddComponent<DummyEnemyBrain>();
            controller = go.AddComponent<EnemyController>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));
            brain.Initialize(null, null);
            return go;
        }

        private static AnimationFrame Anim(int length, bool replay = true, bool isStatic = false)
        {
            return new AnimationFrame
            {
                row = 0,
                length = length,
                firstFrame = 0,
                returnFrame = 0,
                frameStep = 1f,
                replay = replay,
                isStatic = isStatic,
            };
        }

        private static AnimationSet RobotAnimSet(string archetype, bool includeRun = true)
        {
            var set = new AnimationSet();
            switch (archetype)
            {
                case "robobrain":
                    set.stay = Anim(1);
                    set.walk = Anim(20);
                    set.die = Anim(10);
                    break;
                case "protect":
                    set.stay = Anim(1);
                    set.walk = Anim(24);
                    set.trot = Anim(17);
                    set.jump = Anim(1);
                    set.fly = Anim(16);
                    set.die = Anim(16, replay: false);
                    set.death = Anim(1, replay: false);
                    set.fall = Anim(11, replay: false);
                    break;
                case "gutsy":
                    set.stay = Anim(40);
                    set.die = Anim(20, replay: false);
                    set.death = Anim(1, replay: false);
                    break;
                case "sentinel":
                    set.stay = Anim(1);
                    set.jump = Anim(25);
                    set.die = Anim(18);
                    break;
                case "eqd":
                    set.stay = Anim(1);
                    set.walk = Anim(24);
                    set.trot = Anim(17);
                    if (includeRun) set.run = Anim(8);
                    set.jump = Anim(16, replay: false, isStatic: true);
                    set.die = Anim(20, replay: false);
                    set.death = Anim(1, replay: false);
                    set.fall = Anim(13, replay: false);
                    break;
            }

            return set;
        }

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

        private static void Shout(RobotBrain brain, float radius = 500f)
        {
            MethodInfo budilo = typeof(RobotBrain).GetMethod(
                "Budilo", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(budilo, Is.Not.Null, "RobotBrain.Budilo was renamed");
            budilo.Invoke(brain, new object[] { radius });
        }

        private static void InvokePrivate(object target, Type declaring, string name)
        {
            MethodInfo method = declaring.GetMethod(
                name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"{declaring.Name}.{name} was renamed");
            method.Invoke(target, null);
        }

        // в”Ђв”Ђ 1. Alarm / damage в†’ CombatChase with 400-tick awareness and 5..19 stagger в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Alarma_OnUnawareUnitAirRobot_EntersCombatChaseWith400AwarenessAndStagger()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _);

            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Idle), "precondition");

            brain.Alarma(300f, 200f);

            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "UnitAIRobot.as:134-143 вЂ” alarma sets aiState = 3 for any robot caught unaware");
            Assert.That(brain.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks),
                "aiSpok = maxSpok + 10 = 400 ticks, far above the 300-tick chase threshold");
            Assert.That(brain.Blackboard.ShockTimerTicks,
                Is.InRange(StaggerMath.AlarmMinTicks, StaggerMath.AlarmMinTicks + StaggerMath.AlarmRollRange - 1),
                "shok = floor(random * 15 + 5)");
            Assert.That(brain.Blackboard.LastKnownTargetPosition,
                Is.EqualTo(new Vector2(300f, 200f)),
                "Unit.as:4262-4269 вЂ” super.alarma writes the source into cel when there is no target");

            // A robot that is already chasing is not startled again (aiState <= 1 gate).
            brain.Blackboard.AlertTimerTicks = 350;
            brain.Alarma(10f, 10f);
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase));
            Assert.That(brain.Blackboard.AlertTimerTicks, Is.EqualTo(350),
                "alarma is a no-op once aiState > 1");
        }

        [Test]
        public void Alarma_IsIgnoredWhileAlert()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _);
            brain.SetState(EnemyAIState.Alert);
            brain.Blackboard.AlertTimerTicks = 0;

            brain.Alarma(120f, 130f);

            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Alert),
                "UnitAIRobot.as:136 gates on aiState <= 1; Alert is aiState 2");
            Assert.That(brain.Blackboard.AlertTimerTicks, Is.Zero);
        }

        [Test]
        public void OnDamaged_WhileUnaware_EntersCombatChase_AndShoutsToSameFactionOnly()
        {
            UnitDefinition robotDef = MakeDefinition("robobrain", fraction: FactionType.Robot);
            CreateRobot(robotDef, new Vector3(0f, 0f, 0f),
                out RobotController controller, out RobotBrain brain, out _);

            UnitDefinition allyDef = MakeDefinition("sentinel", ear: 0f, fraction: FactionType.Robot);
            CreateRobot(allyDef, new Vector3(3f, 0f, 0f), out _, out RobotBrain ally, out _);

            UnitDefinition enemyDef = MakeDefinition("robobrain", ear: 1f, fraction: FactionType.Raider);
            CreateRobot(enemyDef, new Vector3(2f, 0f, 0f), out _, out RobotBrain enemyFaction, out _);

            brain.OnDamaged(10f, new Vector2(0f, 0f));

            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "hit while unaware promotes the robot to CombatChase (Unit.damage в†’ alarma)");
            Assert.That(brain.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks));
            Assert.That(brain.Blackboard.ShockTimerTicks,
                Is.InRange(StaggerMath.AlarmMinTicks, StaggerMath.AlarmMinTicks + StaggerMath.AlarmRollRange - 1));

            Assert.That(ally.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "UnitAIRobot.as:116-126 вЂ” an unaware hit calls budilo(), reaching a same-faction " +
                "ear=0 mechanical robot by distance alone");
            Assert.That(ally.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks));

            Assert.That(enemyFaction.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "a different-faction robot in radius must not be woken (Unit.as:4279)");
        }

        // в”Ђв”Ђ 2. budilo: no self-alert, faction filter, all receivers, mechanical vs ear gate в”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void Budilo_SkipsSelf_EnforcesFaction_ReachesEverySameFactionKind_AndUsesCel()
        {
            // Placed away from the world origin on purpose: AS3 `Unit.alarma` (and this port's
            // `EnemyBrain.Alarma`) treats a negative source coordinate as "no source" and falls back
            // to the listener's own position (`param1 > 0 && param2 > 0`, Unit.as:4265). At world
            // (0,0) the shouter's body-centre Y is only +35 px, so a В±125 px jitter would regularly
            // make one axis negative and trigger that fallback nondeterministically. (10,3) keeps the
            // whole jitter square strictly positive.
            var shoutPos = new Vector3(10f, 3f, 0f);

            UnitDefinition shouterDef = MakeDefinition("robobrain", fraction: FactionType.Robot);
            CreateRobot(shouterDef, shoutPos,
                out RobotController shouterCtrl, out RobotBrain shouter, out _);

            // Same-faction mechanical robot, ear = 0, inside 500 px вЂ” must hear via the robot branch.
            UnitDefinition deafRobotDef = MakeDefinition("sentinel", ear: 0f, fraction: FactionType.Robot);
            CreateRobot(deafRobotDef, shoutPos + new Vector3(3f, 0f, 0f), out _, out RobotBrain deafAlly, out _);

            // Same-faction mechanical robot outside 500 px вЂ” must not.
            UnitDefinition farRobotDef = MakeDefinition("sentinel", ear: 0f, fraction: FactionType.Robot);
            CreateRobot(farRobotDef, shoutPos + new Vector3(6f, 0f, 0f), out _, out RobotBrain farAlly, out _);

            // Enemy-faction robot inside radius вЂ” must not.
            UnitDefinition enemyDef = MakeDefinition("robobrain", ear: 1f, fraction: FactionType.Raider);
            CreateRobot(enemyDef, shoutPos + new Vector3(2f, 0f, 0f), out _, out RobotBrain enemyRobot, out _);

            // Same-faction non-robot enemies: ear = 0 is deaf; ear = 1 hears via the ear-scaled arm.
            UnitDefinition deafPeopleDef = MakeDefinition("dummy", ear: 0f, fraction: FactionType.Robot, mechanical: false);
            CreateNonRobotEnemy(deafPeopleDef, shoutPos + new Vector3(2f, 0f, 0f), out _, out DummyEnemyBrain deafEnemy);

            UnitDefinition hearingPeopleDef = MakeDefinition("dummy", ear: 1f, fraction: FactionType.Robot, mechanical: false);
            CreateNonRobotEnemy(hearingPeopleDef, shoutPos + new Vector3(4f, 0f, 0f), out _, out DummyEnemyBrain hearingEnemy);

            Shout(shouter);

            Assert.That(shouter.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "budilo must skip its own controller вЂ” the old override alerted itself");

            Assert.That(deafAlly.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "both sides mechanical в†’ distВІ < radiusВІ with no ear factor (Unit.as:4283-4288)");
            Assert.That(farAlly.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "outside the 500 px radius");
            Assert.That(enemyRobot.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "Unit.as:4279 вЂ” only `_loc2_.fraction == this.fraction` is reached");
            Assert.That(deafEnemy.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "a non-robot with ear = 0 has a radius of zero (Unit.as:4290)");
            Assert.That(hearingEnemy.CurrentState, Is.EqualTo(EnemyAIState.Alert),
                "a same-faction EnemyBrain hears the shout вЂ” not just RobotControllers");
            Assert.That(hearingEnemy.Blackboard.AlertTimerTicks, Is.EqualTo(90),
                "the base alarm path arms its searching budget");

            // The ear-scaled arm carries the shouter's cel (its own body centre when it has no
            // target) with В±125 px of noise (Unit.as:4292). Compare the offset, not the absolute
            // coordinate вЂ” the fixture sits at (10, 3) now.
            Vector2 shouterCelPx = (Vector2)shouter.transform.position * TileQueryConstants.UnitToPixel
                                   + new Vector2(0f, shouterCtrl.SpriteSizePixels.y * 0.5f);
            float jitterX = hearingEnemy.Blackboard.LastHeardNoisePosition.x - shouterCelPx.x;
            float jitterY = hearingEnemy.Blackboard.LastHeardNoisePosition.y - shouterCelPx.y;
            Assert.That(Mathf.Abs(jitterX), Is.LessThanOrEqualTo(NoiseMath.UnitAlarmSpreadPixels * 0.5f + 0.01f),
                "the ear-scaled arm passes the shouter's position В±125 px (Unit.as:4292)");
            Assert.That(Mathf.Abs(jitterY), Is.LessThanOrEqualTo(NoiseMath.UnitAlarmSpreadPixels * 0.5f + 0.01f));

            // The robot arm relays the shouter's cel вЂ” the target's aim point вЂ” with no jitter.
            UnitController target = CreateUnit(new Vector3(5f, 2f, 0f));
            shouter.Blackboard.TargetUnit = target;
            deafAlly.SetState(EnemyAIState.Idle);
            deafAlly.Blackboard.AlertTimerTicks = 0;
            deafAlly.Blackboard.LastKnownTargetPosition = Vector2.zero;

            Shout(shouter);

            Assert.That(deafAlly.CurrentState, Is.EqualTo(EnemyAIState.CombatChase));
            Assert.That(deafAlly.Blackboard.LastKnownTargetPosition,
                Is.EqualTo(EnemySensors.GetUnitAimPixels(target)),
                "Unit.as:4287 вЂ” robots receive `this.celX, this.celY`, the target/last-known point");
        }

        // в”Ђв”Ђ 3. SecurityRuntime ear == 0 в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void SecurityRuntime_AlertRoom_RespectsEarZeroAsDeaf()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(new[]
            {
                "##########",
                "#........#",
                "#........#",
                "#........#",
                "##########",
            });
            var query = new UnifiedTileQueryService(room);

            UnitDefinition hearingDef = MakeDefinition("sentinel", ear: 1f, fraction: FactionType.Robot);
            GameObject hearingGo = CreateRobot(hearingDef, Vector3.zero,
                out RobotController hearingCtrl, out RobotBrain hearingBrain, out _);

            UnitDefinition deafDef = MakeDefinition("sentinel", ear: 0f, fraction: FactionType.Robot);
            GameObject deafGo = CreateRobot(deafDef, new Vector3(0.5f, 0f, 0f),
                out RobotController deafCtrl, out RobotBrain deafBrain, out _);

            hearingCtrl.SetTileQuery(query);
            deafCtrl.SetTileQuery(query);
            Assert.That(hearingCtrl.Room, Is.SameAs(room), "precondition: unit belongs to the room");
            Assert.That(deafCtrl.Room, Is.SameAs(room), "precondition: unit belongs to the room");

            SecurityRuntime runtime = SecurityRuntime.Instance;
            _objects.Add(runtime.gameObject);

            int woken = SecurityRuntime.AlertRoom(room, new Vector2(0f, 0f), 500f);

            Assert.That(woken, Is.EqualTo(1),
                "Location.as:2879 вЂ” radiusВІ Г— earВІ; an ear=0 unit has a radius of zero");
            Assert.That(hearingBrain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "the ear=1 robot hears the room alarm");
            Assert.That(deafBrain.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "the ear=0 robot is stone deaf вЂ” the old code coerced ear 0 into 1");
        }

        // в”Ђв”Ђ 4. Speeds: sit / walk / run ratios per UnitAIRobot subclass в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void UnitAirRobotFamilies_UseSubclassSpeedRatios_BespokeRobotsKeepTheirs()
        {
            AssertSpeed("robobrain", 2f, sit: 2f, walk: 2f, run: 4f);
            AssertSpeed("protect", 2f, sit: 2f, walk: 2f, run: 6f);
            AssertSpeed("gutsy", 4f, sit: 3.2f, walk: 4f, run: 8f);
            AssertSpeed("sentinel", 3f, sit: 3f, walk: 3f, run: 6f);
            AssertSpeed("eqd", 5f, sit: 1.75f, walk: 5f, run: 12.5f);

            // Negative control: a bespoke small robot (UnitDron extends Unit) keeps the generic ratio.
            UnitDefinition dronDef = MakeDefinition("dron1", moveSpeed: 3f);
            CreateRobot(dronDef, Vector3.zero, out RobotController dronCtrl, out RobotBrain dronBrain, out _);
            Assert.That(GetPrivate<float>(dronBrain, typeof(EnemyBrain), "_patrolSpeed"), Is.EqualTo(3f).Within(1e-4f));
            Assert.That(GetPrivate<float>(dronBrain, typeof(EnemyBrain), "_chaseSpeed"), Is.EqualTo(5.4f).Within(1e-4f));
            Assert.That(GetPrivate<float>(dronBrain, typeof(EnemyBrain), "_alertSpeed"), Is.EqualTo(3.6f).Within(1e-4f));
            Assert.IsFalse(dronBrain.AirFamily != RobotAirFamily.None,
                "dron is not a UnitAIRobot-family robot");
        }

        private void AssertSpeed(string id, float moveSpeed, float sit, float walk, float run)
        {
            UnitDefinition def = MakeDefinition(id, moveSpeed: moveSpeed);
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _);

            Assert.That(brain.AirFamily, Is.Not.EqualTo(RobotAirFamily.None), $"{id} must be UnitAIRobot family");
            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_patrolSpeed"), Is.EqualTo(sit).Within(1e-4f),
                $"{id}: Idle/Patrol run at sitSpeed");
            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_chaseSpeed"), Is.EqualTo(walk).Within(1e-4f),
                $"{id}: CombatChase (states 3/4) walks at walkSpeed = maxSpeed");
            Assert.That(GetPrivate<float>(brain, typeof(EnemyBrain), "_alertSpeed"), Is.EqualTo(run).Within(1e-4f),
                $"{id}: Alert (state 2) moves at runSpeed");
            Assert.That(GetPrivate<float>(brain, typeof(RobotBrain), "_aiDist"), Is.EqualTo(1000f),
                $"{id}: aiDist comes from UnitDefinition.aiDistance, not detectionDistance");
            Assert.IsFalse(brain.CanStopToAttack,
                $"{id}: UnitAIRobot walks and fires on the move, never entering the stop-and-swing state");
        }

        // в”Ђв”Ђ 5. Quiet pinning + random calm roll в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void QuietPlacement_PinsToIdle_NeverPatrol()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _);

            var placement = new UnitInstance { unitId = "robobrain" };
            placement.attributes.Add(new MapObjectAttributeData { key = "ai", value = "quiet" });
            controller.ApplyPlacement(placement);

            Assert.That(controller.PlacementStaysPut, Is.True, "precondition: ai='quiet' в†’ stroll = false");

            brain.SetState(EnemyAIState.Patrol);
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                "a pinned robot never transitions to Patrol (UnitAIRobot.as:204-211)");

            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 1);
            for (int i = 0; i < 200; i++)
            {
                brain.SimTick(2);
                Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Idle),
                    "the calm-cycle re-roll must keep a quiet robot in Idle (i=" + i + ")");
            }
        }

        [Test]
        public void CalmCycle_RollsIdleOrPatrol_Randomly_NotFixedPingPong()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _);

            var fromIdle = new HashSet<EnemyAIState>();
            for (int i = 0; i < 80; i++)
            {
                brain.SetState(EnemyAIState.Idle);
                SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 1);
                brain.SimTick(2);
                fromIdle.Add(brain.CurrentState);
            }

            Assert.That(fromIdle, Does.Contain(EnemyAIState.Idle),
                "UnitAIRobot.as:206 вЂ” stroll rolls floor(random * 2)");
            Assert.That(fromIdle, Does.Contain(EnemyAIState.Patrol));

            var fromPatrol = new HashSet<EnemyAIState>();
            for (int i = 0; i < 80; i++)
            {
                brain.SetState(EnemyAIState.Patrol);
                SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 1);
                brain.SimTick(2);
                fromPatrol.Add(brain.CurrentState);
            }

            Assert.That(fromPatrol, Does.Contain(EnemyAIState.Idle));
            Assert.That(fromPatrol, Does.Contain(EnemyAIState.Patrol),
                "the cycle is a random roll in both states, not a fixed ping-pong");
        }

        // в”Ђв”Ђ 6. CombatChase: direct walk, no 400 px cutoff/stand-off, aiDist short-chase в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void CombatChase_WalksDirectlyAtTarget_NoStandOffOrRangeCutoff()
        {
            UnitDefinition def = MakeDefinition("robobrain", moveSpeed: 2f, detectionDistance: 400);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _);
            UnitController target = CreateUnit(new Vector3(6f, 0f, 0f));

            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.TargetDeltaX = 600f;
            brain.Blackboard.TargetDeltaY = 0f;
            brain.Blackboard.TargetDistance = 600f;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.SetState(EnemyAIState.CombatChase);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);

            brain.SimTick(2);
            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(2f).Within(1e-3f),
                "600 px out вЂ” beyond the invented 400 px cutoff вЂ” still walks at walkSpeed");

            // At 250 px the old code stopped inside its 280..100 px stand-off band.
            brain.Blackboard.TargetDeltaX = 250f;
            brain.Blackboard.TargetDistance = 250f;
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);
            brain.SimTick(3);
            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(2f).Within(1e-3f),
                "UnitAIRobot.as:482-485 вЂ” state 3/4 walks straight at celX with no stand-off band");
        }

        [Test]
        public void CombatChase_WithOnlyLastKnownCel_StillWalksAndAttacks()
        {
            UnitDefinition def = MakeDefinition("robobrain", moveSpeed: 2f);
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _);

            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.LastKnownTargetPosition = new Vector2(500f, 0f);
            brain.Blackboard.HasLastKnownTargetPosition = true;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.SetState(EnemyAIState.CombatChase);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);

            brain.SimTick(2);

            Assert.That(controller.VelocityPixelsPerFrame.x, Is.EqualTo(2f).Within(1e-3f),
                "celX survives the lost sighting; state 3/4 keeps walking at walkSpeed");
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "losing celUnit does not drop the chase");
        }

        [Test]
        public void AiDist_IsReadFromDefinition_AndGatesTheShortChaseRoll()
        {
            UnitDefinition def = MakeDefinition("robobrain", moveSpeed: 2f, aiDistance: 1000, detectionDistance: 400);
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _);

            Assert.That(GetPrivate<float>(brain, typeof(RobotBrain), "_aiDist"), Is.EqualTo(1000f),
                "aiDist is UnitDefinition.aiDistance (1000), never detectionDistance (400)");

            // Inside aiDist with a full awareness budget: states 3 and 4 both occur.
            UnitController nearTarget = CreateUnit(new Vector3(2f, 0f, 0f));
            brain.Blackboard.TargetUnit = nearTarget;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.SetState(EnemyAIState.CombatChase);

            var inside = new HashSet<int>();
            for (int i = 0; i < 120; i++)
            {
                brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
                SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 0);
                brain.SimTick(2);
                inside.Add(brain.FamilyState);
            }

            Assert.That(inside, Does.Contain(3), "state 3 (long chase) is one outcome of the roll");
            Assert.That(inside, Does.Contain(4), "state 4 (short chase) is the other outcome");

            // Outside aiDist: always state 3 (UnitAIRobot.as:224-231).
            UnitController farTarget = CreateUnit(new Vector3(30f, 0f, 0f));
            brain.Blackboard.TargetUnit = farTarget;
            brain.SetState(EnemyAIState.CombatChase);

            var outside = new HashSet<int>();
            for (int i = 0; i < 40; i++)
            {
                brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
                SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 0);
                brain.SimTick(2);
                outside.Add(brain.FamilyState);
            }

            Assert.That(outside, Is.EquivalentTo(new[] { 3 }),
                "beyond aiDist the robot always commits to state 3");
        }

        // в”Ђв”Ђ 7. Frozen aiTCh, EnemyActivity cadence в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void AiTCh_DoesNotDecrementWhileEnemyActivityIsFrozen()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);

            EnemyActivity.Set(EnemyActivity.Frozen);
            brain.SimTick(2);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_aiTCh"), Is.EqualTo(50),
                "UnitAIRobot.as:179-182 вЂ” `--aiTCh` sits after the freeze gate");

            EnemyActivity.Reset();
            brain.SimTick(2);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_aiTCh"), Is.EqualTo(49),
                "positive control: the timer drains again once unfrozen");
        }

        // в”Ђв”Ђ 8. Continuous weapon aim between bursts в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void WeaponAim_TracksTargetEveryCombatTick_NotOnlyWhenFiring()
        {
            UnitDefinition def = MakeDefinition("robobrain", moveSpeed: 2f);
            def.weapons = new[]
            {
                new WeaponChance { weaponId = "robolaser", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };

            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _,
                factory: new StubProjectileFactory());

            EnemyWeaponMount mount = controller.WeaponMount;
            Assert.That(mount, Is.Not.Null, "precondition: the robolaser mount built");

            UnitController target = CreateUnit(new Vector3(5f, 1f, 0f));
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.TargetDeltaX = 350f;
            brain.Blackboard.TargetDeltaY = 0f;
            brain.Blackboard.TargetDistance = 350f;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.Blackboard.ShockTimerTicks = 0;
            brain.SetState(EnemyAIState.CombatChase);

            // `_attackTimer` in 1..25 is the between-bursts pause: the trigger is released this tick.
            SetPrivate(brain, typeof(RobotBrain), "_attackTimer", 5);
            brain.SimTick(2);

            Assert.That(mount.IsFiring, Is.False, "precondition: this tick is between bursts");
            Assert.That((mount as Component).GetComponentInParent<UnitController>(), Is.SameAs(controller));

            Vector2 expected = EnemySensors.GetUnitAimWorld(target);
            Vector2 aimed = GetPrivate<Vector2>(mount, typeof(EnemyWeaponMount), "_aimTarget");
            Assert.That(Vector2.Distance(aimed, expected), Is.LessThan(1e-3f),
                "celX/celY is republished every combat tick, so the gun tracks between bursts");

            // With only the last-known cel (target gone), the same per-tick maintenance aims there.
            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasHeardNoise = false;
            brain.Blackboard.LastKnownTargetPosition = new Vector2(123f, 456f);
            brain.Blackboard.HasLastKnownTargetPosition = true;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            SetPrivate(brain, typeof(RobotBrain), "_attackTimer", 5);

            brain.SimTick(3);

            Vector2 expectedLastKnown = new Vector2(123f, 456f) * TileQueryConstants.PixelToUnit;
            aimed = GetPrivate<Vector2>(mount, typeof(EnemyWeaponMount), "_aimTarget");
            Assert.That(Vector2.Distance(aimed, expectedLastKnown), Is.LessThan(1e-3f),
                "the aim follows celX/celY past the sighting (UnitAIRobot.as:289-302)");
        }

        [Test]
        public void CombatAttack_IsGatedOnEnemyActivityFull()
        {
            UnitDefinition def = MakeDefinition("robobrain", moveSpeed: 2f);
            def.weapons = new[]
            {
                new WeaponChance { weaponId = "robolaser", chance = 1f, difficulty = 0, isFixedWeapon = false },
            };
            CreateRobot(def, Vector3.zero, out _, out RobotBrain brain, out _, factory: new StubProjectileFactory());

            UnitController target = CreateUnit(new Vector3(5f, 1f, 0f));
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.TargetDeltaX = 350f;
            brain.Blackboard.TargetDistance = 350f;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            brain.SetState(EnemyAIState.CombatChase);
            SetPrivate(brain, typeof(RobotBrain), "_attackTimer", 80);

            EnemyActivity.Set(2);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);
            brain.SimTick(2);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_attackTimer"), Is.EqualTo(80),
                "UnitAIRobot.as:490 вЂ” attack() only runs while enemyAct >= 3");

            EnemyActivity.Set(EnemyActivity.Full);
            SetPrivate(brain, typeof(RobotBrain), "_aiTCh", 50);
            SetPrivate(brain, typeof(RobotBrain), "_attackTimer", 80);
            brain.SimTick(3);
            Assert.That(GetPrivate<int>(brain, typeof(RobotBrain), "_attackTimer"), Is.EqualTo(79),
                "positive control: at enemyAct = 3 the burst cadence advances");
        }

        // в”Ђв”Ђ 9. Levitation panic в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void LevitationPanic_RousesTheRobotWithShok15()
        {
            UnitDefinition def = MakeDefinition("robobrain");
            CreateRobot(def, Vector3.zero, out RobotController controller, out RobotBrain brain, out _);

            controller.SetLevitated(true);
            Assert.That(controller.IsLevitated, Is.True, "precondition");

            // The control() preamble runs before the per-tick timer drain; invoke it directly so the
            // assertion reads the assigned value rather than the same tick's decrement.
            InvokePrivate(brain, typeof(RobotBrain), "UpdateLevitationPanic");

            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "UnitAIRobot.as:151-160 вЂ” levit promotes an unaware robot to state 3");
            Assert.That(brain.Blackboard.ShockTimerTicks, Is.EqualTo(StaggerMath.LevitationTicks),
                "shok = 15, the oracle's explicit assignment");
            Assert.That(brain.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks),
                "the port's chase needs a budget above the 300-tick threshold to survive its first tick");
        }

        // в”Ђв”Ђ 10. ResolveAnimState per archetype + death rule в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ResolveAnimState_UsesPerSubclassClips_NeverAnInventedRun()
        {
            // Robobrain: aiState 0/4 в†’ stay, otherwise walk; dead grounded в†’ die.
            CreateRobot(MakeDefinition("robobrain", animations: RobotAnimSet("robobrain")), Vector3.zero,
                out RobotController rCtrl, out RobotBrain rBrain, out _);
            rCtrl.SetGrounded(true);
            SetPrivate(rBrain, typeof(RobotBrain), "_familyState", 0);
            Assert.That(rBrain.CurrentResolvedAnimState, Is.EqualTo("stay"));
            SetPrivate(rBrain, typeof(RobotBrain), "_familyState", 4);
            Assert.That(rBrain.CurrentResolvedAnimState, Is.EqualTo("stay"), "UnitRobobrain.as:36 вЂ” aiState 4 plays stay");
            SetPrivate(rBrain, typeof(RobotBrain), "_familyState", 3);
            Assert.That(rBrain.CurrentResolvedAnimState, Is.EqualTo("walk"),
                "UnitRobobrain.as:44-48 вЂ” no `run` row exists, so chase walks");

            // Gutsy: always stay while alive (40-frame loop).
            CreateRobot(MakeDefinition("gutsy", animations: RobotAnimSet("gutsy")), Vector3.zero,
                out RobotController gCtrl, out RobotBrain gBrain, out _);
            gCtrl.SetGrounded(true);
            Assert.That(gBrain.CurrentResolvedAnimState, Is.EqualTo("stay"),
                "UnitGutsy.as:88-91");

            // Sentinel: grounded stay, airborne jump.
            CreateRobot(MakeDefinition("sentinel", animations: RobotAnimSet("sentinel")), Vector3.zero,
                out RobotController sCtrl, out RobotBrain sBrain, out _);
            sCtrl.SetGrounded(true);
            Assert.That(sBrain.CurrentResolvedAnimState, Is.EqualTo("stay"));
            sCtrl.SetGrounded(false);
            Assert.That(sBrain.CurrentResolvedAnimState, Is.EqualTo("jump"),
                "UnitSentinel.as:82-94");

            // Protect: |dx| 0 stay, <3 walk, else trot; airborne jump.
            CreateRobot(MakeDefinition("protect", animations: RobotAnimSet("protect")), Vector3.zero,
                out RobotController pCtrl, out RobotBrain pBrain, out _);
            pCtrl.SetGrounded(true);
            pCtrl.SetVelocityPixelsPerFrame(new Vector2(0f, 0f));
            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("stay"));
            pCtrl.SetVelocityPixelsPerFrame(new Vector2(2f, 0f));
            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("walk"));
            pCtrl.SetVelocityPixelsPerFrame(new Vector2(5f, 0f));
            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("trot"),
                "UnitProtect.as:81-94 вЂ” <3 px/frame is walk, faster is trot");
            pCtrl.SetGrounded(false);
            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("jump"));

            // Eqd: 0 stay, <4 walk, >9 run, else trot; airborne jump.
            CreateRobot(MakeDefinition("eqd", animations: RobotAnimSet("eqd")), Vector3.zero,
                out RobotController eCtrl, out RobotBrain eBrain, out _);
            eCtrl.SetGrounded(true);
            eCtrl.SetVelocityPixelsPerFrame(new Vector2(0f, 0f));
            Assert.That(eBrain.CurrentResolvedAnimState, Is.EqualTo("stay"));
            eCtrl.SetVelocityPixelsPerFrame(new Vector2(2f, 0f));
            Assert.That(eBrain.CurrentResolvedAnimState, Is.EqualTo("walk"));
            eCtrl.SetVelocityPixelsPerFrame(new Vector2(5f, 0f));
            Assert.That(eBrain.CurrentResolvedAnimState, Is.EqualTo("trot"));
            eCtrl.SetVelocityPixelsPerFrame(new Vector2(12f, 0f));
            Assert.That(eBrain.CurrentResolvedAnimState, Is.EqualTo("run"),
                "UnitEqd.as:76-80 вЂ” eqd has a run row");
            eCtrl.SetGrounded(false);
            Assert.That(eBrain.CurrentResolvedAnimState, Is.EqualTo("jump"));
        }

        [Test]
        public void ResolveAnimState_DoesNotEmitRun_WhenTheArchetypeHasNoRunRow()
        {
            // Eqd with the run row blanked: the fast walk falls back to trot rather than to an
            // empty state (which in UnitAnimator holds the previous cell).
            CreateRobot(MakeDefinition("eqd", animations: RobotAnimSet("eqd", includeRun: false)), Vector3.zero,
                out RobotController controller, out RobotBrain brain, out _);
            controller.SetGrounded(true);
            controller.SetVelocityPixelsPerFrame(new Vector2(12f, 0f));

            Assert.That(brain.CurrentResolvedAnimState, Is.EqualTo("trot"));
        }

        [Test]
        public void ResolveAnimState_DeathRule_DieThenFall_Grounded_AndDeathAirborne()
        {
            // Protect: grounded death plays `die`, then `fall` once that non-replaying clip stops.
            CreateRobot(MakeDefinition("protect", animations: RobotAnimSet("protect")), Vector3.zero,
                out RobotController pCtrl, out RobotBrain pBrain, out UnitAnimator pAnimator,
                withAnimator: true, factory: null);
            pCtrl.SetGrounded(true);
            pCtrl.UnitStats.CurrentHp.Value = 0f;

            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("die"));

            pAnimator.SetState("die");
            for (int i = 0; i < 16; i++) pAnimator.AdvanceFrame();
            Assert.That(pAnimator.IsStopped, Is.True, "precondition: the non-replaying die row finished");
            Assert.That(pBrain.CurrentResolvedAnimState, Is.EqualTo("fall"),
                "UnitProtect.as:53-66 вЂ” the grounded corpse steps to fall after die finishes");

            // Airborne death: `death` where the archetype has the row, `die` otherwise.
            CreateRobot(MakeDefinition("protect", animations: RobotAnimSet("protect")), Vector3.zero,
                out RobotController pAirCtrl, out RobotBrain pAirBrain, out _);
            pAirCtrl.SetGrounded(false);
            pAirCtrl.UnitStats.CurrentHp.Value = 0f;
            Assert.That(pAirBrain.CurrentResolvedAnimState, Is.EqualTo("death"));

            CreateRobot(MakeDefinition("gutsy", animations: RobotAnimSet("gutsy")), Vector3.zero,
                out RobotController gAirCtrl, out RobotBrain gAirBrain, out _);
            gAirCtrl.SetGrounded(false);
            gAirCtrl.UnitStats.CurrentHp.Value = 0f;
            Assert.That(gAirBrain.CurrentResolvedAnimState, Is.EqualTo("death"),
                "UnitGutsy.as:77-87 вЂ” gutsy has a death row");

            CreateRobot(MakeDefinition("robobrain", animations: RobotAnimSet("robobrain")), Vector3.zero,
                out RobotController rAirCtrl, out RobotBrain rAirBrain, out _);
            rAirCtrl.SetGrounded(false);
            rAirCtrl.UnitStats.CurrentHp.Value = 0f;
            Assert.That(rAirBrain.CurrentResolvedAnimState, Is.EqualTo("die"),
                "UnitRobobrain.as:28-35 вЂ” robobrain has no death row; fallback is die");

            // Sentinel: UnitSentinel.as:74-80 always plays `die`, grounded or airborne.
            CreateRobot(MakeDefinition("sentinel", animations: RobotAnimSet("sentinel")), Vector3.zero,
                out RobotController sAirCtrl, out RobotBrain sAirBrain, out _);
            sAirCtrl.SetGrounded(false);
            sAirCtrl.UnitStats.CurrentHp.Value = 0f;
            Assert.That(sAirBrain.CurrentResolvedAnimState, Is.EqualTo("die"));
        }

        // в”Ђв”Ђ 11. Asset wiring: the restored display-clip animation rows в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void RobobrainAndSentinelAssets_WireTheirDisplayClipAnimationRows()
        {
            UnitDefinition robobrain = Resources.Load<UnitDefinition>("Units/robobrain");
            Assert.That(robobrain, Is.Not.Null, "Resources/Units/robobrain.asset is the fixture");
            Assert.That(robobrain.animations, Is.Not.Null);
            Assert.That(robobrain.spriteSheet, Is.Not.Null);
            Assert.That(robobrain.spriteSheet.Length, Is.EqualTo(31), "visualRobobrain's 31-frame clip");
            Assert.That(robobrain.animations.Get("stay").length, Is.EqualTo(1));
            Assert.That(robobrain.animations.Get("stay").firstFrame, Is.EqualTo(0));
            Assert.That(robobrain.animations.Get("walk").length, Is.EqualTo(20));
            Assert.That(robobrain.animations.Get("walk").firstFrame, Is.EqualTo(1));
            Assert.That(robobrain.animations.Get("die").length, Is.EqualTo(10));
            Assert.That(robobrain.animations.Get("die").firstFrame, Is.EqualTo(21));
            Assert.That(robobrain.sprite, Is.SameAs(robobrain.spriteSheet[0]),
                "the resting frame is the first cell of the clip");

            UnitDefinition sentinel = Resources.Load<UnitDefinition>("Units/sentinel");
            Assert.That(sentinel, Is.Not.Null, "Resources/Units/sentinel.asset is the fixture");
            Assert.That(sentinel.animations, Is.Not.Null);
            Assert.That(sentinel.spriteSheet, Is.Not.Null);
            Assert.That(sentinel.spriteSheet.Length, Is.EqualTo(44), "visualSentinel2's 44-frame clip");
            Assert.That(sentinel.animations.Get("stay").length, Is.EqualTo(1));
            Assert.That(sentinel.animations.Get("stay").firstFrame, Is.EqualTo(0));
            Assert.That(sentinel.animations.Get("jump").length, Is.EqualTo(25));
            Assert.That(sentinel.animations.Get("jump").firstFrame, Is.EqualTo(1));
            Assert.That(sentinel.animations.Get("die").length, Is.EqualTo(18));
            Assert.That(sentinel.animations.Get("die").firstFrame, Is.EqualTo(26));
            Assert.That(sentinel.sprite, Is.SameAs(sentinel.spriteSheet[0]),
                "the resting frame is the first cell of the clip");

            // Every frame of one clip shares one canvas, so the anchor rule that applies to the
            // resting sprite applies to every animated cell too. visualSentinel2's frames are a
            // crop the solved origin refuses, which is pinned by VisualSpriteOriginsTests; here
            // the point is only that the 44 frames have one canvas.
            Assert.That(sentinel.spriteSheet[0].rect.size, Is.EqualTo(sentinel.spriteSheet[43].rect.size));
        }

        // в”Ђв”Ђ Test doubles в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private sealed class DummyEnemyBrain : EnemyBrain
        {
            protected override void ExecuteAttackAction() { }
            protected override void TickIdle(int tickIndex) { StopMovement(); }
            protected override void TickPatrol(int tickIndex) { StopMovement(); }
            protected override void TickAlert(int tickIndex) { StopMovement(); }
            protected override void TickCombatChase(int tickIndex) { StopMovement(); }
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
    }
}

