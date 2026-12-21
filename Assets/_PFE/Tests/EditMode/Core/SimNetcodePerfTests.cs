using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using PFE.Core.Input;
using PFE.Sim.Replication;
using PFE.Sim.State;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// Measurement (not contract) tests for the steady-state replication loop: what one host tick and
    /// one client receive cost at realistic room populations, how many bytes leave the host per tick,
    /// and what the allocation pressure looks like. Drives the same transport-neutral wall the
    /// contract tests use вЂ” real snapshot serializer, real envelope codec, real receiver вЂ” so the
    /// numbers name production code, not stand-ins. Numbers are reported through the test log; the
    /// only assertions are loop-integrity guards (a refused snapshot would silently skew every mean).
    /// </summary>
    [TestFixture]
    public sealed class SimNetcodePerfTests
    {
        private const ulong SessionId = 0x5E5510A11UL;
        private const int ChunkSize = 1024; // production PfeNetConfig default
        private const int TicksPerSecond = 30; // SimClock.CanonicalTicksPerSecond

        private static readonly ulong[] RoomHashes =
        {
            0xAAAA000000000001UL, 0xBBBB000000000001UL, 0xCCCC000000000001UL,
        };

        // в”Ђв”Ђ Payload builders (plausible values; nothing reads them on this path) в”Ђв”Ђ

        private static SimUnitState Unit(ulong hash, float px)
        {
            return new SimUnitState
            {
                EntityHash = hash,
                Generation = 1,
                LifecycleSequence = 1,
                ControllerSlot = SimUnitState.HostAiControllerSlot,
                DefinitionId = 7,
                Px = px,
                Py = 640f,
                FacingDirection = 1,
                Vx = 1.5f,
                IsGrounded = true,
                OverhangLeft = 0.25f,
                OverhangRight = 0.75f,
                Health = 82f,
                MaxHealth = 100f,
                HasRuntimeHealth = true,
                Faction = 2,
                PoseId = 3,
                PoseFrame = 12,
                PoseSequence = 4,
                WeaponIdHash = 0xCAFE000000000001UL,
                AimAngle = 15f,
            };
        }

        private static SimMotorState Motor(ulong hash, float px)
        {
            return new SimMotorState
            {
                EntityHash = hash,
                Px = px,
                Py = 640f,
                Vx = 2f,
                Vy = -0.5f,
                IsGrounded = true,
                FacingDirection = 1,
                GravityScale = 1f,
            };
        }

        private static SimProjectileState Projectile(ulong hash, int index)
        {
            return new SimProjectileState
            {
                EntityHash = hash,
                LauncherHash = 0x77AA000000000001UL,
                Generation = 1,
                Sequence = 9u,
                DefinitionId = 3,
                Kind = 1,
                Px = 100f + index * 12f,
                Py = 300f,
                Vx = 24f,
                Vy = -2f,
                LifetimeRemaining = 1.25f,
                RemainingDamage = 30f,
            };
        }

        private static SimDroppedItem Drop(ulong hash, int index)
        {
            return new SimDroppedItem
            {
                EntityHash = hash,
                ItemIdHash = 0x1700000000000001UL + (ulong)index,
                IsWeapon = false,
                Quantity = 1 + index % 5,
                Variant = 0,
                Condition = 0.85f,
                Px = 48f + index * 20f,
                Py = 660f,
            };
        }

        private static SimRoomDelta Room(int roomIndex, int unitsPerRoom, int projectiles, int dropped)
        {
            var units = new SimUnitState[unitsPerRoom];
            var motors = new SimMotorState[unitsPerRoom];
            for (int i = 0; i < unitsPerRoom; i++)
            {
                ulong hash = RoomHashes[roomIndex] ^ (0x1000UL + (ulong)i);
                units[i] = Unit(hash, 32f + i * 24f);
                motors[i] = Motor(hash, 32f + i * 24f);
            }

            var projectileSet = new SimProjectileState[projectiles];
            for (int i = 0; i < projectiles; i++)
            {
                projectileSet[i] = Projectile(RoomHashes[roomIndex] ^ (0x9000UL + (ulong)i), i);
            }

            var drops = new SimDroppedItem[dropped];
            for (int i = 0; i < dropped; i++)
            {
                drops[i] = Drop(RoomHashes[roomIndex] ^ (0xA000UL + (ulong)i), i);
            }

            return new SimRoomDelta
            {
                RoomHash = RoomHashes[roomIndex],
                LifecycleSequence = 1,
                Units = units,
                Motors = motors,
                Projectiles = projectileSet,
                DroppedItems = drops,
                RemovedEntityHashes = Array.Empty<ulong>(),
                LootedObjects = new[] { new SimObjectState { ObjectIndex = 2, LootState = 1 } },
                DoorStates = new[]
                {
                    new SimDoorState { ObjectIndex = 0, IsOpen = false },
                    new SimDoorState { ObjectIndex = 1, IsOpen = true },
                },
            };
        }

        private static SimSnapshot Source(params SimRoomDelta[] rooms)
        {
            return new SimSnapshot
            {
                ProtocolVersion = SimSnapshotSerializer.CurrentProtocolVersion,
                TickIndex = 1L,
                SnapshotSequence = 1u,
                WorldRevision = 7L,
                BaselineHash = 0UL,
                Rooms = rooms ?? Array.Empty<SimRoomDelta>(),
                TileMutations = Array.Empty<SimTileMutation>(),
            };
        }

        private static SimPeerInterest InterestAll(int roomCount)
        {
            var adjacent = new List<ulong>(roomCount);
            for (int i = 0; i < roomCount; i++) adjacent.Add(RoomHashes[i]);
            return new SimPeerInterest(RoomHashes[0], adjacent);
        }

        // в”Ђв”Ђ Harness pieces mirroring SimReplicationLoopTests в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private sealed class FakeSource : ISimReplicationSnapshotSource
        {
            private readonly SimTileJournal _journal = new SimTileJournal();

            public SimSnapshot Snapshot;
            public SimTileJournal Journal => _journal;
            public SimSnapshot Current => Snapshot;

            /// <summary>Always readable: the bench hands the source its snapshot before the host
            /// exists, so there is no pre-attach frame and no projection work to skip.</summary>
            public bool HasFrameForConsumer => true;

            public void SetConsumerAttached(bool attached) { }
        }

        private sealed class Bench
        {
            public readonly SimReplicationOutbox ToClient = new SimReplicationOutbox();
            public readonly SimReplicationOutbox ToHost = new SimReplicationOutbox();
            public readonly FakeSource Source = new FakeSource();
            public readonly SimReplicationHost Host;
            public readonly List<SimReplicationClient> Clients = new List<SimReplicationClient>();

            public Bench(SimSnapshot snapshot, int peers, Func<int, SimPeerInterest> interestForPeer = null)
            {
                Source.Snapshot = snapshot;
                Host = new SimReplicationHost(SessionId, Source, ToClient, ChunkSize);
                for (ulong nonce = 1; nonce <= (ulong)peers; nonce++)
                {
                    var client = new SimReplicationClient(nonce, ToHost);
                    client.Join(interestForPeer != null
                        ? interestForPeer((int)nonce - 1)
                        : InterestAll(snapshot.Rooms.Length));
                    Clients.Add(client);
                }
            }

            public void PumpUntilQuiet()
            {
                for (int round = 0; round < 64; round++)
                {
                    bool any = ToHost.Count > 0 || ToClient.Count > 0;
                    DeliverToHost();
                    DeliverToClient();
                    if (!any) return;
                }
                Assert.Fail("The replication loop did not converge during handshake.");
            }

            public void DeliverToHost()
            {
                SimReplicationEnvelope[] items = ToHost.ToArray();
                ToHost.Clear();
                for (int i = 0; i < items.Length; i++)
                {
                    byte[] bytes = SimReplicationEnvelopeSerializer.Serialize(items[i]);
                    Host.Receive(SimReplicationEnvelopeSerializer.Deserialize(bytes));
                }
            }

            public void DeliverToClient()
            {
                SimReplicationEnvelope[] items = ToClient.ToArray();
                ToClient.Clear();
                for (int i = 0; i < items.Length; i++)
                {
                    SimReplicationEnvelope envelope = items[i];
                    int index = (int)envelope.PeerId - 1;
                    Assert.That(index, Is.InRange(0, Clients.Count - 1),
                        "Every host envelope must have a client to land on.");
                    Clients[index].Receive(SimReplicationEnvelopeSerializer.Deserialize(
                        SimReplicationEnvelopeSerializer.Serialize(envelope)));
                }
            }
        }

        private sealed class Accum
        {
            public long Ticks;
            public double TotalMs;
            public double MaxMs;
            public long Bytes;

            public void Add(double ms, long bytes = 0)
            {
                Ticks++;
                TotalMs += ms;
                if (ms > MaxMs) MaxMs = ms;
                Bytes += bytes;
            }

            public double Avg => Ticks == 0 ? 0.0 : TotalMs / Ticks;

            public override string ToString() => $"avg={Avg:F3}ms max={MaxMs:F3}ms n={Ticks}";
        }

        // в”Ђв”Ђ The benchmark в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        [Category("Performance")]
        public void SteadyState_LoopBenchmark()
        {
            Run("1 room x 30 units, 1 peer", rooms: 1, unitsPerRoom: 30, projectiles: 8,
                dropped: 12, peers: 1);
            Run("3 rooms x 30 units, 4 peers", rooms: 3, unitsPerRoom: 30, projectiles: 8,
                dropped: 12, peers: 4);
        }

        private static void Run(string label, int rooms, int unitsPerRoom, int projectiles,
            int dropped, int peers)
        {
            var roomDeltas = new SimRoomDelta[rooms];
            for (int i = 0; i < rooms; i++)
            {
                roomDeltas[i] = Room(i, unitsPerRoom, projectiles, dropped);
            }

            var bench = new Bench(Source(roomDeltas), peers);
            bench.PumpUntilQuiet();
            int acceptedAfterHandshake = bench.Clients[0].Receiver.AcceptedSnapshotCount;
            Assert.Greater(acceptedAfterHandshake, 0, "Handshake must deliver at least one baseline.");

            const int warmup = 30;
            const int measured = 270;
            var hostTick = new Accum();
            var codecEncode = new Accum();
            var codecDecode = new Accum();
            var clientReceive = new Accum();
            var secondDeserialize = new Accum();
            var ackRoundTrip = new Accum();

            long gcBeforeBytes = GC.GetTotalMemory(true);
            int gcBefore0 = GC.CollectionCount(0);

            var sw = new Stopwatch();
            for (int iter = 0; iter < warmup + measured; iter++)
            {
                // Move something so no phase can exploit constant input.
                SimRoomDelta first = roomDeltas[0];
                first.Units[0].Px += 1f;
                first.Motors[0].Px += 1f;
                roomDeltas[0] = first;

                bool count = iter >= warmup;

                sw.Restart();
                bench.Host.Tick();
                sw.Stop();
                if (count) hostTick.Add(sw.Elapsed.TotalMilliseconds);

                // Host -> client: production encode (PfeReplicationCodec is this serializer verbatim),
                // then decode, then client receive (first deserialize happens inside).
                SimReplicationEnvelope[] outbound = bench.ToClient.ToArray();
                bench.ToClient.Clear();
                Assert.AreEqual(peers, outbound.Length,
                    "One snapshot envelope per peer per tick was expected.");
                foreach (SimReplicationEnvelope envelope in outbound)
                {
                    sw.Restart();
                    byte[] bytes = SimReplicationEnvelopeSerializer.Serialize(envelope);
                    sw.Stop();
                    if (count) codecEncode.Add(sw.Elapsed.TotalMilliseconds, bytes.LongLength);

                    sw.Restart();
                    SimReplicationEnvelope decoded = SimReplicationEnvelopeSerializer.Deserialize(bytes);
                    sw.Stop();
                    if (count) codecDecode.Add(sw.Elapsed.TotalMilliseconds);

                    SimReplicationClient client = bench.Clients[(int)decoded.PeerId - 1];
                    sw.Restart();
                    client.Receive(decoded);
                    sw.Stop();
                    if (count) clientReceive.Add(sw.Elapsed.TotalMilliseconds);

                    // The session layer deserializes the same payload a second time for the applier
                    // (PfeReplicationSession.OnClientBroadcast). Measured separately because it is
                    // pure overhead on the live path.
                    if (decoded.Kind == SimReplicationMessageKind.Snapshot)
                    {
                        sw.Restart();
                        SimSnapshotSerializer.Deserialize(decoded.Payload);
                        sw.Stop();
                        if (count) secondDeserialize.Add(sw.Elapsed.TotalMilliseconds);
                    }
                }

                // Client -> host: acks ride the wire like production (reliable channel, per snapshot).
                sw.Restart();
                bench.DeliverToHost();
                sw.Stop();
                if (count) ackRoundTrip.Add(sw.Elapsed.TotalMilliseconds);
            }

            long gcDeltaBytes = GC.GetTotalMemory(true) - gcBeforeBytes;
            int gc0Collections = GC.CollectionCount(0) - gcBefore0;

            SimReplicationClient probe = bench.Clients[0];
            Assert.AreEqual(acceptedAfterHandshake + warmup + measured,
                probe.Receiver.AcceptedSnapshotCount,
                "Every measured snapshot must be accepted, or the timings measured refusals.");

            double perTickAllPeersBytes = codecEncode.Bytes / (double)measured;
            double perPeerBytes = perTickAllPeersBytes / peers;
            double hostMsPerTickPerPeer = hostTick.Avg / peers;
            double clientMsPerSnapshot = codecDecode.Avg + clientReceive.Avg + secondDeserialize.Avg;
            double bandwidthPerPeer = perPeerBytes * TicksPerSecond;

            // v22 wire-size expectation, computed from the fixture so a packing regression is caught
            // by name at the perf seam too: unit 97 B (v21 dissolve-tip byte + v22 robot block 12 B)
            // + motor 64 B (v10 record widths; see
            // SimSnapshotRoundTripTests.V10RecordWireSizes_ArePinned), projectile 69 B, drop 37 B,
            // one looted object 9 B (v22 IsOpen bool appended), two doors 10 B, room hash+lifecycle
            // 12 B, seven count prefixes 28 B; snapshot header 53 B (magic 4 + version 4 + tick 8 +
            // seq 4 + revision 8 + baseline 8 + acked command tick 8 + enemy-activity code 1 + room
            // count 4 + journal count 4), envelope framing 29 B.
            //
            // The header grew by 8 in v11 (`AckedCommandTick`) and by 1 in v21 (`EnemyActivityCode`),
            // and this literal was not carried along, so the benchmark failed at HEAD for a real
            // reason: the number below is the wire's, not the codec's. Keep it in step with
            // SimSnapshotSerializer.WriteTo вЂ” the room records are unchanged from v10.
            const int snapshotHeaderBytes = 53;
            const int envelopeFramingBytes = 29;
            int expectedRoomBytes = unitsPerRoom * (97 + 64) + projectiles * 69 + dropped * 37
                                    + 9 + 10 + 12 + 28;
            int expectedPerPeerBytes = expectedRoomBytes * rooms + snapshotHeaderBytes + envelopeFramingBytes;
            Assert.AreEqual(expectedPerPeerBytes, (int)perPeerBytes,
                "The v11 envelope size changed. Either a record codec regressed (see " +
                "SimSnapshotRoundTripTests.V10RecordWireSizes_ArePinned) or the fixture grew a " +
                "record the expectation above must name.");

            UnityEngine.Debug.Log(
                $"[NETPERF] {label}\n" +
                $"[NETPERF]   snapshot envelope: {perPeerBytes / 1024.0:F1} KB/peer/tick " +
                $"-> {bandwidthPerPeer / 1024.0:F0} KB/s/peer at {TicksPerSecond} Hz " +
                $"({perPeerBytes * TicksPerSecond * 8.0 / 1e6:F2} Mbit/s)\n" +
                $"[NETPERF]   host:   Tick(all {peers} peers) {hostTick} | per-peer share {hostMsPerTickPerPeer:F3} ms/tick\n" +
                $"[NETPERF]   codec:  encode {codecEncode} ({codecEncode.Bytes / (double)measured / 1024.0:F1} KB total/tick) | decode {codecDecode}\n" +
                $"[NETPERF]   client: Receive {clientReceive} + session-layer 2nd deserialize {secondDeserialize}\n" +
                $"[NETPERF]   client total: {clientMsPerSnapshot:F3} ms/snapshot\n" +
                $"[NETPERF]   ack round trip (codec + host.Receive, all peers): {ackRoundTrip}\n" +
                $"[NETPERF]   GC: {gcDeltaBytes / (double)(measured):F0} bytes/iter delta, " +
                $"gen0 collections {gc0Collections} over {measured} iters");
        }

        /// <summary>
        /// Allocation regression guard for the steady-state pure-C# replication loop.
        ///
        /// <para><b>What it measures.</b> Per iteration: one <see cref="SimReplicationHost.Tick"/> for
        /// every joined peer, one <see cref="SimReplicationHost.Receive"/> per peer for its
        /// <c>SnapshotAck</c>, and one <see cref="SimReplicationClient.SendCommands"/> per peer. Those
        /// are the three per-tick hot paths where a fresh array or list used to be built on every
        /// call. <c>GC.GetAllocatedBytesForCurrentThread</c> counts managed allocation volume, not the
        /// live heap, so the number is the garbage the loop actually produces.</para>
        ///
        /// <para><b>Why the acks are pre-serialized.</b> The ack payload is a fixed 16-byte record;
        /// the harness writes the new <c>SnapshotSequence</c> into the same buffer so the measurement
        /// names <see cref="SimReplicationHost.Receive"/>'s allocation, not the test's. Snapshots are
        /// dropped rather than applied: the client's deserialize builds a fresh world by design, and
        /// including it would bury the host-side signal. The snapshot payload itself is still
        /// serialized inside <c>Tick</c> вЂ” that byte[] is the envelope contract and is expected.</para>
        ///
        /// <para><b>Why a bound and not a byte-for-byte pin.</b> Determinism guarantees identical wire
        /// bytes, not identical runtime allocation accounting across CLR versions. The bound is chosen
        /// well below the pre-reuse baseline and leaves room for a runtime's own small variances while
        /// still failing if a scratch buffer regresses to a per-tick allocation.</para>
        /// </summary>
        [Test]
        [Category("Performance")]
        public void SteadyState_ManagedAllocationsStayBounded()
        {
            const int rooms = 3;
            const int unitsPerRoom = 30;
            const int projectiles = 8;
            const int dropped = 12;
            const int peers = 4;
            const int windowSize = 16;
            const int warmup = 30;
            const int measured = 200;

            var roomDeltas = new SimRoomDelta[rooms];
            for (int i = 0; i < rooms; i++)
            {
                roomDeltas[i] = Room(i, unitsPerRoom, projectiles, dropped);
            }

            var bench = new Bench(Source(roomDeltas), peers);
            bench.PumpUntilQuiet();

            // Observe one tick to learn each peer's next snapshot sequence; this also primes the
            // high-water table the acks are matched against. Outside the measured window.
            bench.Host.Tick();
            var nextSnapshotSequence = new uint[peers];
            for (int i = 0; i < bench.ToClient.Count; i++)
            {
                SimReplicationEnvelope envelope = bench.ToClient[i];
                if (envelope.Kind != SimReplicationMessageKind.Snapshot) continue;
                SimSnapshot snapshot = SimSnapshotSerializer.Deserialize(envelope.Payload);
                nextSnapshotSequence[(int)envelope.PeerId - 1] = snapshot.SnapshotSequence + 1u;
            }
            bench.ToClient.Clear();

            // One serialized ack template per peer. The measured loop only rewrites the trailing
            // SnapshotSequence field, so the harness itself adds no allocation to the ack path.
            var ackPayloads = new byte[peers][];
            for (int p = 0; p < peers; p++)
            {
                ackPayloads[p] = SimReplicationPayloadSerializer.Serialize(new SimSnapshotAck
                {
                    WorldRevision = bench.Host.PeerWorldRevision((uint)(p + 1)),
                    LastEventSequence = 0u,
                    SnapshotSequence = 0u,
                });
            }

            // A full redundant window per client, exactly what the 30 Hz caller publishes.
            var commandBuffers = new PlayerCommandBuffer[peers];
            for (int p = 0; p < peers; p++)
            {
                var buffer = new PlayerCommandBuffer(windowSize);
                for (int k = 0; k < windowSize; k++)
                {
                    buffer.Enqueue(new PlayerCommand
                    {
                        TickIndex = k,
                        SlotIndex = (byte)(p + 1),
                        Sequence = (uint)(k + 1),
                    });
                }
                commandBuffers[p] = buffer;
            }

            long tickBytes = 0;
            long ackBytes = 0;
            long commandBytes = 0;
            uint ackEnvelopeSequence = 1000u;

            for (int iter = 0; iter < warmup + measured; iter++)
            {
                bool count = iter >= warmup;

                long before = GC.GetAllocatedBytesForCurrentThread();
                bench.Host.Tick();
                // Snapshots leave on the wire; the wide world-building deserialize is not host cost.
                bench.ToClient.Clear();
                long afterTick = GC.GetAllocatedBytesForCurrentThread();

                for (int p = 0; p < peers; p++)
                {
                    uint sequence = nextSnapshotSequence[p];
                    nextSnapshotSequence[p] = unchecked(sequence + 1u);

                    byte[] payload = ackPayloads[p];
                    payload[12] = (byte)sequence;
                    payload[13] = (byte)(sequence >> 8);
                    payload[14] = (byte)(sequence >> 16);
                    payload[15] = (byte)(sequence >> 24);

                    bench.Host.Receive(new SimReplicationEnvelope
                    {
                        ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                        SessionId = SessionId,
                        PeerId = (uint)(p + 1),
                        Kind = SimReplicationMessageKind.SnapshotAck,
                        Sequence = ackEnvelopeSequence++,
                        Payload = payload,
                    });
                }
                bench.ToHost.Clear();
                long afterAck = GC.GetAllocatedBytesForCurrentThread();

                for (int p = 0; p < peers; p++)
                {
                    bench.Clients[p].SendCommands(commandBuffers[p], windowSize);
                }
                bench.ToHost.Clear();
                long afterCommand = GC.GetAllocatedBytesForCurrentThread();

                if (count)
                {
                    tickBytes += afterTick - before;
                    ackBytes += afterAck - afterTick;
                    commandBytes += afterCommand - afterAck;
                }
            }

            long perIteration = (tickBytes + ackBytes + commandBytes) / measured;
            UnityEngine.Debug.Log(
                $"[GCPERF] steady-state allocations: total {perIteration} B/iter " +
                $"(tick {tickBytes / measured} B, ack {ackBytes / measured} B, " +
                $"send-commands {commandBytes / measured} B) over {measured} iters, {peers} peers, " +
                $"{rooms} rooms x {unitsPerRoom} units");

            Assert.That(perIteration, Is.LessThan(SteadyStateAllocationBudgetBytes),
                $"The steady-state replication loop allocated {perIteration} B/iter, above the " +
                $"{SteadyStateAllocationBudgetBytes} B budget. A scratch buffer on Tick, HandleAck or " +
                "SendCommands has regressed to a per-call allocation.");
        }

        /// <summary>
        /// Heterogeneous-AOI allocation guard. Two peers with <b>different</b> room counts in their
        /// interest (peer 1: 1 room x 30 units, peer 2: 3 rooms x 90 units) both run on the same
        /// 30-unit-per-room projection. When the room/unit filter scratch lived on the host, the two
        /// peers reallocated the shared arrays against each other on every tick вЂ” the arrays were
        /// sized for whichever peer ran last, so the next peer always saw a length mismatch and
        /// allocated again. Moving the sized scratch onto <see cref="SimReplicationHost.PeerState"/>
        /// makes each peer stabilize at its own AOI shape, so the only per-tick allocation left is the
        /// serialized snapshot payload (the envelope contract) plus bookkeeping.
        ///
        /// <para><b>What is measured.</b> Only <c>Tick</c> allocation: snapshots are dropped rather than
        /// applied, because the client's world-building deserialize is not host cost and would bury
        /// the scratch signal. The peers are pumped through the handshake first so their baselines are
        /// already delivered outside the measured window.</para>
        /// </summary>
        [Test]
        [Category("Performance")]
        public void SteadyState_HeterogeneousPeersDoNotThrashScratch()
        {
            const int rooms = 3;
            const int unitsPerRoom = 30;
            const int projectiles = 8;
            const int dropped = 12;
            const int peers = 2;
            const int warmup = 30;
            const int measured = 200;

            var roomDeltas = new SimRoomDelta[rooms];
            for (int i = 0; i < rooms; i++)
            {
                roomDeltas[i] = Room(i, unitsPerRoom, projectiles, dropped);
            }

            // Peer 0 sees one room, peer 1 sees all three вЂ” the heterogeneous shape that used to
            // thrash the host-level scratch arrays back and forth every tick.
            var bench = new Bench(Source(roomDeltas), peers,
                peerIndex => InterestAll(peerIndex == 0 ? 1 : rooms));
            bench.Host.UnitHeartbeatInterval = 6;
            bench.PumpUntilQuiet();

            long tickBytes = 0;
            for (int iter = 0; iter < warmup + measured; iter++)
            {
                bool count = iter >= warmup;

                long before = GC.GetAllocatedBytesForCurrentThread();
                bench.Host.Tick();
                bench.ToClient.Clear();
                long afterTick = GC.GetAllocatedBytesForCurrentThread();

                if (count) tickBytes += afterTick - before;
            }

            long perIteration = tickBytes / measured;
            UnityEngine.Debug.Log(
                $"[GCPERF] heterogeneous AOI allocations: tick {perIteration} B/iter over " +
                $"{measured} iters, {peers} peers (1 room vs {rooms} rooms), " +
                $"{unitsPerRoom} units/room, heartbeat {bench.Host.UnitHeartbeatInterval}");

            Assert.That(perIteration, Is.LessThan(HeterogeneousAllocationBudgetBytes),
                $"The heterogeneous-AOI tick allocated {perIteration} B/iter, above the " +
                $"{HeterogeneousAllocationBudgetBytes} B budget. The room/unit filter scratch has " +
                "regressed to a per-call allocation that thrashes across peers with different AOI.");
        }

        /// <summary>
        /// The measured ceiling for <see cref="SteadyState_HeterogeneousPeersDoNotThrashScratch"/>.
        /// With the shared host scratch the 1-room/3-room pair reallocated the room arrays against
        /// each other every tick and measured <b>14,552 B/iter</b>; per-peer scratch stabilizes each
        /// peer's shape and measures <b>13,880 B/iter</b> (deterministic on this runtime). The bound
        /// sits below the pre-change baseline but above the per-peer steady state, so a regression
        /// that shares or reallocates the scratch across peers fails by name at the perf seam.
        /// </summary>
        private const long HeterogeneousAllocationBudgetBytes = 14_200L;

        /// <summary>
        /// The measured ceiling for <see cref="SteadyState_ManagedAllocationsStayBounded"/>. The
        /// pre-reuse loop measured 81,448 B/iter (the 66 KB of serialized snapshot payloads is the
        /// envelope contract); scratch reuse brings steady state to ~72.6 KB/iter. This bound sits
        /// below the old baseline with room for runtime variance, so regressing any scratch buffer
        /// back to a per-call allocation fails by name at the perf seam.
        /// </summary>
        private const long SteadyStateAllocationBudgetBytes = 75_000L;
    }
}
