using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Effects;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Core;

namespace PFE.Tests.EditMode.Systems.Combat
{
    /// <summary>
    /// The robot combat slice — ROBOT-01. Three defects are pinned here, each of which was silent in
    /// production:
    ///
    /// <list type="number">
    /// <item><b>Spawned NPCs never seeded their authored <c>&lt;vulner&gt;</c> table.</b>
    /// <see cref="UnitController.Vulnerabilities"/> prefers <see cref="UnitStats.Vulnerabilities"/>
    /// whenever a stats object exists, and <see cref="UnitController.Initialize"/> never wrote the
    /// definition's baseline into it. Every spawned robot therefore read
    /// <see cref="VulnerabilityData.Neutral"/> — whose <c>emp</c> is <b>0</b> — so EMP dealt zero
    /// damage, and the authored fire/cryo/spark/bleed/poison/venom rows were ignored.</item>
    /// <item><b>Explosion <c>contusion</c> was refused only for <c>doop</c>.</b> AS3's guard is
    /// <c>!opt.robot &amp;&amp; !mech &amp;&amp; !doop</c>; the port read only
    /// <see cref="IDamageable.IsNonLiving"/>.</item>
    /// <item><b><c>mech</c> and <c>doop</c> were not modelled at all.</b> A <c>mech</c>-only unit such
    /// as <c>thunderhead</c>, <c>mwall</c>, <c>scythe</c> or a trap therefore took contusion/cut/stun,
    /// and the importer had nowhere to put the flag.</item>
    /// </list>
    ///
    /// <para><b>Why the runtime fixture builds a real controller.</b> The defect lived in
    /// <see cref="UnitController.Initialize"/>, not in a pure formula, so a unit that never runs
    /// <c>Initialize</c> cannot reproduce it. <c>Awake</c> does not run for <c>AddComponent</c> in
    /// EditMode, so the rigidbody and collider are added by hand — the same reason
    /// <c>CorpseLifecycleTests</c> does.</para>
    /// </summary>
    [TestFixture]
    public class RobotVulnerabilitySeedingTests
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

            foreach (UnitDefinition definition in _definitions)
            {
                if (definition != null) UnityEngine.Object.DestroyImmediate(definition);
            }

