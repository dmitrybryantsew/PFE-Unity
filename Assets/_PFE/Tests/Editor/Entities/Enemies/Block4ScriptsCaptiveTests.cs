using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Units;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Security;
using PFE.Systems.Weapons;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// A live <see cref="ArmedShooterBrain"/> on a real <see cref="EnemyController"/> with the unit
    /// alarm-script seam exposed for the Block 4 fixtures.
    /// </summary>
    public sealed class Block4ProbeBrain : ArmedShooterBrain
    {
        public int AlarmScriptStarts;

        public bool ScrAlarmOn
        {
            get => _scrAlarmOn;
            set => _scrAlarmOn = value;
        }

        public bool TryStartAlarmNow() => TryStartAuthoredAlarmScript();

        protected override void RunAuthoredAlarmScript()
        {
            AlarmScriptStarts++;
            base.RunAuthoredAlarmScript();
        }
    }

    /// <summary>The unit host the alarm-script fixture wires into <see cref="AreaTriggerSystem"/>.</summary>
    internal sealed class Block4FakeUnitHost : IUnitCommandHost
    {
        public UnitController Target;
        public readonly List<string> Verbs = new List<string>();

        public bool UnitCommand(RoomInstance room, string uidOrCode, string command, string value)
        {
            if (Target == null) return false;
            Verbs.Add(command);
            return Target.Command(command, value);
        }
    }

    /// <summary>Records one-shot sound requests for the captive <c>metal_door_open</c> assertion.</summary>
    internal sealed class Block4RecordingSoundService : ISoundService
    {
        public readonly List<(string Id, Vector2 Position)> OneShots = new List<(string, Vector2)>();

        public void Play(string id, Vector2 worldPos, float volumeScale = 1f)
            => OneShots.Add((id, worldPos));

        public bool Has(string id) => true;

        public void PlayLoop(string id, object key, float volume = 1f) { }
            public void SetLoopVolume(object key, float volume) { }
        public void PlayLoopFromTime(string id, object key, float startTimeSec, float volume = 1f) { }
        public float GetLoopTime(object key) => -1f;
        public void StopLoop(object key) { }
        public void StopAll() { }
        public float SfxVolume { get; set; } = 1f;
    }

    /// <summary>A captive whose barks are recorded instead of resolved from the voice table.</summary>
    public sealed class Block4TestCaptiveController : UnitCaptiveController
    {
        public readonly List<ReplicKind> Replicated = new List<ReplicKind>();

        public override bool TryReplic(ReplicKind kind)
        {
            Replicated.Add(kind);
            return true;
        }

        public int ReplicCooldown => _replicCooldown;

        public void SetReplicCooldown(int ticks)
        {
            _replicCooldown = ticks;
        }
    }

    /// <summary>An armed shooter with an injected weapon so the off/on trigger release is observable.</summary>
    public sealed class Block4TestShooterController : ArmedShooterController
    {
        public WeaponDefinition TestWeapon;

        protected override bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
        {
            if (TestWeapon != null && string.Equals(weaponId, TestWeapon.weaponId, StringComparison.Ordinal))
            {
                definition = TestWeapon;
                return true;
            }

            definition = null;
            return false;
        }
    }

    internal sealed class Block4NullProjectileFactory : IProjectileFactory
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

    internal sealed class Block4FixedRng : IRngService
    {
        private readonly float _value;

        public Block4FixedRng(float value)
        {
            _value = value;
        }

        public int Range(int minInclusive, int maxExclusive) => minInclusive;
        public float NextFloat() => _value;
        public uint NextUInt() => 0u;
        public int NextInt(int maxExclusive) => 0;
        public float Range(float min, float max) => min;
        public bool Chance(float probability) => _value < probability;
        public void Shuffle<T>(IList<T> list) { }
        public IRngService GetStream(RngStream stream, int? salt = null) => this;
    }

    /// <summary>
    /// Block 4 of the raider/slaver parity pass вЂ” authored unit alarm scripts (SLAV-01 / RAID-18), the
    /// raider-family <c>off</c>/<c>on</c>/<c>turn</c> commands and <c>show</c> camera focus (SLAV-03 /
    /// RAID-18), and <c>UnitCaptive</c> parity (SLAV-04).
    /// </summary>
    [TestFixture]
    public sealed class Block4ScriptsCaptiveTests
    {
        private readonly List<UnityEngine.Object> _created = new List<UnityEngine.Object>();

        [TearDown]
        public void TearDown()
        {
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

        // в”Ђв”Ђ Shared fixtures в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private UnitController NewTarget(string name, FactionType faction = FactionType.Player)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "block4_target";
            def.fraction = faction;
            def.health = 100;

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var unit = go.AddComponent<UnitController>();
            unit.Initialize(def, new UnitStats(100f, 0f));
            return unit;
        }

        private Block4ProbeBrain SpawnProbeShooter(
            string name, UnitInstance placement = null, string unitId = "slaver3",
            string parentId = "slaver", float maxHp = 500f)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = unitId;
            def.parentId = parentId;
            def.fraction = FactionType.Raider;
            def.moveSpeed = 4f;
            def.runMultiplier = 2f;
            def.vision = 1f;
            def.ear = 1f;

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<EnemyController>();
            var brain = go.AddComponent<Block4ProbeBrain>();
            controller.Initialize(def, new UnitStats(maxHp, 0f));

            if (placement != null)
            {
                controller.ApplyPlacement(placement);
            }

            return brain;
        }

        private WeaponDefinition NewGun(string id = "block4_gun")
        {
            WeaponDefinition weapon = Track(ScriptableObject.CreateInstance<WeaponDefinition>());
            weapon.weaponId = id;
            weapon.weaponType = WeaponType.Guns;
            weapon.baseDamage = 10f;
            weapon.rapid = 10f;
            weapon.maxDurability = 150;
            weapon.magazineSize = 10;
            weapon.ammoPerShot = 1;
            weapon.reloadTime = 1f;
            weapon.skillLevel = 2;
            weapon.weaponLevel = 0;
            return weapon;
        }

        private (Block4TestShooterController controller, ArmedShooterBrain brain) NewShooter(
            string name, WeaponDefinition weapon = null)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "slaver3";
            def.parentId = "slaver";
            def.fraction = FactionType.Raider;
            def.skill = 1f;
            def.isStable = true;
            def.runMultiplier = 2f;
            def.moveSpeed = 4f;
            if (weapon != null)
            {
                def.weapons = new[] { new WeaponChance(weapon.weaponId, 1f, 0, false) };
            }

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            go.AddComponent<ArmedShooterBrain>();
            var controller = go.AddComponent<Block4TestShooterController>();
            controller.TestWeapon = weapon;
            controller.SetWeaponServices(new Block4NullProjectileFactory());
            controller.Initialize(def, new UnitStats(100f, 0f));
            return (controller, controller.Brain as ArmedShooterBrain);
        }

        private Block4TestCaptiveController NewCaptive(
            string name, Action<UnitInstance> configure, string qid, out UnitInstance placement)
        {
            UnitDefinition def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = "captive";
            def.fraction = FactionType.Player;
            def.health = 100;
            def.isInvulnerable = true;
            def.isNpc = true;

            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var captive = go.AddComponent<Block4TestCaptiveController>();
            captive.Initialize(def, new UnitStats(100f, 0f));

            placement = new UnitInstance { unitId = "captive", code = name + "Code" };
            if (!string.IsNullOrEmpty(qid)) placement.SetAttribute("qid", qid);
            configure?.Invoke(placement);
            captive.ApplyPlacement(placement);
            return captive;
        }

        private Block4TestCaptiveController NewCaptive(
            string name, Action<UnitInstance> configure = null, string qid = null)
            => NewCaptive(name, configure, qid, out _);

        // в”Ђв”Ђ SLAV-01 / RAID-18: authored unit alarm scripts в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void AuthoredAlarmScript_RunsOnceOnFirstSighting_AndDoesNotReRun()
        {
            var placement = new UnitInstance { unitId = "slaver3", uid = "overseer", code = "overseerCode" };
            var alarm = new MapObjectScriptData { eventName = "alarm" };
            // Base `Unit.command` verbs (`activate`, `fraction`, `show`) are handled by the plain
            // EnemyController this fixture builds; the raider-family `off`/`on`/`turn` verbs are
            // covered by the ArmedShooterController fixtures below.
            alarm.actions.Add(new MapObjectScriptActionData { act = "fraction", targ = "this", val = "100" });
            alarm.actions.Add(new MapObjectScriptActionData { act = "fraction", targ = "this", val = "0" });
            placement.scripts.Add(alarm);

            Block4ProbeBrain brain = SpawnProbeShooter("OverseerShooter", placement);
            var controller = (EnemyController)brain.Controller;
            Assert.AreEqual(FactionType.Raider, controller.Faction, "precondition: the row's faction");

            var room = new RoomInstance();
            room.units.Add(placement);

            var host = new Block4FakeUnitHost { Target = controller };
            var system = new AreaTriggerSystem();
            try
            {
                system.SetUnitHost(host);
                controller.UnitAlarmScriptRequested += _ => system.OnUnitAlarm(room, placement);

                UnitController target = NewTarget("OverseerTarget");
                brain.Blackboard.TargetUnit = target;

                Assert.IsTrue(brain.ScrAlarmOn, "precondition: the one-shot latch starts armed");
                Assert.IsTrue(brain.TryStartAlarmNow(),
                    "the first committed sighting starts the placement's authored alarm script");
                Assert.AreEqual(1, brain.AlarmScriptStarts);
                Assert.IsFalse(brain.ScrAlarmOn, "`scrAlarmOn = false` (UnitRaider.as:805)");
                Assert.AreEqual(2, host.Verbs.Count,
                    "both actions ran вЂ” inline scripts with no @t are synchronous");
                Assert.AreEqual("fraction", host.Verbs[0]);
                Assert.AreEqual("fraction", host.Verbs[1]);
                Assert.AreEqual(FactionType.Neutral, controller.Faction,
                    "the script's second action ran after the first (100 в†’ 0)");

                Assert.IsFalse(brain.TryStartAlarmNow(), "a second sighting must not re-run the script");
                Assert.AreEqual(1, brain.AlarmScriptStarts);
                Assert.AreEqual(2, host.Verbs.Count);
            }
            finally
            {
                system.Dispose();
            }
        }

        [Test]
        public void PlacementWithoutAlarmScript_NeverStartsOne()
        {
            var placement = new UnitInstance { unitId = "slaver3", code = "noAlarmCode" };
            Block4ProbeBrain brain = SpawnProbeShooter("NoAlarmShooter", placement);
            brain.Blackboard.TargetUnit = NewTarget("NoAlarmTarget");

            Assert.IsFalse(brain.TryStartAlarmNow());
            Assert.AreEqual(0, brain.AlarmScriptStarts);
            Assert.IsTrue(brain.ScrAlarmOn,
                "a unit with no scrAlarm is not latched just because it saw someone");
        }

        [Test]
        public void Damage_ClearsScrAlarmOn()
        {
            var placement = new UnitInstance { unitId = "slaver3", code = "damageAlarmCode" };
            Block4ProbeBrain brain = SpawnProbeShooter("DamageAlarmShooter", placement);
            var controller = (EnemyController)brain.Controller;

            brain.ScrAlarmOn = true;
            controller.TakeDamage(1f);

            Assert.IsFalse(brain.ScrAlarmOn,
                "`this.scrAlarmOn = false;` (`UnitRaider.as:1457`) вЂ” damage spends the one-shot script");
        }

        // в”Ђв”Ђ RAID-18 / SLAV-03: off / on / turn and show в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void OffAndOn_ToggleControlOn_StopMovement_ReleaseTrigger_AndSkipTheStateMachine()
        {
            WeaponDefinition weapon = NewGun();
            (Block4TestShooterController controller, ArmedShooterBrain brain) = NewShooter("OverseerSlaver", weapon);
            Assert.IsNotNull(brain, "precondition: the armed shooter brain is attached");
            Assert.IsTrue(controller.ControlOn, "default controlOn is true (UnitRaider.as:61)");

            controller.SetVelocityX(5f);
            Assert.AreNotEqual(0f, controller.Velocity.x, "precondition: moving horizontally");
            Assert.IsNotNull(controller.WeaponMount, "precondition: the test gun mounted");
            controller.WeaponMount.SetFiring(true);
            Assert.IsTrue(controller.WeaponMount.IsFiring, "precondition: trigger held");

            Assert.IsTrue(controller.Command("off", null));
            Assert.IsFalse(controller.ControlOn, "`controlOn = false` (UnitRaider.as:1582)");
            Assert.AreEqual(0f, controller.Velocity.x, 1e-4f,
                "`walk = 0;` вЂ” horizontal movement stops immediately");
            Assert.IsFalse(controller.WeaponMount.IsFiring, "the held trigger is released");

            UnitController target = NewTarget("OffTarget");
            brain.Blackboard.TargetUnit = target;
            brain.Blackboard.HasLineOfSight = true;
            brain.Blackboard.ShockTimerTicks = 10;
            brain.SetState(EnemyAIState.Idle);

            brain.SimTick(0);

            Assert.AreEqual(EnemyAIState.Idle, brain.CurrentState,
                "with controlOn false the state machine is skipped вЂ” sighting does not promote to Alert");
            Assert.AreEqual(10, brain.Blackboard.ShockTimerTicks,
                "perception/timers in base.SimTick are skipped while off");

            Assert.IsTrue(controller.Command("on", null));
            Assert.IsTrue(controller.ControlOn);

            brain.Blackboard.TargetUnit = null;
            brain.Blackboard.HasLineOfSight = false;
            brain.SimTick(0);

            Assert.AreEqual(9, brain.Blackboard.ShockTimerTicks,
                "after `on` the base tick runs again (UpdatePerception ticks the timers)");
            Assert.IsTrue(controller.Command("show", null),
                "show is a base Unit.command verb and remains handled");
            CameraFollow.ClearShowOn();
        }

        [Test]
        public void TurnCommand_FlipsFacesAndSetsFacingImmediately()
        {
            (Block4TestShooterController controller, ArmedShooterBrain brain) = NewShooter("TurnSlaver");
            controller.SetFacing(1);
            Assert.AreEqual(1, controller.FacingDirection);

            Assert.IsTrue(controller.Command("turn", "0"));
            Assert.AreEqual(-1, controller.FacingDirection, "turn 0 flips `storona`");
            Assert.AreEqual(-1, brain.Blackboard.FacingDirection, "the perception cone matches the flip");

            Assert.IsTrue(controller.Command("turn", "0"));
            Assert.AreEqual(1, controller.FacingDirection);
            Assert.AreEqual(1, brain.Blackboard.FacingDirection);

            Assert.IsTrue(controller.Command("turn", "-1"));
            Assert.AreEqual(-1, controller.FacingDirection, "turn -1 faces left");

            Assert.IsTrue(controller.Command("turn", "1"));
            Assert.AreEqual(1, controller.FacingDirection, "turn 1 faces right");

            Assert.IsTrue(controller.Command("turn", "-1"));
            Assert.IsTrue(controller.Command("turn", ""));
            Assert.AreEqual(1, controller.FacingDirection, "any other value faces right (else arm)");
            Assert.AreEqual(1, brain.Blackboard.FacingDirection);
        }

        [Test]
        public void ShowCommand_FocusesCameraOnTheUnit_AndReturnsHandled()
        {
            var go = Track(new GameObject("SharpProbe"));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var unit = go.AddComponent<UnitController>();
            unit.transform.position = new Vector3(2.5f, -1.25f, 0f);

            Vector3 focused = Vector3.zero;
            int focusCalls = 0;
            Action<Vector3> handler = pos =>
            {
                focused = pos;
                focusCalls++;
            };

            CameraFollow.FocusRequested += handler;
            try
            {
                CameraFollow.ClearShowOn();

                Assert.IsTrue(unit.Command("show", null),
                    "`show` on a targeted unit is handled (Obj.as:221-229)");
                Assert.AreEqual(1, focusCalls, "the camera focus seam was invoked");
                Assert.AreEqual(unit.transform.position, focused);
                Assert.IsTrue(CameraFollow.ShowOn);
                Assert.AreEqual(unit.transform.position, CameraFollow.ShowTarget);

                // No-target `show` still clears the camera focus (`Script.as:416-419`).
                var runner = new ScriptRunner();
                var script = new MapObjectScriptData();
                script.actions.Add(new MapObjectScriptActionData { act = "show" });
                runner.Run(new RoomInstance(), script);
                Assert.IsFalse(CameraFollow.ShowOn,
                    "a no-target `show` still clears the camera focus / intro pan");
            }
            finally
            {
                CameraFollow.FocusRequested -= handler;
                CameraFollow.ClearShowOn();
            }
        }

        // в”Ђв”Ђ SLAV-04: UnitCaptiveController в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void CaptiveDefaults_UseLockOneRandomTrAndMaleMapping()
        {
            Block4TestCaptiveController captive = NewCaptive("DefaultCaptive", null, null, out UnitInstance placement);

            Assert.AreEqual(1, captive.LockDifficulty,
                "`if(param3 == null || param3.@lock.length() == 0) inter.lock = 1;` (UnitCaptive.as:62-65)");
            Assert.IsTrue(captive.IsLocked);
            Assert.That(captive.Tr, Is.InRange(1, 11), "default `tr = floor(random*11 + 1)`");
            Assert.AreEqual(0, captive.CageFrame);
            Assert.IsFalse(captive.IsNovoi);
            Assert.AreEqual(captive.Tr >= 9, captive.IsMale, "`tr >= 9 в†’ msex = true`");
            Assert.AreEqual(captive.IsMale, captive.ReplicUsesMaleForms);
            Assert.AreEqual(0, captive.StatusCapt);
            Assert.IsFalse(captive.IsFreed);
            Assert.IsTrue(captive.IsNpc, "captive.asset carries isNpc=1 (Block 1)");
            Assert.IsTrue(captive.IsInvulnerable, "captive.asset carries isInvulnerable=1 (Block 1)");
            Assert.IsTrue(captive.CanInteract(null));
            Assert.AreEqual(30, captive.HoldFramesFor(null),
                "a locked captive holds for getLockPickTime(1, 1) вЂ” 30 ticks with no stats");
            Assert.IsFalse(placement.isDead);
        }

        [TestCase(12, true, true)]
        [TestCase(9, false, true)]
        [TestCase(8, false, false)]
        [TestCase(3, false, false)]
        public void CaptiveTr_MapsNovoiAndMale(int tr, bool expectedNovoi, bool expectedMale)
        {
            Block4TestCaptiveController captive = NewCaptive(
                "TrCaptive" + tr,
                configure: p =>
                {
                    p.SetAttribute("tr", tr.ToString());
                    p.SetAttribute("sr", "4");
                });

            Assert.AreEqual(tr, captive.Tr);
            Assert.AreEqual(4, captive.CageFrame);
            Assert.AreEqual(expectedNovoi, captive.IsNovoi);
            Assert.AreEqual(expectedMale, captive.IsMale);
            Assert.AreEqual(expectedMale, captive.ReplicUsesMaleForms);
        }

        [Test]
        public void CaptivePlacement_ParsesAuthoredLockAndStatusCapt()
        {
            Block4TestCaptiveController locked = NewCaptive(
                "LockedCaptive", configure: p => p.SetAttribute("lock", "5"));
            Assert.AreEqual(5, locked.LockDifficulty);

            Block4TestCaptiveController open = NewCaptive(
                "OpenCaptive", configure: p => p.SetAttribute("st", "1"));
            Assert.IsTrue(open.IsFreed);
            Assert.AreEqual(1, open.StatusCapt);
            Assert.IsFalse(open.IsLocked);
            Assert.IsFalse(open.CanInteract(null));
            Assert.IsFalse(open.IsNpc);
            Assert.AreEqual(FactionType.Neutral, open.Faction);
            Assert.AreEqual(
                PFE.UI.Common.PfeTextTableProvider.Shared.Text("u", "cage"),
                open.DisplayName,
                "an authored-open cage already uses the `cage` name");
        }

        [Test]
        public void CaptiveFree_Pays500Xp_IncrementsQuest_OpensCage_PlaysSoundAndVse()
        {
            Block4TestCaptiveController captive = NewCaptive(
                "FreeCaptive", configure: p => p.SetAttribute("tr", "3"), qid: "captiveQuest",
                out UnitInstance placement);
            captive.transform.position = new Vector3(3f, 4f, 0f);

            var sound = new Block4RecordingSoundService();
            captive.SetSoundService(sound);
            int xpAmount = -1;
            Vector3 xpPosition = default;
            captive.XpGrant = (amount, pos) =>
            {
                xpAmount = amount;
                xpPosition = pos;
            };
            var questIncrements = new List<(string Id, int Delta)>();
            captive.QuestIncrement = (id, delta) => questIncrements.Add((id, delta));
            var itemScripts = new List<string>();
            captive.QuestItemScript = id => itemScripts.Add(id);
            captive.SetReplicCooldown(777);

            bool cageOpened = false;
            captive.CageOpened += () => cageOpened = true;

            captive.Free();

            Assert.AreEqual(500, xpAmount, "loc.takeXP(500, ...) (UnitCaptive.as:125)");
            Assert.AreEqual(captive.transform.position, xpPosition, "XP is paid at the unit's position");
            Assert.AreEqual(1, questIncrements.Count);
            Assert.AreEqual("captiveQuest", questIncrements[0].Id);
            Assert.AreEqual(1, questIncrements[0].Delta);
            Assert.AreEqual(0, captive.ReplicCooldownTicks,
                "Free resets the speech cooldown (`t_replic = 0`) before speaking `vse`");
            CollectionAssert.AreEqual(new[] { "captiveQuest" }, itemScripts,
                "land.itemScripts[questId] starts before the quest increment");
            Assert.AreEqual(
                PFE.UI.Common.PfeTextTableProvider.Shared.Text("u", "cage"),
                captive.DisplayName,
                "`id = \"cage\"; nazv = Res.txt(\"u\", id)` (UnitCaptive.as:122-123)");
            Assert.IsTrue(captive.IsFreed);
            Assert.AreEqual(1, captive.StatusCapt);
            Assert.IsFalse(captive.CanInteract(null), "`inter.active = false`");
            Assert.IsTrue(cageOpened, "the open visual seam fired");
            Assert.IsFalse(captive.IsLocked);
            Assert.AreEqual(0, captive.LockDifficulty);
            Assert.IsFalse(captive.IsNpc, "`npc = false` (UnitCaptive.as:124)");
            Assert.AreEqual(FactionType.Neutral, captive.Faction, "`fraction = 0` (UnitCaptive.as:126)");
            Assert.IsFalse(placement.isDead,
                "the opened cage stays in the room as a live prop, not a dead enemy record");

            CollectionAssert.AreEqual(
                new[] { (UnitCaptiveController.MetalDoorOpenSoundId, new Vector2(3f, 4f)) },
                sound.OneShots,
                "`sound(\"metal_door_open\")` (UnitCaptive.as:114)");
            CollectionAssert.AreEqual(new[] { ReplicKind.Vse }, captive.Replicated,
                "`if(!this.novoi) replic(\"vse\")` (UnitCaptive.as:116-119)");

            // A second interaction must do nothing: the opened cage stays in the room, not dead.
            captive.Interact(null);
            Assert.AreEqual(500, xpAmount);
            Assert.AreEqual(1, questIncrements.Count);
            Assert.AreEqual(1, sound.OneShots.Count);
            Assert.AreEqual(1, captive.Replicated.Count);
        }

        [Test]
        public void CaptiveFree_OnNovoi_SuppressesVseButStillFreesAndRewards()
        {
            Block4TestCaptiveController captive = NewCaptive(
                "SilentCaptive", configure: p => p.SetAttribute("tr", "12"), qid: "silentQuest");
            var sound = new Block4RecordingSoundService();
            captive.SetSoundService(sound);
            int xpAmount = -1;
            captive.XpGrant = (amount, pos) => xpAmount = amount;
            var questIncrements = new List<string>();
            captive.QuestIncrement = (id, delta) => questIncrements.Add(id);
            captive.QuestItemScript = id => { };

            captive.Free();

            Assert.IsTrue(captive.IsNovoi);
            Assert.AreEqual(500, xpAmount, "novoi only suppresses barks, not the reward");
            CollectionAssert.AreEqual(new[] { "silentQuest" }, questIncrements);
            Assert.AreEqual(1, sound.OneShots.Count, "the door sound still plays");
            Assert.AreEqual(0, captive.Replicated.Count, "`novoi` is silent вЂ” no `vse`");
            Assert.IsTrue(captive.IsFreed);
            Assert.IsFalse(captive.IsNpc);
            Assert.AreEqual(FactionType.Neutral, captive.Faction);
        }

        [Test]
        public void CaptiveFree_OnAnAuthoredOpenStatus_DoesNotPayRewardsAgain()
        {
            Block4TestCaptiveController captive = NewCaptive(
                "AlreadyOpenCaptive",
                configure: p =>
                {
                    p.SetAttribute("tr", "2");
                    p.SetAttribute("st", "1");
                },
                qid: "alreadyOpenQuest");
            var sound = new Block4RecordingSoundService();
            captive.SetSoundService(sound);
            int xpAmount = -1;
            captive.XpGrant = (amount, pos) => xpAmount = amount;
            int questCalls = 0;
            captive.QuestIncrement = (id, delta) => questCalls++;

            captive.Free();

            Assert.AreEqual(-1, xpAmount, "a constructor-opened cage never runs free()'s rewards");
            Assert.AreEqual(0, questCalls);
            Assert.AreEqual(0, sound.OneShots.Count);
            Assert.AreEqual(0, captive.Replicated.Count);
        }

        [Test]
        public void LockedCaptive_UsesTheLockpickFlow_TwoPressesToFree()
        {
            IRngService previous = SecurityRuntime.Rng;
            try
            {
                SecurityRuntime.SetRngForTests(new Block4FixedRng(0.99f));

                Block4TestCaptiveController captive = NewCaptive(
                    "PickCaptive",
                    configure: p =>
                    {
                        p.SetAttribute("tr", "2");
                        p.SetAttribute("qid", "pickQuest");
                    });
                var userGo = Track(new GameObject("PickUser"));
                var sound = new Block4RecordingSoundService();
                captive.SetSoundService(sound);
                int xpAmount = -1;
                captive.XpGrant = (amount, pos) => xpAmount = amount;
                captive.QuestItemScript = id => { };
                captive.QuestIncrement = (id, delta) => { };

                Assert.IsTrue(captive.IsLocked, "precondition: default lock 1");
                Assert.AreEqual(30, captive.HoldFramesFor(userGo),
                    "a locked captive adds the pick hold before acting");

                // First press: one lockpicking attempt. The default at_once=0 means the lock opens
                // but the cage is not freed in the same press (Interact.as:1224-1227, UnitCaptive).
                captive.Interact(userGo);

                Assert.IsFalse(captive.IsLocked, "the successful attempt opened the lock");
                Assert.IsFalse(captive.IsFreed, "with at_once=0 the lock press does not also run free()");
                Assert.AreEqual(-1, xpAmount);
                Assert.AreEqual(0, sound.OneShots.Count);

                // Second press: unlocked cage в†’ free().
                captive.Interact(userGo);
                Assert.IsTrue(captive.IsFreed);
                Assert.AreEqual(500, xpAmount);
                Assert.AreEqual(1, sound.OneShots.Count);
            }
            finally
            {
                SecurityRuntime.SetRngForTests(previous);
            }
        }

        [Test]
        public void LockedCaptive_FailedAttempt_KeepsTheLock()
        {
            IRngService previous = SecurityRuntime.Rng;
            try
            {
                SecurityRuntime.SetRngForTests(new Block4FixedRng(0.0f));

                Block4TestCaptiveController captive = NewCaptive(
                    "FailPickCaptive", configure: p => p.SetAttribute("tr", "2"));
                var userGo = Track(new GameObject("FailPickUser"));
                int xpAmount = -1;
                captive.XpGrant = (amount, pos) => xpAmount = amount;

                captive.Interact(userGo);

                Assert.IsTrue(captive.IsLocked, "a failed roll does not open the lock");
                Assert.IsFalse(captive.IsFreed);
                Assert.AreEqual(-1, xpAmount);
                Assert.That(captive.LockDifficulty, Is.EqualTo(1));
            }
            finally
            {
                SecurityRuntime.SetRngForTests(previous);
            }
        }

        [Test]
        public void CaptiveChatter_ReArmsInto1000To1499_AndIsSilentForNovoiAndFreed()
        {
            Block4TestCaptiveController captive = NewCaptive(
                "ChattyCaptive", configure: p => p.SetAttribute("tr", "1"));
            Assert.That(captive.ReplicCooldown, Is.InRange(0, 1499),
                "initial `t_replic = Math.random() * 1500` (truncated)");

            captive.SetReplicCooldown(2);
            captive.TickControl();
            Assert.AreEqual(0, captive.Replicated.Count, "the countdown has not expired yet");

            captive.TickControl();
            CollectionAssert.AreEqual(new[] { ReplicKind.Neutral }, captive.Replicated,
                "`replic(\"neutral\")` when t_replic reaches 0 (UnitCaptive.as:144-149)");
            Assert.That(captive.ReplicCooldown, Is.InRange(1000, 1499),
                "re-armed to `Math.random() * 500 + 1000`");

            int afterFirstBark = captive.Replicated.Count;
            captive.TickControl();
            Assert.AreEqual(afterFirstBark, captive.Replicated.Count,
                "the re-armed cooldown keeps the captive quiet on the next tick");

            Block4TestCaptiveController silent = NewCaptive(
                "SilentChatterCaptive", configure: p => p.SetAttribute("tr", "12"));
            silent.SetReplicCooldown(0);
            for (int i = 0; i < 5; i++) silent.TickControl();
            Assert.AreEqual(0, silent.Replicated.Count, "`if(statusCapt > 0 || novoi) return;`");

            Block4TestCaptiveController freed = NewCaptive(
                "FreedChatterCaptive", configure: p => p.SetAttribute("tr", "1"));
            freed.XpGrant = (amount, pos) => { };
            freed.Free();
            freed.SetReplicCooldown(0);
            for (int i = 0; i < 5; i++) freed.TickControl();
            Assert.AreEqual(1, freed.Replicated.Count,
                "after Free only the vse bark is present вЂ” the opened cage stops chattering");
            CollectionAssert.AreEqual(new[] { ReplicKind.Vse }, freed.Replicated);
        }
    }
}
