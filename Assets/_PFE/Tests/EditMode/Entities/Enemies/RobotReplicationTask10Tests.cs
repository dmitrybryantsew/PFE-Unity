using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// ROBOT-10 — the multiplayer/FishNet replication side of the Robot Faction.
    ///
    /// <para>The offline suite proves the wire: every robot field survives serialize → deserialize and
    /// moves the state hash, the per-object robocell open flag is admitted by the receiver, and the
    /// host-only robocell gate refuses a client activation. The EditMode fixtures then drive the
    /// client mirror path directly (<c>UnitController.ApplyMirroredState</c>) and assert the trap,
    /// small-robot and Boss Ultra brains adopt hidden/shutter, disabled, reprogrammed, detached,
    /// barrel/lamp, phase-two gatling, shield pool, scalar state and turret mount from the host
    /// record without running the host's AI.</para>
    /// </summary>
    [TestFixture]
    public class RobotReplicationTask10Tests
    {
        readonly List<UnityEngine.Object> _tracked = new List<UnityEngine.Object>();

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();
            EnemyActivity.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                if (_tracked[i] != null) UnityEngine.Object.DestroyImmediate(_tracked[i]);
            }
            _tracked.Clear();

            SimAuthorityContext.Reset();
            EnemyActivity.Reset();
            GlobalDifficulty.ResetForTests();
        }

        // ── Codec / state round-trip ─────────────────────────────────────────────────────────────

        private static SimUnitState FullRobotState()
        {
            return new SimUnitState
            {
                EntityHash = 0xAAAA000000000042UL,
                Generation = 2,
                LifecycleSequence = 3,
                ControllerSlot = -1,
                DefinitionId = 7,
                Px = 120.5f, Py = 40.25f, FacingDirection = -1,
                Health = 87.5f, MaxHealth = 100f, HasRuntimeHealth = true,
                Faction = 100,
                RobotFlags = SimUnitState.RobotFlagStamped
                    | SimUnitState.RobotFlagReprogrammed
                    | SimUnitState.RobotFlagDetached
                    | SimUnitState.RobotFlagBossPhaseTwo
                    | SimUnitState.RobotFlagDroneAggressive
                    | SimUnitState.RobotFlagSpriteBotHostile
                    | SimUnitState.RobotFlagRollerAggro,
                RobotAux = SimUnitState.RobotAuxHiddenMask
                    | SimUnitState.RobotAuxMega
                    | SimUnitState.RobotAuxMspFixed
                    | SimUnitState.RobotAuxMspAwake
                    | SimUnitState.RobotAuxTransmitterFixed,
                RobotState = 4,
                RobotAngle = SimUnitState.EncodeRobotAngleDegrees(45f),
                RobotLamp = 2,
                RobotEvents = SimUnitState.RobotEventTeleport
                    | SimUnitState.RobotEventHit
                    | SimUnitState.RobotEventMuzzle
                    | SimUnitState.RobotEventTransmitterPulse
                    | SimUnitState.RobotEventBossBurst
                    | SimUnitState.RobotEventTelegraph
                    | SimUnitState.RobotEventVortexCut,
                RobotTransmitter = 200,
                RobotShieldHp = 1234.5f,
            };
        }

        private static SimSnapshot SnapshotWith(in SimUnitState unit, byte enemyActivityCode = 0,
            params SimObjectState[] opened)
        {
            return new SimSnapshot
            {
                ProtocolVersion = SimSnapshotSerializer.CurrentProtocolVersion,
                TickIndex = 12,
                SnapshotSequence = 1,
                WorldRevision = 7,
                BaselineHash = 0UL,
                EnemyActivityCode = enemyActivityCode,
                Rooms = new[]
                {
                    new SimRoomDelta
                    {
                        RoomHash = 0x1111222233334444UL,
                        LifecycleSequence = 1,
                        Units = new[] { unit },
                        Motors = Array.Empty<SimMotorState>(),
                        Projectiles = Array.Empty<SimProjectileState>(),
                        DroppedItems = Array.Empty<SimDroppedItem>(),
                        RemovedEntityHashes = Array.Empty<ulong>(),
                        LootedObjects = opened,
                        DoorStates = Array.Empty<SimDoorState>(),
                    },
                },
                TileMutations = Array.Empty<SimTileMutation>(),
            };
        }

        [Test]
        public void RobotBlock_RoundTripsExactly_AndIsSeenByTheStateHash()
        {
            SimUnitState source = FullRobotState();
            SimSnapshot snapshot = SnapshotWith(in source, enemyActivityCode: 4);

            SimSnapshot restored = SimSnapshotSerializer.Deserialize(
                SimSnapshotSerializer.Serialize(in snapshot));
            SimUnitState actual = restored.Rooms[0].Units[0];

            Assert.AreEqual(source.RobotFlags, actual.RobotFlags);
            Assert.AreEqual(source.RobotAux, actual.RobotAux);
            Assert.AreEqual(source.RobotState, actual.RobotState);
            Assert.AreEqual(source.RobotAngle, actual.RobotAngle);
            Assert.AreEqual(source.RobotLamp, actual.RobotLamp);
            Assert.AreEqual(source.RobotEvents, actual.RobotEvents);
            Assert.AreEqual(source.RobotTransmitter, actual.RobotTransmitter);
            Assert.AreEqual(source.RobotShieldHp, actual.RobotShieldHp);
            Assert.AreEqual(4, restored.EnemyActivityCode);
            Assert.AreEqual(snapshot.ComputeStateHash(), restored.ComputeStateHash(),
                "A lossless round-trip must keep the deterministic state hash identical.");

            var probes = new (string Name, Action<SimSnapshot[]> Mutate)[]
            {
                ("RobotFlags", b => b[0].Rooms[0].Units[0].RobotFlags ^= SimUnitState.RobotFlagDroneAggressive),
                ("RobotAux", b => b[0].Rooms[0].Units[0].RobotAux ^= SimUnitState.RobotAuxMega),
                ("RobotState", b => b[0].Rooms[0].Units[0].RobotState++),
                ("RobotAngle", b => b[0].Rooms[0].Units[0].RobotAngle += 64),
                ("RobotLamp", b => b[0].Rooms[0].Units[0].RobotLamp++),
                ("RobotEvents", b => b[0].Rooms[0].Units[0].RobotEvents ^= SimUnitState.RobotEventTelegraph),
                ("RobotTransmitter", b => b[0].Rooms[0].Units[0].RobotTransmitter--),
                ("RobotShieldHp", b => b[0].Rooms[0].Units[0].RobotShieldHp += 1f),
                ("EnemyActivityCode", b => b[0].EnemyActivityCode = 3),
            };

            foreach ((string name, Action<SimSnapshot[]> mutate) in probes)
            {
                SimSnapshot fresh = SnapshotWith(in source, enemyActivityCode: 4);
                ulong baseline = fresh.ComputeStateHash();
                SimSnapshot[] box = { fresh };
                mutate(box);
                fresh = box[0];
                Assert.AreNotEqual(baseline, fresh.ComputeStateHash(),
                    "SimSnapshot." + name + " is not mixed into ComputeStateHash.");
            }
        }

        [Test]
        public void RobotHelpers_EncodeAnglesAndUnitBytesWithinWireBounds()
        {
            Assert.AreEqual((short)0, SimUnitState.EncodeRobotAngleDegrees(0f));
            Assert.AreEqual(45f, SimUnitState.DecodeRobotAngleDegrees(
                SimUnitState.EncodeRobotAngleDegrees(45f)), 1.0 / 128.0 + 1e-5f);
            Assert.AreEqual(-179.5f, SimUnitState.DecodeRobotAngleDegrees(
                SimUnitState.EncodeRobotAngleDegrees(-179.5f)), 1.0 / 128.0 + 1e-5f);

            Assert.AreEqual(0, SimUnitState.EncodeUnitByte(0f));
            Assert.AreEqual(0, SimUnitState.EncodeUnitByte(-1f));
            Assert.AreEqual(255, SimUnitState.EncodeUnitByte(1f));
            Assert.AreEqual(255, SimUnitState.EncodeUnitByte(4f));
            Assert.AreEqual(0.5f, SimUnitState.DecodeUnitByte(
                SimUnitState.EncodeUnitByte(0.5f)), 1f / 255f + 1e-5f);
        }

        [Test]
        public void SimObjectState_IsOpen_RoundTripsAsARobocellRecord()
        {
            var source = new SimObjectState { ObjectIndex = 5, LootState = 0, IsOpen = true };
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                source.WriteTo(writer);
            }
            stream.Position = 0;
            SimObjectState restored;
            using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                restored = SimObjectState.ReadFrom(reader);
            }

            Assert.IsTrue(restored.IsOpen);
            Assert.AreEqual(0, restored.LootState);
            Assert.AreEqual(source, restored);

            var receiver = new SimSnapshotReceiver();
            SimSnapshot snapshot = SnapshotWith(default, enemyActivityCode: 0, source);
            SimSnapshotReceipt receipt = receiver.Accept(snapshot);
            Assert.IsTrue(receipt.Applied, "Refused: " + receipt.RejectReason);
            Assert.IsTrue(receiver.TryGetOpenedObject(snapshot.Rooms[0].RoomHash, 5, out SimObjectState stored));
            Assert.IsTrue(stored.IsOpen, "The receiver dropped the robocell open flag.");

            // Existing contract preserved: an all-zero record is still corrupt.
            var corrupt = new SimObjectState { ObjectIndex = 6, LootState = 0, IsOpen = false };
            var corruptReceiver = new SimSnapshotReceiver();
            SimSnapshotReceipt refused = corruptReceiver.Accept(
                SnapshotWith(default, enemyActivityCode: 0, corrupt));
            Assert.IsFalse(refused.Applied);
            Assert.AreEqual(SimSnapshotRejectReason.CorruptObjectState, refused.RejectReason);
        }

        // ── Host-authority guards ───────────────────────────────────────────────────────────────

        private static RoomInstance MakeRoom(string id)
        {
            var room = new RoomInstance
            {
                id = id,
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                borderOffset = 0,
            };
            room.InitializeTiles();
            return room;
        }

        private static ObjectInstance AddRobocell(RoomInstance room, Vector2 position)
        {
            var obj = new ObjectInstance
            {
                objectId = "robocell",
                objectType = "box",
                definitionId = "robocell",
                position = position,
                attributes = new List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "allact", value = "robocell" },
                },
                runtimeState = new MapObjectRuntimeStateData(),
            };
            room.AddObject(obj);
            return obj;
        }

        [Test]
        public void Robocell_ActivatesOnlyOnHost_ClientDoesNotSpawnOrSpend()
        {
            RoomInstance room = MakeRoom("robocell_client_guard");
            ObjectInstance cell = AddRobocell(room, new Vector2(160f, 100f));

            SimAuthorityContext.SetPeerRole(SimPeerRole.Client);
            Assert.AreEqual(0, RobocellNetwork.ActivateRoom(room),
                "A client must never run robocellActivate; the host spawns and replicates the unit.");
            Assert.IsEmpty(room.units);
            Assert.IsFalse(cell.runtimeState.isOpen, "The client must not spend the cell locally.");
            Assert.IsNull(RobocellNetwork.GenRobot(room, cell), "genRobot is host-only too.");

            SimAuthorityContext.SetPeerRole(SimPeerRole.Host);
            Assert.AreEqual(1, RobocellNetwork.ActivateRoom(room),
                "The host activation is the single spawn path.");
            Assert.AreEqual(1, room.units.Count);
            Assert.IsTrue(cell.runtimeState.isOpen,
                "The host spends the cell so the replicator projects IsOpen=true.");
            Assert.AreEqual(room.units[0].entityId,
                PFE.Core.Ids.EntityId.CreateForRoomSpawn(room.id, "robocell_robot", 0).ToString(),
                "A host-only robocell spawn now carries a deterministic room-spawn id.");
        }

        // ── Client mirror: trap / turret ─────────────────────────────────────────────────────────

        T Track<T>(T value) where T : UnityEngine.Object
        {
            _tracked.Add(value);
            return value;
        }

        GameObject CreateBody(string name)
        {
            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            go.AddComponent<BoxCollider2D>();
            return go;
        }

        UnitDefinition MakeDefinition(string id, int health = 100, float width = 0.9f,
            float height = 0.9f)
        {
            var def = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            def.id = id;
            def.health = health;
            def.damage = 10;
            def.width = width;
            def.height = height;
            def.moveSpeed = 3f;
            def.acceleration = 2f;
            def.weaponKrep = 1;
            def.leavesCorpse = true;
            def.fraction = FactionType.Robot;
            def.isMechanical = true;
            return def;
        }

        private static SimUnitState MirrorState(ulong hash)
        {
            SimUnitState state = SimUnitState.Default;
            state.EntityHash = hash;
            state.DefinitionId = 1;
            state.HasRuntimeHealth = true;
            state.Health = 100f;
            state.MaxHealth = 100f;
            state.RobotFlags = SimUnitState.RobotFlagStamped;
            return state;
        }

        [Test]
        public void Mirror_Turret_AppliesShutterDisabledReprogrammedDetachedFactionAndLamp()
        {
            GameObject go = CreateBody("Turret");
            var controller = go.AddComponent<TurretController>();
            UnitDefinition def = MakeDefinition("turret0", health: 120);
            controller.Initialize(def, new UnitStats(def.health, 100f));
            controller.SetRuntimeFaction(FactionType.Raider);
            controller.ApplyPlacement(new UnitInstance
            {
                unitId = "turret0",
                facingDirection = 1,
                attributes = new List<MapObjectAttributeData>(),
            });
            TrapBrain brain = go.GetComponent<TrapBrain>();
            Assert.That(brain, Is.Not.Null, "precondition: TurretController installs TrapBrain");

            SimUnitState state = MirrorState(0xBEEF000000000001UL);
            state.Health = 47f;
            state.MaxHealth = 120f;
            state.RobotShieldHp = 300f;
            state.Faction = (int)FactionType.Player;
            state.RobotFlags |= SimUnitState.RobotFlagReprogrammed
                | SimUnitState.RobotFlagDetached
                | SimUnitState.RobotFlagDisabled;
            state.RobotAux = 1;                                  // hidden == 1 (shutter)
            state.RobotState = 3;                                // ladder Attacking
            state.RobotLamp = 3;
            state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(45f);

            using (SimAuthorityContext.EnterSnapshotApplication())
            {
                controller.ApplyMirroredState(in state);
            }

            Assert.IsTrue(brain.Disabled, "hack(0)'s sleep flag must reach the client trap brain.");
            Assert.IsTrue(controller.IsReprogrammed, "hack(1/2) reprogrammed flag must replicate.");
            Assert.IsTrue(controller.IsDetached, "otryv() must clear the mount's fixed state on clients.");
            Assert.AreEqual(FactionType.Player, controller.Faction, "Faction flip must replicate.");
            Assert.AreEqual(1, brain.TurretHidden, "hidden/shutter state must replicate.");
            Assert.AreEqual(3, brain.LampStateIndex, "The state lamp follows the replicated ladder.");
            Assert.AreEqual(47f, controller.CurrentHealth, 1e-4f);
            Assert.AreEqual(120f, controller.MaxHealth, 1e-4f);
            Assert.AreEqual(300f, controller.ShieldHp, 1e-4f, "Shield pool reaches UnitStats.ShitHp.");
        }

        // ── Client mirror: small robots ─────────────────────────────────────────────────────────

        [Test]
        public void Mirror_SpriteBotHostile_RollerFrame_VortexState_AndMspMountReplicate()
        {
            // SpriteBot hostile frame 2.
            GameObject spriteGo = CreateBody("SpriteBot");
            var sprite = spriteGo.AddComponent<RobotController>();
            UnitDefinition spriteDef = MakeDefinition("spritebot");
            sprite.Initialize(spriteDef, new UnitStats(spriteDef.health, 100f));
            RobotBrain spriteBrain = spriteGo.GetComponent<RobotBrain>();
            SimUnitState spriteState = MirrorState(0xBEEF000000000002UL);
            spriteState.RobotFlags |= SimUnitState.RobotFlagSpriteBotHostile;
            spriteState.RobotState = 1;
            using (SimAuthorityContext.EnterSnapshotApplication()) sprite.ApplyMirroredState(in spriteState);
            Assert.IsTrue(spriteBrain.SpriteBotHostile, "zlo()/hostile frame 2 must replicate.");

            // Roller frame 2 + roll rotation.
            GameObject rollerGo = CreateBody("Roller");
            var roller = rollerGo.AddComponent<RobotController>();
            UnitDefinition rollerDef = MakeDefinition("roller2");
            roller.Initialize(rollerDef, new UnitStats(rollerDef.health, 100f));
            RobotBrain rollerBrain = rollerGo.GetComponent<RobotBrain>();
            SimUnitState rollerState = MirrorState(0xBEEF000000000003UL);
            rollerState.RobotFlags |= SimUnitState.RobotFlagRollerAggro;
            rollerState.RobotState = 2;
            rollerState.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(90f);
            using (SimAuthorityContext.EnterSnapshotApplication()) roller.ApplyMirroredState(in rollerState);
            Assert.AreEqual(2, rollerBrain.RollerVisualFrame, "Aggro frame 2 must replicate.");
            Assert.AreEqual(1, rollerBrain.FamilyState, "Aggro family state follows frame 2.");

            // Vortex state + spin angle.
            GameObject vortexGo = CreateBody("Vortex");
            var vortex = vortexGo.AddComponent<RobotController>();
            UnitDefinition vortexDef = MakeDefinition("vortex");
            vortex.Initialize(vortexDef, new UnitStats(vortexDef.health, 100f));
            RobotBrain vortexBrain = vortexGo.GetComponent<RobotBrain>();
            SimUnitState vortexState = MirrorState(0xBEEF000000000004UL);
            vortexState.RobotState = 1;
            vortexState.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(120f);
            using (SimAuthorityContext.EnterSnapshotApplication()) vortex.ApplyMirroredState(in vortexState);
            Assert.AreEqual(1, vortexBrain.FamilyState, "Vortex steering state must replicate.");

            // Msp mounted orientation (cep) + wake state.
            GameObject mspGo = CreateBody("Msp");
            var msp = mspGo.AddComponent<RobotController>();
            UnitDefinition mspDef = MakeDefinition("msp");
            msp.Initialize(mspDef, new UnitStats(mspDef.health, 100f));
            RobotBrain mspBrain = mspGo.GetComponent<RobotBrain>();
            SimUnitState mspState = MirrorState(0xBEEF000000000005UL);
            mspState.RobotState = (byte)((2 << 4) | 3);   // side 2, state 3
            mspState.RobotAux = SimUnitState.RobotAuxMspFixed | SimUnitState.RobotAuxMspAwake;
            using (SimAuthorityContext.EnterSnapshotApplication()) msp.ApplyMirroredState(in mspState);
            Assert.AreEqual(2, mspBrain.MspMountSide, "Msp cep mount side must replicate.");
            Assert.AreEqual(3, mspBrain.MspState, "Msp wake state must replicate.");
            Assert.IsTrue(mspBrain.IsMountedFixed, "Msp fixed/mounted flag must replicate.");
            Assert.IsTrue(msp.IsFixed, "Controller IsFixed follows the replicated mount flag.");
        }

        [Test]
        public void Mirror_Dront_TakesTheMegaDronOnePointFiveScale()
        {
            GameObject go = CreateBody("Dront");
            var visual = Track(new GameObject("Visual"));
            visual.transform.SetParent(go.transform, false);
            SpriteRenderer renderer = visual.AddComponent<SpriteRenderer>();
            UnitAnimator animator = visual.AddComponent<UnitAnimator>();

            var controller = go.AddComponent<RobotController>();
            UnitDefinition def = MakeDefinition("dront", width: 1.2f, height: 1.2f);
            controller.Initialize(def, new UnitStats(def.health, 100f));
            controller.SetVisualRenderer(renderer);

            Assert.AreEqual(100, controller.VariantTr, "dront maps back to tr == 100.");
            controller.ApplyReplicatedVariantVisual();
            Assert.AreEqual(UnitVisualNaming.MegaDronVisualScale, animator.VisualScale.x, 1e-4f,
                "dront must draw at 1.5× on the client too (UnitDron.as:74).");
            Assert.AreEqual(UnitVisualNaming.MegaDronVisualScale, animator.VisualScale.y, 1e-4f);
        }

        [Test]
        public void Mirror_Drone_AppliesAggressiveFlagAndAiState()
        {
            GameObject go = CreateBody("Drone");
            var controller = go.AddComponent<RobotController>();
            UnitDefinition def = MakeDefinition("dron2");
            controller.Initialize(def, new UnitStats(def.health, 100f));
            RobotBrain brain = go.GetComponent<RobotBrain>();

            SimUnitState state = MirrorState(0xBEEF000000000006UL);
            state.RobotFlags |= SimUnitState.RobotFlagDroneAggressive;
            state.RobotState = 2;
            state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(30f);

            using (SimAuthorityContext.EnterSnapshotApplication()) controller.ApplyMirroredState(in state);

            Assert.IsTrue(brain.DroneAggressive, "dron2/dron3/dront aggressive flag must replicate.");
            Assert.AreEqual(2, brain.DroneAiState, "Drone aiState must replicate.");
        }

        // ── Client mirror: Boss Ultra phase two + shield ────────────────────────────────────────

        [Test]
        public void Mirror_BossUltra_AppliesUsilPhaseAndShieldPool_AndResetsBelowHalf()
        {
            GameObject go = CreateBody("BossUltra");
            var controller = go.AddComponent<BossUltraController>();
            UnitDefinition def = MakeDefinition("bossultra", health: 1000, width: 2.4f, height: 2.4f);
            controller.Initialize(def, new UnitStats(def.health, 100f));
            BossUltraBrain brain = go.GetComponent<BossUltraBrain>();
            Assert.That(brain, Is.Not.Null, "precondition: BossUltraController installs BossUltraBrain");

            SimUnitState state = MirrorState(0xBEEF000000000007UL);
            state.Health = 500f;
            state.MaxHealth = 1000f;
            state.RobotFlags |= SimUnitState.RobotFlagBossPhaseTwo;
            state.RobotState = 2;
            state.RobotShieldHp = 2000f;

            using (SimAuthorityContext.EnterSnapshotApplication())
            {
                controller.ApplyMirroredState(in state);
            }

            Assert.IsTrue(brain.Usil, "usil phase-two flag must replicate.");
            Assert.AreEqual(2, brain.PhaseIndex, "BossUltraBrain phase must move to 2.");
            Assert.AreEqual(2000f, controller.ShieldHp, 1e-3f,
                "ShitHp must drive the client dome overlay and HUD.");
            Assert.AreEqual(500f, controller.CurrentHealth, 1e-3f);
            Assert.AreEqual(1000f, controller.MaxHealth, 1e-3f);

            SimUnitState reset = MirrorState(0xBEEF000000000007UL);
            reset.Health = 900f;
            reset.MaxHealth = 1000f;
            reset.RobotFlags = SimUnitState.RobotFlagStamped;
            reset.RobotState = 1;
            reset.RobotShieldHp = 0f;
            using (SimAuthorityContext.EnterSnapshotApplication())
            {
                controller.ApplyMirroredState(in reset);
            }

            Assert.IsFalse(brain.Usil, "A host above-half record must drop usil.");
            Assert.AreEqual(1, brain.PhaseIndex);
            Assert.AreEqual(0f, controller.ShieldHp, 1e-4f);
        }

        // ── Source lints: mirror teleport snap, dynamic spawn, host guards ─────────────────────

        [Test]
        public void Mirror_SnapsOnReplicatedTeleport_AndSpawnsMissingHostUnits()
        {
            string root = SourceLint.ProjectRoot();
            string mirror = File.ReadAllText(Path.Combine(root, "Assets", "PfeNet", "PfeUnitMirror.cs"));
            string session = File.ReadAllText(Path.Combine(root, "Assets", "PfeNet", "PfeReplicationSession.cs"));

            Assert.That(mirror, Does.Contain("SimUnitState.RobotEventTeleport"),
                "PfeUnitMirror must detect the replicated Eqd teleport pulse.");
            Assert.That(mirror, Does.Contain("if (teleported) entry.HasTarget = false;"),
                "The teleport pulse must clear the interpolation anchor so PushSample snaps.");
            Assert.That(mirror, Does.Contain("ReplicatedUnitSpawner.TrySpawn"),
                "A host-only dynamic spawn must be built locally from its record.");
            Assert.That(session, Does.Contain("_unitMirror.RoomLookup = FindRoomByHash;"),
                "The mirror needs room resolution for replicated spawns.");

            string spawner = File.ReadAllText(Path.Combine(root, "Assets", "_PFE", "Systems", "Replication",
                "ReplicatedUnitSpawner.cs"));
            Assert.That(spawner, Does.Contain("RuntimeEntityIdContext.TryRegister(instance, hostId)"),
                "The client replica must be registered under the host's own entity hash.");
            Assert.That(spawner, Does.Contain("controller.SpawnUnitNow(instance, worldPosition)"),
                "The replica must be built through the room spawner, not hand-instantiated.");
        }

        [Test]
        public void Mirror_ClientCuesAndVisualState_AreWiredForEveryRobotFeature()
        {
            string root = SourceLint.ProjectRoot();
            string Read(string relative) => File.ReadAllText(Path.Combine(root, relative));

            string unit = Read("Assets/_PFE/Entities/Units/UnitController.cs");
            Assert.That(unit, Does.Contain("extras.ApplyReplicatedExtras(in state);"));
            Assert.That(unit, Does.Contain("extras.ApplyMirroredDeath();"));
            Assert.That(unit, Does.Contain("EnsureMirroredDefinitionSeeds();"));
            Assert.That(unit, Does.Contain("_unitStats.ShitHp = state.RobotShieldHp;"));

            string robot = Read("Assets/_PFE/Entities/Enemies/Archetypes/Robot/RobotBrain.cs");
            Assert.That(robot, Does.Contain("PlayMirroredTeleportCue(in state);"),
                "Eqd teleport VFX must play from the replicated pulse.");
            Assert.That(robot, Does.Contain("PlayMirroredVortexCutCue();"),
                "Vortex wall-cut sparks must replay on clients.");
            Assert.That(robot, Does.Contain("controller?.WeaponMount?.SetHeldVisualVisible(false);"),
                "Gutsy/robot held weapons must hide on mirrored death.");
            Assert.That(robot, Does.Contain("RobotEventVortexCut"),
                "The vortex-cut event bit must be stamped and consumed.");

            string trap = Read("Assets/_PFE/Entities/Enemies/Archetypes/Trap/TrapBrain.cs");
            Assert.That(trap, Does.Contain("DriveMirroredTransmitter(transmitter, changed);"),
                "The client transmitter hum/necronoise cue must be driven from replicated truth.");
            Assert.That(trap, Does.Contain("turret.ApplyMirroredState("),
                "Turret shutter/ladder state must reach the module on the client.");
            Assert.That(trap, Does.Contain("SetHeldVisualVisible(false);"),
                "Turret/damager held weapons must hide on mirrored death.");

            string bossUltra = Read("Assets/_PFE/Entities/Enemies/Bosses/BossUltraBrain.cs");
            Assert.That(bossUltra, Does.Contain("ApplyGatlingVisual(usil);"),
                "usil phase two must swap the client's gatling mount.");
            Assert.That(bossUltra, Does.Contain("RobotEventTelegraph"),
                "Boss Ultra telegraph particles must replay from the replicated event bit.");

            string bossControllers = Read("Assets/_PFE/Entities/Enemies/Bosses/BossController.cs");
            Assert.That(bossControllers, Does.Contain("ApplyBodyOrientation();"),
                "Thunder turrets must re-assert quarter-turn orientation without a root flip.");
            Assert.That(bossControllers, Does.Contain("ShowMegaPole();"),
                "The replicated mega flag must raise the pole on clients.");
            Assert.That(bossControllers, Does.Contain("RobotAuxMega"),
                "Thunder turret mega/invulnerable state must ride RobotAux.");

            string projector = Read("Assets/_PFE/Systems/Replication/SimProjectileSnapshotProjector.cs");
            Assert.That(projector, Does.Contain("IsOpen = obj.runtimeState.isOpen && !obj.IsDoorBox()"),
                "A spent robocell must project its open state to clients.");
            Assert.That(projector, Does.Contain("EnemyActivityCode = EncodeEnemyActivity()"),
                "The projector must stamp the host enemyAct level.");

            string populator = Read("Assets/_PFE/Systems/Map/RoomPopulator.cs");
            Assert.That(populator, Does.Contain("CreateForRoomSpawn(room.id, \"shelf_transmitter\", shelfIndex)"),
                "Shelf transmitters are populated on both sides, so their ids must be deterministic.");
        }

        [Test]
        public void HostGuards_ExistOnRobocellSpawnsExplosionsAndPulses()
        {
            string root = SourceLint.ProjectRoot();
            string Read(string relative) => File.ReadAllText(Path.Combine(root, relative));

            string robocell = Read("Assets/_PFE/Systems/Map/RobocellNetwork.cs");
            Assert.That(robocell, Does.Contain("if (!SimAuthorityContext.IsHostPeer) return 0;"));
            Assert.That(robocell, Does.Contain("if (!SimAuthorityContext.IsHostPeer) return null;"));

            string robot = Read("Assets/_PFE/Entities/Enemies/Archetypes/Robot/RobotBrain.cs");
            Assert.That(robot, Does.Contain("if (PFE.Core.SimAuthorityContext.IsClientPeer) return;"));
            Assert.That(robot, Does.Contain("if (!PFE.Core.SimAuthorityContext.IsHostPeer) return false;"),
                "Eqd teleport and drone deflection must be host-only.");
            Assert.That(robot, Does.Contain("if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;"),
                "Small-robot explosions and vortex wall damage must be host-only.");

            string trap = Read("Assets/_PFE/Entities/Enemies/Archetypes/Trap/TrapBrain.cs");
            Assert.That(trap, Does.Contain("if (PFE.Core.SimAuthorityContext.IsClientPeer) return;"));
            Assert.That(trap, Does.Contain("if (PFE.Core.SimAuthorityContext.IsClientPeer) return;"),
                "TrapBrain.SimTick and DetachFromMount both carry the client gate.");

            string transmitter = Read("Assets/_PFE/Entities/Enemies/Archetypes/Trap/TransmitterTrapModule.cs");
            Assert.That(transmitter, Does.Contain("if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;"),
                "Transmitter damage/hum pulses are host-only.");

            string bossDron = Read("Assets/_PFE/Entities/Enemies/Bosses/BossDronBrain.cs");
            string bossUltra = Read("Assets/_PFE/Entities/Enemies/Bosses/BossUltraBrain.cs");
            Assert.That(bossDron, Does.Contain("if (!PFE.Core.SimAuthorityContext.IsHostPeer) return false;"),
                "Boss Dron drone spawns are host-only.");
            Assert.That(bossUltra, Does.Contain("if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;"),
                "Boss Ultra phase/shield changes are host-only.");
        }
    }
}