            _objects.Clear();
            _definitions.Clear();
        }

        private UnitController CreateUnit(UnitDefinition definition, UnitStats stats)
        {
            var go = new GameObject("RobotCombatRegressionUnit");
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();

            var controller = go.AddComponent<UnitController>();
            controller.Initialize(definition, stats);

            _objects.Add(go);
            return controller;
        }

        private UnitDefinition MakeDefinition(
            FactionType fraction = FactionType.Monster,
            bool robot = false,
            bool mech = false,
            bool nonLiving = false,
            VulnerabilityData vulnerabilities = default)
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            definition.id = "test-robot";
            definition.fraction = fraction;
            definition.isMechanical = robot;
            definition.isMech = mech;
            definition.isNonLiving = nonLiving;
            definition.vulnerabilities = vulnerabilities;
            definition.health = 100;
            // Keep the EMP arithmetic exact: no armour rating and no armour-quality roll.
            definition.armor = 0;
            definition.magicArmor = 0;
            definition.armorHealth = 0;
            definition.armourQuality = 0f;

            _definitions.Add(definition);
            return definition;
        }

        // ── 1. The vulnerability baseline ─────────────────────────────────────

        /// <summary>
        /// The live <c>robobrain</c> asset is used on purpose: it is the row the AS3 oracle authorises
        /// (<c>AllData.as:1352-1360</c>), so this also catches a re-import that loses the table.
        /// </summary>
        [Test]
        public void Initialize_SeedsTheAuthoredRobobrainVulnerabilities()
        {
            UnitDefinition robobrain = Resources.Load<UnitDefinition>("Units/robobrain");
            Assert.That(robobrain, Is.Not.Null, "Resources/Units/robobrain.asset is the fixture");

            var stats = new UnitStats(100f, 0f);
            UnitController unit = CreateUnit(robobrain, stats);

            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.EMP), Is.EqualTo(1f).Within(1e-6f),
                "robobrain authors emp='1'; Neutral's emp=0 is what made every robot EMP-immune");
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Spark), Is.EqualTo(1.5f).Within(1e-6f));
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Fire), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Cryo), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Bleed), Is.Zero);
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Poison), Is.Zero);
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Venom), Is.Zero);

            // The public read must be the same table — it is what the resolver asks.
            Assert.That(unit.Vulnerabilities.GetVulnerability(DamageType.EMP), Is.EqualTo(1f).Within(1e-6f));
        }

        /// <summary>
        /// The player is the one path that must NOT be seeded here: <c>CharacterStats</c> owns its
        /// table and writes the same baseline from perks/skills/armour. A seed landing after a
        /// recalculation would clobber that baseline until the next one.
        /// </summary>
        [Test]
        public void Initialize_DoesNotClobberThePlayerBaseline()
        {
            UnitDefinition player = MakeDefinition(
                fraction: FactionType.Player,
                vulnerabilities: new VulnerabilityData(1f));

            var stats = new UnitStats(100f, 0f);
            var playerTable = new VulnerabilityData(1f) { emp = 0.4f, fire = 0.3f };
            stats.SetVulnerabilityBaseline(playerTable);

            CreateUnit(player, stats);

            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.EMP), Is.EqualTo(0.4f).Within(1e-6f),
                "the player's table belongs to CharacterStats.RecalculateStats, not to the definition");
            Assert.That(stats.Vulnerabilities.GetVulnerability(DamageType.Fire), Is.EqualTo(0.3f).Within(1e-6f));
        }

        /// <summary>
        /// The end-to-end regression: an EMP hit on a spawned robot must take health. Before the
        /// baseline was seeded the hit was multiplied by <c>Neutral.emp == 0</c> and vanished.
        /// </summary>
        [Test]
        public void EmpHit_OnSpawnedRobot_DealsFullDamage()
        {
            UnitDefinition definition = MakeDefinition(
                robot: true,
                vulnerabilities: new VulnerabilityData(1f)); // every slot 1, including emp

            var stats = new UnitStats(100f, 0f);
            UnitController unit = CreateUnit(definition, stats);
            float before = unit.CurrentHealth;

            DamageSystem system = MakeImmediateDamageSystem(applyVulnerabilities: true);
            system.Report(PendingDamage.Direct(
                Context(baseDamage: 20f, damageType: DamageType.EMP),
                unit,
                Vector3.zero));

            Assert.That(unit.CurrentHealth, Is.EqualTo(before - 20f).Within(1e-3f),
                "EMP must be multiplied by the authored emp=1, not by Neutral's 0");
        }

        /// <summary>
        /// The negative control for the test above. A unit whose authored table really is
        /// <see cref="VulnerabilityData.Neutral"/> must still be EMP-immune — the fix seeds whatever
        /// the row says, it does not hand out EMP damage unconditionally.
        /// </summary>
        [Test]
        public void EmpHit_OnANeutralTable_StillDoesNothing()
        {
            UnitDefinition definition = MakeDefinition(robot: true, vulnerabilities: VulnerabilityData.Neutral);
            var stats = new UnitStats(100f, 0f);
            UnitController unit = CreateUnit(definition, stats);
            float before = unit.CurrentHealth;

            DamageSystem system = MakeImmediateDamageSystem(applyVulnerabilities: true);
            system.Report(PendingDamage.Direct(
                Context(baseDamage: 20f, damageType: DamageType.EMP),
                unit,
                Vector3.zero));

            Assert.That(unit.CurrentHealth, Is.EqualTo(before).Within(1e-3f),
                "Neutral's emp=0 is AS3's own baseline and must stay a refusal");
        }

        // ── 2. mech / doop / robot flags ──────────────────────────────────────

        [Test]
        public void IsMechanical_FoldsMechAndRobotButFamilyKeepsThemApart()
        {
            UnitController robot = CreateUnit(
                MakeDefinition(robot: true), new UnitStats(100f, 0f));
            UnitController mechOnly = CreateUnit(
                MakeDefinition(mech: true), new UnitStats(100f, 0f));
            UnitController plain = CreateUnit(
                MakeDefinition(), new UnitStats(100f, 0f));

            Assert.That(robot.IsMechanical, Is.True);
            Assert.That((robot.Family & UnitFamily.Robot) != 0, Is.True,
                "robot='1' is opt.robot and must grant the Robot Expert multiplier");

            Assert.That(mechOnly.IsMechanical, Is.True,
                "mech is one of the status guards' machine flags");
            Assert.That((mechOnly.Family & UnitFamily.Robot) != 0, Is.False,
                "mech is NOT opt.robot — thunderhead must not get the Robot Expert perk");

            Assert.That(plain.IsMechanical, Is.False);
            Assert.That(plain.Family, Is.EqualTo(UnitFamily.None));
        }

        [Test]
        public void Initialize_SeedsDoopOntoUnitStats()
        {
            UnitStats stats = new UnitStats(100f, 0f);
            UnitController unit = CreateUnit(MakeDefinition(nonLiving: true), stats);

            Assert.That(stats.isNonLiving, Is.True);
            Assert.That(unit.IsNonLiving, Is.True);
        }

        // ── 3. Explosion contusion ───────────────────────────────────────────

        [Test]
        public void ContusionImmune_RefusesRobotMechAndNonLivingTargets()
        {
            UnitController robot = CreateUnit(MakeDefinition(robot: true), new UnitStats(100f, 0f));
            UnitController mechOnly = CreateUnit(MakeDefinition(mech: true), new UnitStats(100f, 0f));
            UnitController nonLiving = CreateUnit(MakeDefinition(nonLiving: true), new UnitStats(100f, 0f));
            UnitController living = CreateUnit(MakeDefinition(), new UnitStats(100f, 0f));

            Assert.That(DamageSystem.ContusionImmune(robot), Is.True, "opt.robot refuses contusion");
            Assert.That(DamageSystem.ContusionImmune(mechOnly), Is.True, "mech refuses contusion");
            Assert.That(DamageSystem.ContusionImmune(nonLiving), Is.True, "doop refuses contusion");
            Assert.That(DamageSystem.ContusionImmune(living), Is.False,
                "a living non-machine is exactly who the oracle concusses");
        }

        [Test]
        public void ExplosionProducer_AppliesContusionToLivingButNotToMachines()
        {
            var living = new RecordingReceiver(mechanical: false);
            OnHitEffectProducers.Apply(
                living,
                weaponDopEffect: null,
                weaponDopDamage: 0f,
                weaponDopChance: 1f,
                dopChancePassed: true,
                ammoFireDamage: 0f,
                damageType: DamageType.Explosive,
                isExplosiveHit: true,
                wouldDie: true,
                targetIsImmuneToContusion: false,
                targetIsAlive: true);

            Assert.That(living.Effects.Has("contusion"), Is.True,
                "the producer itself still creates the effect when the target is eligible");

            var machine = new RecordingReceiver(mechanical: true);
            OnHitEffectProducers.Apply(
                machine,
                weaponDopEffect: null,
                weaponDopDamage: 0f,
                weaponDopChance: 1f,
                dopChancePassed: true,
                ammoFireDamage: 0f,
                damageType: DamageType.Explosive,
                isExplosiveHit: true,
                wouldDie: true,
                targetIsImmuneToContusion: true,
                targetIsAlive: true);

            Assert.That(machine.Effects.Has("contusion"), Is.False,
                "a robot/mech must never receive contusion");
        }

        // ── helpers ──────────────────────────────────────────────────────────

        private static DamageSystem MakeImmediateDamageSystem(bool applyVulnerabilities)
        {
            var settings = OfflineScriptableObject.Create<PfeDebugSettings>();
            SetPrivateField(settings, "simTickEnabled", true);
            SetPrivateField(settings, "simTickDamage", false); // immediate: Report resolves now
            SetPrivateField(settings, "applyVulnerabilities", applyVulnerabilities);
            SetPrivateField(settings, "testDamage", false);    // exact arithmetic, no [0.7,1.3) spread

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
            Assert.That(field, Is.Not.Null, $"PfeDebugSettings.{name} was renamed; update this helper");
            field.SetValue(target, value);
        }

        private static DamageContext Context(
            float baseDamage = 10f,
            DamageType damageType = DamageType.PhysicalBullet)
            => new DamageContext(
                ownerId: default,
                weapon: null,
                baseDamage: baseDamage,
                explosionDamage: 0f,
                armorMultiplier: 1f,
                piercing: 0f,
                knockback: 0f,
                knockbackDir: default,
                critChance: 0f,
                critMultiplier: 1f,
                damageType: damageType,
                destroyTiles: 0f,
                penetrationChance: 0f,
                dopEffect: null,
                dopDamage: 0f,
                dopChance: 1f,
                missChance: 0f,
                precision: 0f,
                isMelee: false,
                ownerFaction: FactionType.Neutral,
                familyDamage: default);

        /// <summary>
        /// A receiver with a real <see cref="ActiveEffectSet"/> and a resolver that knows exactly one
        /// id, <c>contusion</c>. That makes the producer's <c>AddEffect</c> observable instead of
        /// silently refused by the null resolver a bare <see cref="UnitStats"/> gets.
        /// </summary>
        private sealed class RecordingReceiver : IEffectReceiver
        {
            private readonly ActiveEffectSet _effects;

            public RecordingReceiver(bool mechanical)
            {
                IsMechanical = mechanical;
                _effects = new ActiveEffectSet(new SilentHost(), new ContusionOnlyResolver());
            }

            public ActiveEffectSet Effects => _effects;
            public bool IsSusceptibleTo(DamageType type) => true;
            public PFE.Sim.Status.UnitStatusData Status { get; private set; }
                = PFE.Sim.Status.UnitStatusData.Default;
            public bool IsMechanical { get; }
            public void AccumulateWound(PFE.Sim.Status.UnitStatusKind kind, float amount) { }
            public void SetStun(int frames) { }
            public void RaiseStun(int frames) { }
        }

        private sealed class SilentHost : IEffectHost
        {
            public void OnEffectStarted(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectEnded(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectPayload(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectStepVisual(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectParamsChanged(ActiveEffectSet set) { }
        }

        private sealed class ContusionOnlyResolver : IEffectDefinitionResolver
        {
            private static readonly IEffectTemplate Contusion = new ContusionTemplate();
            public IEffectTemplate Resolve(string effectId) => effectId == "contusion" ? Contusion : null;
        }

        private sealed class ContusionTemplate : IEffectTemplate
        {
            public string effectId => "contusion";
            public EffectType type => EffectType.Neutral;
            public int durationTicks => 30;
            public bool forever => false;
            public float value => 0f;
            public bool add => false;
            public string afterEffectId => null;
            public int lvl1 => 0;
            public int lvl2 => 0;
            public int lvl3 => 0;
            public string[] deletesOnStart => Array.Empty<string>();
            public EffectParam[] effects => Array.Empty<EffectParam>();
        }
    }

    /// <summary>
    /// Asset + parser integrity for the same slice: the stale <c>robot</c>/turret data that made a
    /// re-import necessary, and the four <c>&lt;move&gt;</c> reads that had no writer before.
    /// </summary>
    [TestFixture]
    public class RobotDataIntegrityTests
    {
        private static UnitDefinition Unit(string id)
        {
            UnitDefinition definition = Resources.Load<UnitDefinition>("Units/" + id);
            Assert.That(definition, Is.Not.Null, $"Resources/Units/{id}.asset is missing");
            return definition;
        }

        private static WeaponDefinition Weapon(string id)
        {
            WeaponDefinition definition = Resources.Load<WeaponDefinition>("Weapons/" + id);
            Assert.That(definition, Is.Not.Null, $"Resources/Weapons/{id}.asset is missing");
            return definition;
        }

        // ── the four movement reads ─────────────────────────────────────────

        [Test]
        public void MovementParser_ReadsDamwallPlavLevitMaxAndLevitAccel()
        {
            const string row =
                "<unit id='x'><move speed='2' accel='2' jump='0' brake='1' plav='0' " +
                "levitaccel='1.2' damwall='30' levit_max='90'/></unit>";

            Assert.That(UnitMovementParser.ParseWallDamage(row), Is.EqualTo(30));
            Assert.That(UnitMovementParser.ParseCanSwim(row), Is.False);
            Assert.That(UnitMovementParser.ParseLevitationMax(row), Is.EqualTo(90f));
            Assert.That(UnitMovementParser.ParseLevitationAcceleration(row), Is.EqualTo(1.2f).Within(1e-6f));
        }

        [Test]
        public void MovementParser_ReturnsNullWhenTheRowIsSilent()
        {
            // AS3 wraps each assignment in `if(node.@x.length())`; a zero is a legal authored value.
            const string bare = "<unit id='x'><move speed='4'/></unit>";

            Assert.That(UnitMovementParser.ParseWallDamage(bare), Is.Null);
            Assert.That(UnitMovementParser.ParseCanSwim(bare), Is.Null);
            Assert.That(UnitMovementParser.ParseLevitationMax(bare), Is.Null);
            Assert.That(UnitMovementParser.ParseLevitationAcceleration(bare), Is.Null);
        }

        [Test]
        public void MovementParser_DoesNotReadGroundAccelAsLevitationAccel()
        {
            // The old `accel='` regex matched inside `levitaccel='`, which is exactly the bug the
            // leading `(?:^|\s)` anchor prevents.
            const string row = "<unit id='x'><move accel='3'/></unit>";
            Assert.That(UnitMovementParser.ParseLevitationAcceleration(row), Is.Null);
        }

        [Test]
        public void ExtrasParser_ReadsMechAndProjectsTheDoopClasses()
        {
            Assert.That(UnitExtrasParser.ParseMech("<unit><param mech='1' robot='1'/></unit>"), Is.True);
            Assert.That(UnitExtrasParser.ParseMech("<unit><param robot='1'/></unit>"), Is.False);

            Assert.That(UnitExtrasParser.ParseNonLiving("<unit><param doop='1'/></unit>", "anything"), Is.True);
            Assert.That(UnitExtrasParser.ParseNonLiving("<unit><param robot='1'/></unit>", "transmitter"), Is.True,
                "UnitTransmitter.as:34 sets doop=true in its constructor");
            Assert.That(UnitExtrasParser.ParseNonLiving("<unit><param robot='1'/></unit>", "robobrain"), Is.False);

            Assert.That(UnitExtrasParser.IsNonLivingClassId("triglaser"), Is.True);
            Assert.That(UnitExtrasParser.IsNonLivingClassId("mtrap"), Is.True);
            Assert.That(UnitExtrasParser.IsNonLivingClassId("robobrain"), Is.False);
        }

        // ── the live assets ──────────────────────────────────────────────────

        [Test]
        public void RobotDamageTypes_MatchTheAs3TipdamValues()
        {
            // tipdam is the CONTACT damage type; absent means D_PHIS (2, PhysicalMelee).
            Assert.That(Unit("bossdron").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("dron1").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("dron2").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("dron3").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("dront").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("roller").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("roller2").damageType, Is.EqualTo(DamageType.Spark));
            Assert.That(Unit("turret3").damageType, Is.EqualTo(DamageType.Spark));

            Assert.That(Unit("vortex").damageType, Is.EqualTo(DamageType.Blade));
            Assert.That(Unit("gutsy").damageType, Is.EqualTo(DamageType.Blade));
            Assert.That(Unit("gutsy1").damageType, Is.EqualTo(DamageType.Blade));
            Assert.That(Unit("msp").damageType, Is.EqualTo(DamageType.Explosive));
            Assert.That(Unit("scythe").damageType, Is.EqualTo(DamageType.Fang));
            Assert.That(Unit("mtrap").damageType, Is.EqualTo(DamageType.Fang));
            Assert.That(Unit("transmitter").damageType, Is.EqualTo(DamageType.Necrotic));

            // The silent rows keep the oracle's declared default.
            Assert.That(Unit("robobrain").damageType, Is.EqualTo(DamageType.PhysicalMelee));
            Assert.That(Unit("bossultra").damageType, Is.EqualTo(DamageType.PhysicalMelee));
        }

        [Test]
        public void RobotVisionAndFaction_MatchTheAs3Rows()
        {
            Assert.That(Unit("spritebot").vision, Is.EqualTo(0.3f).Within(1e-6f),
                "AllData.as:1634 authors vision='0.3'");
            Assert.That(Unit("robot").fraction, Is.EqualTo(FactionType.Neutral),
                "<unit id='robot' cat='1'/> has no fraction attribute; AS3 defaults to Neutral");
        }

        [Test]
        public void Dront_HasItsVisualReference()
        {
            UnitDefinition dront = Unit("dront");

            Assert.That(dront.visualClassName, Is.EqualTo("visualMegaDron"));
            Assert.That(dront.sprite, Is.Not.Null, "a null sprite is why dront was invisible");
            Assert.That(dront.spriteSheet, Is.Not.Null);
            Assert.That(dront.spriteSheet.Length, Is.EqualTo(1));
            Assert.That(dront.spriteSheet[0], Is.Not.Null);
            Assert.That(dront.spriteSheetColumns, Is.EqualTo(1));
            Assert.That(dront.spriteSheetRows, Is.EqualTo(1));
        }

        [Test]
        public void RobotMovementData_MatchesTheAs3Rows()
        {
            UnitDefinition robobrain = Unit("robobrain");
            Assert.That(robobrain.wallDamage, Is.EqualTo(30));
            Assert.That(robobrain.canSwim, Is.False, "plav='0'");
            Assert.That(robobrain.levitMax, Is.EqualTo(90f));
            Assert.That(robobrain.levitationAcceleration, Is.EqualTo(1.2f).Within(1e-6f));
            Assert.That(robobrain.jumpForce, Is.Zero);

            Assert.That(Unit("sentinel").wallDamage, Is.EqualTo(90));
            Assert.That(Unit("gutsy").canSwim, Is.False);
            Assert.That(Unit("msp").canSwim, Is.False);
            Assert.That(Unit("msp").levitationAcceleration, Is.EqualTo(0.8f).Within(1e-6f));
            Assert.That(Unit("dron3").levitMax, Is.EqualTo(15f));
            Assert.That(Unit("roller").levitationAcceleration, Is.Zero);
            Assert.That(Unit("turret1").wallDamage, Is.EqualTo(25));
            Assert.That(Unit("turret3").wallDamage, Is.EqualTo(35));
        }

        [Test]
        public void MechAndDoopFlags_AreOnTheLiveAssets()
        {
            UnitDefinition thunderhead = Unit("thunderhead");
            Assert.That(thunderhead.isMech, Is.True, "<param mech='1'/>");
            Assert.That(thunderhead.isMechanical, Is.False, "thunderhead authors no robot='1'");

            Assert.That(Unit("mwall").isMech, Is.True);
            Assert.That(Unit("scythe").isMech, Is.True);
            Assert.That(Unit("mtrap").isMech, Is.True);
            Assert.That(Unit("triglaser").isMech, Is.True);
            Assert.That(Unit("destr1").isMech, Is.True);

            Assert.That(Unit("transmitter").isNonLiving, Is.True, "UnitTransmitter.as:34 sets doop=true");
            Assert.That(Unit("transmitter").isMech, Is.True);
            Assert.That(Unit("mtrap").isNonLiving, Is.True, "UnitTrap.as:28 sets doop=true");
            Assert.That(Unit("robobrain").isNonLiving, Is.False);
        }

        [Test]
        public void RobotWeaponDrot_MatchesTheAs3PhisValues()
        {
            Assert.That(Weapon("robofire").drot, Is.EqualTo(5f).Within(1e-6f));
            Assert.That(Weapon("robofire2").drot, Is.EqualTo(5f).Within(1e-6f));
            Assert.That(Weapon("roboplam").drot, Is.EqualTo(11f).Within(1e-6f));
            Assert.That(Weapon("robosparkl").drot, Is.EqualTo(15f).Within(1e-6f));
            Assert.That(Weapon("robonova").drot, Is.EqualTo(15f).Within(1e-6f));
            Assert.That(Weapon("robominigun").drot, Is.EqualTo(12f).Within(1e-6f));
            Assert.That(Weapon("robogatl").drot, Is.EqualTo(12f).Within(1e-6f));
            Assert.That(Weapon("robogatp").drot, Is.EqualTo(12f).Within(1e-6f));
            Assert.That(Weapon("robogatp2").drot, Is.EqualTo(12f).Within(1e-6f));

            Assert.That(Weapon("ttweap1").drot, Is.EqualTo(12f).Within(1e-6f));
            Assert.That(Weapon("ttweap2").drot, Is.EqualTo(10f).Within(1e-6f));
            Assert.That(Weapon("ttweap3").drot, Is.EqualTo(1.3f).Within(1e-6f));
            Assert.That(Weapon("ttweap4").drot, Is.EqualTo(6f).Within(1e-6f));
            Assert.That(Weapon("ttweap5").drot, Is.EqualTo(10f).Within(1e-6f));
            Assert.That(Weapon("ttweap6").drot, Is.EqualTo(1f).Within(1e-6f));
        }
    }
}
