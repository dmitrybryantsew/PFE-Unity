using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Map.Serialization;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Security;
using UnityEngine;

namespace PFE.Tests.EditMode.Systems.Map
{
    /// <summary>
    /// ROBOT-06 вЂ” the robocell spawn network (<c>Location.robocellActivate</c> + <c>Interact.genRobot</c>),
    /// the <c>robots</c> script verb, the runtime <c>homeStable</c>/<c>homeAtk</c> location rules and the
    /// explicit <c>reprog</c> tracking on turrets.
    /// </summary>
    [TestFixture]
    public class RobocellNetworkTests
    {
        private sealed class FixedRng : IRngService
        {
            private readonly float _value;
            public FixedRng(float value) => _value = value;

            public uint NextUInt() => 0u;
            public float NextFloat() => _value;
            public int NextInt(int maxExclusive) => 0;
            public int Range(int minInclusive, int maxExclusive) => minInclusive;
            public float Range(float min, float max) => min;
            public bool Chance(float probability) => _value < probability;
            public void Shuffle<T>(IList<T> list) { }
            public IRngService GetStream(RngStream stream, int? salt = null) => this;
        }

        private readonly List<GameObject> _objects = new List<GameObject>();
        private readonly List<ScriptableObject> _assets = new List<ScriptableObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _objects)
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }

            foreach (ScriptableObject asset in _assets)
            {
                if (asset != null) UnityEngine.Object.DestroyImmediate(asset);
            }

            _objects.Clear();
            _assets.Clear();
            SecurityRuntime.SetRngForTests(null);
        }

        // в”Ђв”Ђ Helpers в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private static RoomInstance MakeRoom(string id, bool homeStable = false, bool homeAtk = false)
        {
            var room = new RoomInstance
            {
                id = id,
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                borderOffset = 0,
                homeStable = homeStable,
                homeAtk = homeAtk,
            };
            room.InitializeTiles();
            return room;
        }

        private static ObjectInstance AddObject(
            RoomInstance room, string objectId, Vector2 position, params (string key, string value)[] attributes)
        {
            var list = new List<MapObjectAttributeData>();
            if (attributes != null)
            {
                for (int i = 0; i < attributes.Length; i++)
                {
                    list.Add(new MapObjectAttributeData { key = attributes[i].key, value = attributes[i].value });
                }
            }

            var obj = new ObjectInstance
            {
                objectId = objectId,
                objectType = "box",
                definitionId = objectId,
                position = position,
                attributes = list,
                runtimeState = new MapObjectRuntimeStateData(),
            };
            room.AddObject(obj);
            return obj;
        }

        private static ObjectInstance AddRobocell(RoomInstance room, Vector2 position, bool opened = false)
        {
            ObjectInstance cell = AddObject(room, "robocell", position, ("allact", "robocell"));
            cell.runtimeState.isOpen = opened;
            return cell;
        }

        private static void PrepareSecurityState(
            ObjectInstance obj,
            int lockValue,
            SecurityLockTip lockTip,
            float lockAtt = -100f,
            float lockHp = 10f,
            int mine = 0,
            int mineTip = 3)
        {
            obj.EnsureStructuredData();
            obj.runtimeState.hasSecurityState = true;
            obj.runtimeState.securityLock = lockValue;
            obj.runtimeState.securitySaveLock = lockValue;
            obj.runtimeState.securityLockLevel = 0;
            obj.runtimeState.securityLockTip = (int)lockTip;
            obj.runtimeState.securityLockHp = lockHp;
            obj.runtimeState.securityLockAtt = lockAtt;
            obj.runtimeState.securityMine = mine;
            obj.runtimeState.securityMineTip = mineTip;
            obj.runtimeState.securityTrapDamage = 0f;
            obj.runtimeState.securityHackable = false;
            obj.runtimeState.securityAllDif = lockValue;
        }

        private static MapObjectScriptActionData ScriptAction(string act) =>
            new MapObjectScriptActionData
            {
                act = act,
                val = string.Empty,
                t = "0",
                n = "-1",
                opt1 = "0",
                opt2 = "0",
                targ = string.Empty,
            };

        // в”Ђв”Ђ The spawn network в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ActivateRoom_SpawnsOneRobobrainPerArmedRobocell_AndSpendsIt()
        {
            RoomInstance room = MakeRoom("robocell_activate");
            ObjectInstance a = AddRobocell(room, new Vector2(200f, 120f));
            ObjectInstance b = AddRobocell(room, new Vector2(400f, 120f));
            // A non-robocell interactive box must not spawn anything.
            AddObject(room, "door1", new Vector2(300f, 120f), ("allact", "open"));

            int spawned = RobocellNetwork.ActivateRoom(room);

            Assert.That(spawned, Is.EqualTo(2), "AS3 Location.robocellActivate walks every armed robocell");
            Assert.That(room.units.Count, Is.EqualTo(2));
            Assert.That(room.units[0].unitId, Is.EqualTo("robobrain"),
                "Interact.genRobot creates \"robot\", which UnitVariantResolver maps to UnitRobobrain.");
            Assert.That(room.units[1].unitId, Is.EqualTo("robobrain"));
            Assert.That(room.units[0].position, Is.EqualTo(a.position),
                "Location.createUnit(..., param4 = true) uses the cell's pixel position verbatim.");
            Assert.That(room.units[1].position, Is.EqualTo(b.position));
            Assert.That(a.runtimeState.isOpen, Is.True, "genRobot clears the cell's allact / spends it.");
            Assert.That(b.runtimeState.isOpen, Is.True);
            Assert.That(a.runtimeState.savedOpen, Is.True, "the spent flag is durable across a save.");
            Assert.That(b.runtimeState.savedOpen, Is.True);

            Assert.That(RobocellNetwork.ActivateRoom(room), Is.Zero,
                "a second activation must not re-trigger an already-spent robocell");
            Assert.That(room.units.Count, Is.EqualTo(2));
        }

        [Test]
        public void ActivateRoom_SkipsDisabledDestroyedAndExplodedRobocells()
        {
            RoomInstance room = MakeRoom("robocell_skips");
            ObjectInstance disabled = AddRobocell(room, new Vector2(50f, 50f), opened: true);
            ObjectInstance destroyed = AddRobocell(room, new Vector2(100f, 50f));
            ObjectInstance exploded = AddRobocell(room, new Vector2(150f, 50f));
            ObjectInstance armed = AddRobocell(room, new Vector2(200f, 50f));

            destroyed.runtimeState.isDestroyed = true;
            exploded.runtimeState.isExploded = true;

            int spawned = RobocellNetwork.ActivateRoom(room);

            Assert.That(spawned, Is.EqualTo(1), "only the still-armed cell may spawn");
            Assert.That(room.units.Count, Is.EqualTo(1));
            Assert.That(room.units[0].position, Is.EqualTo(armed.position));
            Assert.That(armed.runtimeState.isOpen, Is.True);
            Assert.That(disabled.runtimeState.isOpen, Is.True, "precondition: the disabled cell stays spent");
            Assert.That(destroyed.runtimeState.isOpen, Is.False, "a destroyed cell is never marked open");
            Assert.That(RobocellNetwork.IsArmedRobocell(disabled), Is.False);
            Assert.That(RobocellNetwork.IsArmedRobocell(destroyed), Is.False);
            Assert.That(RobocellNetwork.IsArmedRobocell(exploded), Is.False);
        }

        [Test]
        public void RobocellOff_WritesTheFlagRobocellActivateChecks()
        {
            RoomInstance room = MakeRoom("robocell_off");
            ObjectInstance cell = AddRobocell(room, new Vector2(100f, 100f));

            Assert.That(RobocellNetwork.IsArmedRobocell(cell), Is.True, "precondition: armed");

            // The exact write TerminalActions' `robocell` (robocellOff) branch performs through
            // DoorPropPresenter's SetOpen host (DoorPropPresenter.cs:411-424).
            cell.runtimeState.isOpen = true;

            Assert.That(RobocellNetwork.IsArmedRobocell(cell), Is.False,
                "a player-disabled robocell (isOpen) must not spawn when robocellActivate runs");
            Assert.That(RobocellNetwork.ActivateRoom(room), Is.Zero);
            Assert.That(room.units, Is.Empty);
        }

        [Test]
        public void RobotBrain_Budilo_ActivatesTheRobocellsInItsRoom()
        {
            RoomInstance room = MakeRoom("robocell_budilo");
            ObjectInstance cell = AddRobocell(room, new Vector2(250f, 140f));
            RobotController controller = CreateRobotController(room);

            InvokePrivate(controller.GetComponent<RobotBrain>(), "Budilo", 500f);

            Assert.That(room.units.Count, Is.EqualTo(1),
                "AS3 UnitAIRobot.budilo calls loc.robocellActivate() after the shout");
            Assert.That(room.units[0].unitId, Is.EqualTo("robobrain"));
            Assert.That(cell.runtimeState.isOpen, Is.True);
        }

        [Test]
        public void SecurityRuntime_SeizedRobocellLock_FiresRobocellFail()
        {
            RoomInstance room = MakeRoom("robocell_lockfail");
            ObjectInstance cell = AddRobocell(room, new Vector2(160f, 100f));
            // A terminal lock with one attempt left: the next failed hack seizes it and runs
            // Interact.robocellFail (Interact.as:1131-1140, :1467-1470).
            PrepareSecurityState(cell, lockValue: 2, lockTip: SecurityLockTip.Terminal, lockAtt: 1f);
            SecurityRuntime.SetRngForTests(new FixedRng(0.1f));

            SecurityGateOutcome outcome = SecurityRuntime.TryWork(null, cell, room, out SecurityAttemptResult result);

            Assert.That(result.Kind, Is.EqualTo(SecurityAttemptKind.LockedOut));
            Assert.That(outcome, Is.EqualTo(SecurityGateOutcome.Handled));
            Assert.That(room.units.Count, Is.EqualTo(1), "fiascoUnlock = robocellFail activates the room's cells");
            Assert.That(room.units[0].unitId, Is.EqualTo("robobrain"));
            Assert.That(cell.runtimeState.isOpen, Is.True);
        }

        [Test]
        public void SecurityRuntime_SignalTrapFailure_RaisesAlarmAndActivatesRobocells()
        {
            RoomInstance room = MakeRoom("robocell_signalfail");
            ObjectInstance cell = AddRobocell(room, new Vector2(160f, 100f));
            // A non-alarm object with a signal trap (minetip 6): Interact.alarm() -> signal() +
            // robocellActivate() (Interact.as:1440-1450).
            ObjectInstance signalTrap = AddObject(room, "term3", new Vector2(80f, 100f));
            PrepareSecurityState(signalTrap, lockValue: 0, lockTip: SecurityLockTip.Pick, mine: 1, mineTip: 6);
            SecurityRuntime.SetRngForTests(new FixedRng(0.1f));

            SecurityRuntime.TryWork(null, signalTrap, room, out SecurityAttemptResult result);

            Assert.That(result.Kind, Is.EqualTo(SecurityAttemptKind.Jammed));
            Assert.That(SecurityRuntime.GetAlarm(room).IsActive, Is.True, "Interact.alarm also calls loc.signal()");
            Assert.That(room.units.Count, Is.EqualTo(1), "Interact.alarm calls loc.robocellActivate()");
            Assert.That(room.units[0].unitId, Is.EqualTo("robobrain"));
            Assert.That(cell.runtimeState.isOpen, Is.True);
        }

        [Test]
        public void SecurityRuntime_AlarmPanelSignalFailure_RaisesAlarmButDoesNotActivateRobocells()
        {
            RoomInstance room = MakeRoom("robocell_alarmpanel");
            ObjectInstance cell = AddRobocell(room, new Vector2(160f, 100f));
            // The alarm panel overrides fiascoRemine to alarm2() (Interact.as:577-580), which only
            // signals and deliberately does not touch the robocells (:1452-1465).
            ObjectInstance panel = AddObject(room, "alarm", new Vector2(80f, 100f), ("allact", "alarm"));
            PrepareSecurityState(panel, lockValue: 0, lockTip: SecurityLockTip.Pick, mine: 1, mineTip: 6);
            SecurityRuntime.SetRngForTests(new FixedRng(0.1f));

            SecurityRuntime.TryWork(null, panel, room, out SecurityAttemptResult result);

            Assert.That(result.Kind, Is.EqualTo(SecurityAttemptKind.Jammed));
            Assert.That(SecurityRuntime.GetAlarm(room).IsActive, Is.True);
            Assert.That(room.units, Is.Empty, "alarm2 signals only вЂ” robocells stay asleep");
            Assert.That(cell.runtimeState.isOpen, Is.False);
        }

        [Test]
        public void ScriptRobots_IsHandled_AndActivatesTheRoomsRobocells()
        {
            Assert.That(ScriptVocabulary.IsHandled("robots"), Is.True);
            Assert.That(ScriptVocabulary.IsReported("robots"), Is.False,
                "the server's `robots` verb executes now; it must not still be in ReportedCommands");

            RoomInstance room = MakeRoom("robocell_script");
            ObjectInstance cell = AddRobocell(room, new Vector2(220f, 90f));
            var reported = new List<string>();
            var runner = new ScriptRunner(report: reported.Add);
            var script = new MapObjectScriptData { actions = new List<MapObjectScriptActionData> { ScriptAction("robots") } };

            runner.Run(room, script);

            Assert.That(reported, Is.Empty, "a handled command must not report itself as unported");
            Assert.That(room.units.Count, Is.EqualTo(1),
                "Script.as:502-505 calls World.w.loc.robocellActivate()");
            Assert.That(room.units[0].unitId, Is.EqualTo("robobrain"));
            Assert.That(cell.runtimeState.isOpen, Is.True);
        }

        // в”Ђв”Ђ homeStable / homeAtk location rules в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void HomeStable_ForcesPlayerFaction_OnSpawnedUnits()
        {
            RoomInstance home = MakeRoom("home_stable", homeStable: true);
            UnitInstance robotInHome = RoomPopulator.SpawnRobocellRobot(home, new Vector2(100f, 100f));

            Assert.That(robotInHome, Is.Not.Null);
            Assert.That(robotInHome.unitId, Is.EqualTo("robobrain"));
            Assert.That(robotInHome.fraction, Is.EqualTo(FactionType.Player),
                "Location.as:1224-1228 forces every unit spawned in homeStable to F_PLAYER");
            Assert.That(robotInHome.reprogrammed, Is.False,
                "homeStable changes faction only; it does not reprog the unit");

            RoomInstance normal = MakeRoom("not_home");
            UnitInstance robotInNormal = RoomPopulator.SpawnRobocellRobot(normal, new Vector2(100f, 100f));
            Assert.That(robotInNormal, Is.Not.Null);
            Assert.That(robotInNormal.unitId, Is.EqualTo("robobrain"));
            Assert.That(robotInNormal.fraction, Is.Null,
                "outside a home land the placement stays silent and the definition's Robot faction applies");
        }

        [Test]
        public void HomeAtk_AppliesHackTwoToTurretsOnly()
        {
            RoomInstance atk = MakeRoom("home_atk", homeAtk: true);

            UnitInstance turret = RoomPopulator.SpawnWaveUnit(atk, "turret", new Vector2(200f, 100f));
            Assert.That(turret, Is.Not.Null);
            Assert.That(turret.unitId, Does.StartWith("turret"), "the requested turret resolves to a turretN variant");
            // `waveSpawn` (`Location.as:3016-3020`) sets `_loc5_.fraction = 1` AFTER createUnit applies
            // hack(2), so a wave turret ends as F_MONSTER with reprog still set.
            Assert.That(turret.fraction, Is.EqualTo(FactionType.Monster),
                "Location.as:3020 — waveSpawn overwrites fraction = 1 after hack(2)");
            Assert.That(turret.reprogrammed, Is.True, "hack(2) also sets reprog = true (UnitTurret.as:409)");

            UnitInstance robot = RoomPopulator.SpawnWaveUnit(atk, "robot", new Vector2(300f, 100f));
            Assert.That(robot, Is.Not.Null);
            Assert.That(robot.unitId, Is.EqualTo("robobrain"));
            Assert.That(robot.fraction, Is.EqualTo(FactionType.Monster),
                "waveSpawn sets fraction = 1 for every wave body (Location.as:3020)");
            Assert.That(robot.reprogrammed, Is.False);

            RoomInstance control = MakeRoom("not_atk");
            UnitInstance controlTurret = RoomPopulator.SpawnWaveUnit(control, "turret", new Vector2(200f, 100f));
            Assert.That(controlTurret, Is.Not.Null);
            Assert.That(controlTurret.fraction, Is.EqualTo(FactionType.Monster),
                "waveSpawn sets fraction = 1 regardless of homeAtk");
            Assert.That(controlTurret.reprogrammed, Is.False);
        }

        [Test]
        public void HomeStableAndHomeAtk_RoundTripThroughRoomStateSnapshot()
        {
            RoomInstance room = MakeRoom("home_snapshot", homeStable: true, homeAtk: true);
            RoomStateSnapshot snapshot = RoomStateSnapshot.CreateFromRoom(room);
            Assert.That(snapshot, Is.Not.Null);

            var restored = new RoomInstance { width = WorldConstants.ROOM_WIDTH, height = WorldConstants.ROOM_HEIGHT };
            restored.InitializeTiles();
            snapshot.RestoreToRoom(restored);

            Assert.That(restored.homeStable, Is.True);
            Assert.That(restored.homeAtk, Is.True);
        }

        // в”Ђв”Ђ Explicit reprog flag and target scanning в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void UnitController_ApplyPlacement_CarriesTheReprogrammedFlag()
        {
            var definition = MakeUnitDefinition("turret0", FactionType.Robot);
            var go = new GameObject("Turret_Flag");
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));

            Assert.That(controller.IsReprogrammed, Is.False, "precondition");

            controller.ApplyPlacement(new UnitInstance
            {
                unitId = "turret0",
                fraction = FactionType.Player,
                reprogrammed = true,
                facingDirection = 1,
            });

            Assert.That(controller.IsReprogrammed, Is.True);
            Assert.That(controller.Faction, Is.EqualTo(FactionType.Player));
        }

        [Test]
        public void TrapController_Hack_MarksReprogrammedForModesOneAndTwo_NotZero()
        {
            TurretController viaZero = CreateTurretController("turret0");
            Assert.That(viaZero.IsReprogrammed, Is.False, "precondition: an authored turret is not reprog");
            viaZero.Hack(0);
            Assert.That(viaZero.IsReprogrammed, Is.False, "hack(0) sleeps the mount; it does not set reprog");
            Assert.That(viaZero.Brain.Disabled, Is.True);

            TurretController viaOne = CreateTurretController("turret0");
            viaOne.Hack(1);
            Assert.That(viaOne.IsReprogrammed, Is.True, "hack(1) sets reprog (UnitTurret.as:396)");
            Assert.That(viaOne.Faction, Is.EqualTo(FactionType.Player));

            TurretController viaTwo = CreateTurretController("turret0");
            viaTwo.Hack(2);
            Assert.That(viaTwo.IsReprogrammed, Is.True, "hack(2) sets reprog (UnitTurret.as:409)");
            Assert.That(viaTwo.Faction, Is.EqualTo(FactionType.Player));
            Assert.That(viaTwo.Brain.Disabled, Is.False);
        }

        [Test]
        public void ReprogrammedTurret_ScansRoomButSkipsNonLiving_AndCampTurretStaysCalm()
        {
            var registry = new UnitViewRegistry();
            TurretController turret = CreateTurretController("turret0");
            turret.AttachViewRegistries(registry, null);

            UnitController raider = CreateUnitController("raider", FactionType.Raider);
            raider.AttachViewRegistries(registry, null);

            UnitController transmitter = CreateUnitController("transmitter", FactionType.Raider, nonLiving: true);
            transmitter.AttachViewRegistries(registry, null);
            Assert.That(transmitter.IsNonLiving, Is.True, "precondition: transmitter is a doop/non-living unit");

            // An authored `fraction="100"` camp turret вЂ” Player faction but never hacked.
            turret.SetRuntimeFaction(FactionType.Player);
            Assert.That(turret.IsReprogrammed, Is.False, "authored fraction alone does not set reprog");

            InvokeRefreshTargetCandidates(turret.Brain);
            Assert.That(turret.Brain.TargetCandidates, Is.Empty,
                "non-reprogrammed camp placements behave calmly вЂ” they do not proactively scan the room");

            turret.Hack(2);
            Assert.That(turret.IsReprogrammed, Is.True);

            InvokeRefreshTargetCandidates(turret.Brain);
            CollectionAssert.Contains(turret.Brain.TargetCandidates, raider,
                "a reprogrammed turret scans every non-same-faction unit (UnitTurret.as:547-557)");
            CollectionAssert.DoesNotContain(turret.Brain.TargetCandidates, transmitter,
                "UnitTurret.as:549 skips doop/IsNonLiving targets such as a transmitter");
            Assert.That(turret.Brain.TargetCandidates.Count, Is.EqualTo(1));

            Assert.That(EnemyBrain.ShouldAdmitTargetCandidate(
                    FactionType.Raider, FactionType.Player,
                    candidateIsPlayer: false, scansAllRoomUnits: true, candidateIsNonLiving: true),
                Is.False, "the pure admission rule carries the same doop refusal");
        }

        // в”Ђв”Ђ Fixture builders в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private UnitDefinition MakeUnitDefinition(
            string id, FactionType faction, bool mechanical = false, bool nonLiving = false)
        {
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = id;
            def.fraction = faction;
            def.health = 100;
            def.width = 0.55f;
            def.height = 0.7f;
            def.moveSpeed = 2f;
            def.runMultiplier = 2f;
            def.ear = 1f;
            def.isMechanical = mechanical;
            def.isNonLiving = nonLiving;
            def.weapons = Array.Empty<WeaponChance>();
            _assets.Add(def);
            return def;
        }

        private RobotController CreateRobotController(RoomInstance room)
        {
            UnitDefinition definition = MakeUnitDefinition("robobrain", FactionType.Robot, mechanical: true);
            var go = new GameObject("BudiloRobot");
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<RobotController>();
            var brain = go.GetComponent<RobotBrain>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));
            brain.Initialize(null, null);
            controller.SetTileQuery(new UnifiedTileQueryService(room));
            return controller;
        }

        private TurretController CreateTurretController(string id)
        {
            UnitDefinition definition = MakeUnitDefinition(id, FactionType.Robot);
            var go = new GameObject("Turret_" + id);
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<TurretController>();
            var brain = go.GetComponent<TrapBrain>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));
            brain.Initialize(null, null);
            Assert.That(controller.Brain, Is.Not.Null, "fixture precondition: the turret owns its TrapBrain");
            return controller;
        }

        private UnitController CreateUnitController(string id, FactionType faction, bool nonLiving = false)
        {
            UnitDefinition definition = MakeUnitDefinition(id, faction, nonLiving: nonLiving);
            var go = new GameObject("Candidate_" + id);
            _objects.Add(go);
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            var controller = go.AddComponent<UnitController>();
            controller.Initialize(definition, new UnitStats(definition.health, 0f));
            return controller;
        }

        private static void InvokePrivate(object target, string methodName, params object[] args)
        {
            MethodInfo method = target.GetType().GetMethod(
                methodName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"{target.GetType().Name}.{methodName} was renamed");
            method.Invoke(target, args);
        }

        private static void InvokeRefreshTargetCandidates(EnemyBrain brain)
        {
            MethodInfo method = typeof(EnemyBrain).GetMethod(
                "RefreshTargetCandidates", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, "EnemyBrain.RefreshTargetCandidates was renamed");
            method.Invoke(brain, new object[] { -1 });
        }
    }
}
