using System;
using NUnit.Framework;
using PFE.Core.Input;
using PFE.Net;
using PFE.Sim.Content;
using PFE.Sim.Replication;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// The FishNet-free half of <c>Assets/PfeNet</c>, executed for real.
    ///
    /// <para><b>Why this fixture exists at all.</b> Everything under <c>Assets/PfeNet</c> used to compile
    /// into <c>Assembly-CSharp</c>, which no offline build touches — so the codec, the wire rules, the
    /// command sink and the world contract had <b>no</b> executable test, and the v11 admissibility bug
    /// (every message kind the protocol defines, dropped by the adapter's own kind range) shipped
    /// because of it. Task 2.2 gave those files their own <c>PFE.Net.Core</c> assembly so
    /// <c>PFE.Tests</c> can reference them; this fixture is what that reference is for.</para>
    ///
    /// <para><b>These are behavioural, not source lints.</b> Every assertion below calls the shipping
    /// code and reads its answer — no regex, no grep. The one place a lint is still the right tool is the
    /// <i>wiring</i> (which assembly a file belongs to), and that is asserted in
    /// <c>PfeNetSessionWiringLintTests</c>.</para>
    /// </summary>
    [TestFixture]
    public class PfeNetCodecRoundTripTests
    {
        private static SimReplicationEnvelope Envelope(SimReplicationMessageKind kind, params byte[] payload)
        {
            return new SimReplicationEnvelope
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = 0x1122334455667788UL,
                PeerId = 7,
                Kind = kind,
                Sequence = 42,
                Payload = payload,
            };
        }

        // ── Wire rules ────────────────────────────────────────────────────────────────

        [Test]
        public void WireRules_AdmitAKnownKindWithAPayload()
        {
            Assert.IsTrue(PfeReplicationWireRules.IsAdmissible(Envelope(SimReplicationMessageKind.Snapshot, 1, 2, 3)),
                "A snapshot with a payload and the current version was refused.");
        }

        /// <summary>
        /// The v11 bug, as a test. The kind range is declared once (<c>HighestKnownKind</c>); an adapter
        /// that keeps its own copy drops every kind added after it, silently.
        /// </summary>
        [Test]
        public void WireRules_AdmitEveryKindTheProtocolDefines()
        {
            for (int kind = (int)SimReplicationMessageKind.JoinRequest;
                 kind <= (int)SimReplicationProtocolRules.HighestKnownKind; kind++)
            {
                var envelope = Envelope((SimReplicationMessageKind)kind, 1);
                Assert.IsTrue(PfeReplicationWireRules.IsAdmissible(envelope),
                    $"Kind {(SimReplicationMessageKind)kind} is defined by the protocol but the wire refuses it.");
            }
        }

        [Test]
        public void WireRules_RefuseAnUnknownKind()
        {
            var unknown = Envelope((SimReplicationMessageKind)200, 1);
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(unknown),
                "A kind past the declared range was admitted — that is the v11 drop, in reverse.");
        }

        [Test]
        public void WireRules_RefuseAWrongProtocolVersion()
        {
            SimReplicationEnvelope envelope = Envelope(SimReplicationMessageKind.Snapshot, 1);
            envelope.ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion + 1;

            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(envelope),
                "An envelope from another protocol version was admitted.");
        }

        /// <summary>
        /// An empty payload is a truncated packet for anything that names a session, a room or an item —
        /// but a heartbeat is exactly a liveness ping and carries nothing. Requiring a payload made the
        /// heartbeat un-sendable, so an idle peer timed out with a healthy wire.
        /// </summary>
        [Test]
        public void WireRules_RefuseAnEmptyPayloadExceptForAHeartbeat()
        {
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(Envelope(SimReplicationMessageKind.Snapshot)),
                "A snapshot with no body was admitted — a truncated datagram read as valid.");
            Assert.IsTrue(
                PfeReplicationWireRules.IsAdmissible(Envelope(SimReplicationMessageKind.Heartbeat)),
                "The heartbeat was refused for having no payload, which is its whole design.");
        }

        // ── Codec ─────────────────────────────────────────────────────────────────────

        [Test]
        public void Codec_RoundTripsEveryField()
        {
            SimReplicationEnvelope sent = Envelope(SimReplicationMessageKind.Snapshot, 9, 8, 7, 6);

            byte[] bytes = PfeReplicationCodec.Encode(sent);
            Assert.IsNotNull(bytes);
            Assert.That(bytes.Length, Is.GreaterThan(0));

            Assert.IsTrue(PfeReplicationCodec.TryDecode(bytes, out SimReplicationEnvelope received),
                "The codec refused a frame it had just produced.");
            Assert.AreEqual(sent.ProtocolVersion, received.ProtocolVersion);
            Assert.AreEqual(sent.SessionId, received.SessionId);
            Assert.AreEqual(sent.PeerId, received.PeerId);
            Assert.AreEqual(sent.Kind, received.Kind);
            Assert.AreEqual(sent.Sequence, received.Sequence);
            CollectionAssert.AreEqual(sent.Payload, received.Payload);
        }

        /// <summary>
        /// A socket is untrusted input: a truncated or empty datagram must be a counted refusal, never an
        /// exception unwinding FishNet's receive callback.
        /// </summary>
        [Test]
        public void Codec_RefusesTruncatedInputWithoutThrowing()
        {
            Assert.IsFalse(PfeReplicationCodec.TryDecode(null, out _), "Null was admitted.");
            Assert.IsFalse(PfeReplicationCodec.TryDecode(Array.Empty<byte>(), out _), "An empty frame was admitted.");

            byte[] valid = PfeReplicationCodec.Encode(Envelope(SimReplicationMessageKind.Snapshot, 1, 2, 3, 4));
            Assert.IsFalse(PfeReplicationCodec.TryDecode(new[] { valid[0], valid[1] }, out _),
                "A two-byte prefix was admitted as a frame.");

            var half = new byte[valid.Length / 2];
            Array.Copy(valid, half, half.Length);
            Assert.IsFalse(PfeReplicationCodec.TryDecode(half, out _),
                "A truncated frame was admitted.");
        }

        /// <summary>
        /// Decode runs the admission rules, not just the reader: a well-framed envelope of an unknown kind
        /// is refused at the boundary rather than handed to a payload reader.
        /// </summary>
        [Test]
        public void Codec_RefusesAFrameWhoseKindIsNotAdmissible()
        {
            byte[] bytes = PfeReplicationCodec.Encode(Envelope((SimReplicationMessageKind)200, 1, 2));

            Assert.IsFalse(PfeReplicationCodec.TryDecode(bytes, out _),
                "The codec admitted an envelope the wire rules refuse — the boundary check is gone.");
        }

        // ── Command sink ──────────────────────────────────────────────────────────────

        private static PlayerCommand Command(int tick, byte slot, PlayerCommand.Button buttons = PlayerCommand.Button.None)
        {
            return new PlayerCommand { TickIndex = tick, SlotIndex = slot, Sequence = (uint)tick, Buttons = buttons };
        }

        [Test]
        public void Sink_DequeuesInOrder()
        {
            var sink = new PfeRemoteCommandSink();
            sink.Apply(peerId: 3, slot: 1, commands: new[]
            {
                Command(10, 1), Command(11, 1), Command(12, 1),
            }, firstNewIndex: 0);

            Assert.AreEqual(3, sink.PendingCount(1));
            Assert.AreEqual(1, sink.AppliedBatches);

            for (int tick = 10; tick <= 12; tick++)
            {
                Assert.IsTrue(sink.TryDequeueNext(1, out PlayerCommand command));
                Assert.AreEqual(tick, command.TickIndex, "The sink reordered the peer's commands.");
            }

            Assert.IsFalse(sink.TryDequeueNext(1, out _), "The queue reported more commands than it had.");
        }

        /// <summary>
        /// Overflow drops the oldest command but carries its one-shot edges forward — a dropped tick costs
        /// latency, never an input. Without the merge a burst would silently eat the player's jump.
        /// </summary>
        [Test]
        public void Sink_OverflowCoalescesOneShotEdges()
        {
            var sink = new PfeRemoteCommandSink();
            int capacity = PfeRemoteCommandSink.MaxQueuedCommandsPerSlot;

            var batch = new PlayerCommand[capacity + 1];
            batch[0] = Command(0, 2, PlayerCommand.Button.JumpPressed);
            for (int i = 1; i < batch.Length; i++) batch[i] = Command(i, 2);

            sink.Apply(peerId: 9, slot: 2, commands: batch, firstNewIndex: 0);

            Assert.AreEqual(capacity, sink.PendingCount(2), "The queue grew past its cap.");
            Assert.AreEqual(1, sink.CoalescedOverflowCommands, "The overflow was not counted.");

            bool jumpSurvived = false;
            while (sink.TryDequeueNext(2, out PlayerCommand command))
            {
                if ((command.Buttons & PlayerCommand.Button.JumpPressed) != 0) jumpSurvived = true;
            }

            Assert.IsTrue(jumpSurvived, "The oldest command's jump edge was dropped instead of carried forward.");
        }

        /// <summary>
        /// The bounded drain keeps the body honest: two commands applied back-to-back inside one tick
        /// would overwrite the first one's levels for zero steps, so a backlog is folded down to
        /// <c>maxBacklog</c> before the oldest is handed out.
        /// </summary>
        [Test]
        public void Sink_BoundedDrainFoldsTheBacklogDown()
        {
            var sink = new PfeRemoteCommandSink();
            sink.Apply(peerId: 4, slot: 3, commands: new[]
            {
                Command(0, 3, PlayerCommand.Button.InteractPressed), Command(1, 3), Command(2, 3),
                Command(3, 3), Command(4, 3), Command(5, 3),
            }, firstNewIndex: 0);

            Assert.IsTrue(sink.TryDequeueNextBounded(3, PfeRemoteCommandSink.MaxDrainBacklog,
                out PlayerCommand drained));

            Assert.AreEqual(PfeRemoteCommandSink.MaxDrainBacklog - 1, sink.PendingCount(3),
                "The drain left more than the allowed backlog behind.");
            Assert.AreEqual(4, drained.TickIndex, "The drain handed out a command from the middle of the backlog.");
            Assert.IsTrue((drained.Buttons & PlayerCommand.Button.InteractPressed) != 0,
                "The folded-away interact edge did not reach the command that survived.");
            Assert.AreEqual(4, sink.CoalescedOverflowCommands);
        }

        /// <summary>
        /// The v19 one-shot edges (quick grenade, spell trigger, world-unit interact) must survive
        /// the same overflow coalescing as jump/interact: a burst that drops the tick carrying one
        /// must carry its payload fields onto the surviving command, not lose the action.
        /// </summary>
        [Test]
        public void Sink_OverflowCoalescesTheNewV19OneShotEdges()
        {
            var sink = new PfeRemoteCommandSink();
            int capacity = PfeRemoteCommandSink.MaxQueuedCommandsPerSlot;

            var batch = new PlayerCommand[capacity + 1];
            batch[0] = new PlayerCommand
            {
                TickIndex = 0,
                SlotIndex = 2,
                Sequence = 0,
                Buttons = PlayerCommand.Button.GrenadePressed
                          | PlayerCommand.Button.SpellCastHeld
                          | PlayerCommand.Button.InteractUnitPressed,
                ThrowWeaponKey = 77,
                SpellIdHash = 0x1111222233334444UL,
                SpellTargetWorldX = 5f,
                SpellTargetWorldY = 6f,
                TargetEntityHash = 0xAABBCCDDEEFF0011UL,
            };
            for (int i = 1; i < batch.Length; i++) batch[i] = Command(i, 2);

            sink.Apply(peerId: 9, slot: 2, commands: batch, firstNewIndex: 0);

            bool grenade = false, spell = false, unit = false;
            while (sink.TryDequeueNext(2, out PlayerCommand command))
            {
                if ((command.Buttons & PlayerCommand.Button.GrenadePressed) != 0)
                {
                    grenade = true;
                    Assert.AreEqual((ushort)77, command.ThrowWeaponKey,
                        "The grenade edge survived without the throwable slot key.");
                }

                if ((command.Buttons & PlayerCommand.Button.SpellCastHeld) != 0)
                {
                    spell = true;
                    Assert.AreEqual(0x1111222233334444UL, command.SpellIdHash,
                        "The spell trigger survived without the spell id.");
                    Assert.AreEqual(5f, command.SpellTargetWorldX);
                    Assert.AreEqual(6f, command.SpellTargetWorldY);
                }

                if ((command.Buttons & PlayerCommand.Button.InteractUnitPressed) != 0)
                {
                    unit = true;
                    Assert.AreEqual(0xAABBCCDDEEFF0011UL, command.TargetEntityHash,
                        "The world-unit interact survived without its entity hash.");
                }
            }

            Assert.IsTrue(grenade, "The oldest command's grenade edge was dropped instead of coalesced.");
            Assert.IsTrue(spell, "The oldest command's spell trigger was dropped instead of coalesced.");
            Assert.IsTrue(unit, "The oldest command's unit-interact edge was dropped instead of coalesced.");
        }

        [Test]
        public void Codec_RoundTripsABatchOfClientIntents()
        {
            const ulong sessionId = 0x1122334455667788UL;
            var commands = new[]
            {
                new PlayerCommand
                {
                    TickIndex = 100,
                    SlotIndex = 1,
                    Sequence = 100u,
                    Buttons = PlayerCommand.Button.GrenadePressed,
                    ThrowWeaponKey = 9,
                },
                new PlayerCommand
                {
                    TickIndex = 101,
                    SlotIndex = 1,
                    Sequence = 101u,
                    Buttons = PlayerCommand.Button.SpellHotkeyHeld,
                    SpellIdHash = 0xDEAD0000BEEF0001UL,
                    SpellTargetWorldX = -2.5f,
                    SpellTargetWorldY = 7.25f,
                },
                new PlayerCommand
                {
                    TickIndex = 102,
                    SlotIndex = 1,
                    Sequence = 102u,
                    Buttons = PlayerCommand.Button.InteractUnitPressed,
                    TargetEntityHash = 0x0123456789ABCDEFUL,
                },
            };

            byte[] payload = SimReplicationPayloadSerializer.Serialize(new SimPlayerCommandBatch
            {
                SessionId = sessionId,
                PeerId = 1,
                Commands = commands,
            });

            byte[] bytes = PfeReplicationCodec.Encode(Envelope(
                SimReplicationMessageKind.PlayerCommandBatch, payload));

            Assert.IsTrue(PfeReplicationCodec.TryDecode(bytes, out SimReplicationEnvelope received));
            SimPlayerCommandBatch batch =
                SimReplicationPayloadSerializer.ReadPlayerCommandBatch(received.Payload, commands.Length);

            Assert.AreEqual(3, batch.Commands.Length);
            Assert.AreEqual((ushort)9, batch.Commands[0].ThrowWeaponKey);
            Assert.IsTrue((batch.Commands[0].Buttons & PlayerCommand.Button.GrenadePressed) != 0);
            Assert.AreEqual(0xDEAD0000BEEF0001UL, batch.Commands[1].SpellIdHash);
            Assert.AreEqual(-2.5f, batch.Commands[1].SpellTargetWorldX);
            Assert.AreEqual(7.25f, batch.Commands[1].SpellTargetWorldY);
            Assert.IsTrue((batch.Commands[1].Buttons & PlayerCommand.Button.SpellHotkeyHeld) != 0);
            Assert.AreEqual(0x0123456789ABCDEFUL, batch.Commands[2].TargetEntityHash);
            Assert.IsTrue((batch.Commands[2].Buttons & PlayerCommand.Button.InteractUnitPressed) != 0);
        }

        // ── Campaign sync payloads (protocol v20) ──────────────────────────────

        private static SimCampaignState CampaignStateSample()
        {
            return new SimCampaignState
            {
                LandId = "surf",
                MissionId = "m_02",
                HasCheckpoint = true,
                CheckpointLandId = "surf",
                CheckpointRoomX = 1,
                CheckpointRoomY = 2,
                CheckpointRoomZ = 3,
                CheckpointCode = "cp_3",
                Difficulty = 2,
                LandStage = 4,
                LandVisited = true,
                LandMbaseVisited = false,
                RunDifficulty = 7,
                LandStates = new[]
                {
                    new SimCampaignLandState
                    {
                        LandId = "surf", LandStage = 4, UpStage = true, LastCpCode = "cp_3",
                        Access = true, Visited = true, Passed = true,
                    },
                    new SimCampaignLandState { LandId = "rbl", LandStage = 0, Passed = false },
                },
                Triggers = new[]
                {
                    new SimCampaignTrigger { Name = "mbase_visited", Kind = SimCampaignTrigger.KindInt, IntValue = 1 },
                    new SimCampaignTrigger { Name = "calam_stage", Kind = SimCampaignTrigger.KindString, StringValue = "wait" },
                },
                Quests = new[]
                {
                    new SimCampaignQuest
                    {
                        QuestId = "toExit",
                        State = 1,
                        Subs = new[]
                        {
                            new SimCampaignQuestSub { SubId = "1", State = 2, Est = 1, Gived = 0, Invis = false },
                            new SimCampaignQuestSub { SubId = "2", State = 0, Est = 0, Gived = 1, Invis = true },
                        },
                    },
                },
            };
        }

        [Test]
        public void Codec_RoundTripsCampaignStateThroughTheEnvelope()
        {
            SimCampaignState sent = CampaignStateSample();
            byte[] payload = SimReplicationPayloadSerializer.Serialize(sent);
            byte[] bytes = PfeReplicationCodec.Encode(
                Envelope(SimReplicationMessageKind.CampaignState, payload));

            Assert.IsTrue(PfeReplicationCodec.TryDecode(bytes, out SimReplicationEnvelope received),
                "A CampaignState envelope must pass the wire admission rules.");
            Assert.AreEqual(SimReplicationMessageKind.CampaignState, received.Kind);

            SimCampaignState read = SimReplicationPayloadSerializer.ReadCampaignState(received.Payload);
            Assert.AreEqual(sent, read, "Full campaign state must round-trip field for field.");
        }

        [Test]
        public void Codec_RoundTripsCampaignFlagAndQuestPayloads()
        {
            var flag = new SimCampaignTrigger
            {
                Name = "dial_dialCalam2",
                Kind = SimCampaignTrigger.KindInt,
                IntValue = 1,
            };
            SimCampaignTrigger readFlag = SimReplicationPayloadSerializer.ReadCampaignTrigger(
                SimReplicationPayloadSerializer.Serialize(flag));
            Assert.AreEqual(flag, readFlag);

            var quest = new SimCampaignQuest
            {
                QuestId = "toExit",
                State = 2,
                Subs = new[]
                {
                    new SimCampaignQuestSub { SubId = "1", State = 2, Est = 4, Gived = 2, Invis = true },
                },
            };
            SimCampaignQuest readQuest = SimReplicationPayloadSerializer.ReadCampaignQuest(
                SimReplicationPayloadSerializer.Serialize(quest));
            Assert.AreEqual(quest, readQuest);

            // A kind-0 trigger is the delta "remove this flag": it must survive as unset.
            var removed = new SimCampaignTrigger { Name = "temp", Kind = SimCampaignTrigger.KindUnset };
            Assert.AreEqual(removed, SimReplicationPayloadSerializer.ReadCampaignTrigger(
                SimReplicationPayloadSerializer.Serialize(removed)));
        }

        [Test]
        public void CampaignPayloads_RefuseUnknownKindsTrailingBytesAndTruncation()
        {
            var unknown = new SimCampaignTrigger
            {
                Name = "bad",
                Kind = 99,
            };
            byte[] unknownBytes = SimReplicationPayloadSerializer.Serialize(unknown);
            Assert.Throws<System.IO.InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadCampaignTrigger(unknownBytes),
                "An unknown trigger value kind is a newer build's payload and must be refused.");

            byte[] good = SimReplicationPayloadSerializer.Serialize(CampaignStateSample());
            byte[] trailing = new byte[good.Length + 1];
            Array.Copy(good, trailing, good.Length);
            Assert.Throws<System.IO.InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadCampaignState(trailing),
                "The strict reader must refuse trailing bytes.");

            var half = new byte[good.Length / 2];
            Array.Copy(good, half, half.Length);
            Assert.Throws<System.IO.EndOfStreamException>(
                () => SimReplicationPayloadSerializer.ReadCampaignState(half),
                "A truncated campaign state must refuse rather than fabricate fields.");
        }

        // ── World contract ────────────────────────────────────────────────────────────

        private static PfeWorldContract Contract()
        {
            return new PfeWorldContract
            {
                Version = PfeWorldContractCodec.CurrentVersion,
                WorldSeed = 0x853c49e6748fea9bUL,
                RoomCount = 12,
                RoomSetHash = 0xDEADBEEFCAFEBABEUL,
                LandId = "surf",
                MissionId = "m_02",
                HasCheckpoint = true,
                CheckpointCode = "cp_3",
                Difficulty = 2,
                LandStage = 1,
                LandVisited = true,
                LandMbaseVisited = false,
                // SkipTraining (1) | LimitedInventory (32). A non-zero, non-uniform mask: a codec that
                // wrote or read the wrong offset would still produce 0 for a clean value, so the
                // fixture has to carry bits that can be seen to move.
                RuleFlags = 33,
                // A non-zero digest so the codec must actually carry 8 bytes; the compare tests
                // below replace it with 0 or a divergent value for the negative controls.
                ContentHash = 0x0123456789ABCDEFUL,
            };
        }

        [Test]
        public void WorldContract_RoundTripsEveryField()
        {
            Assert.IsTrue(PfeWorldContractCodec.TrySerialize(Contract(), out byte[] bytes, out string reason), reason);
            Assert.IsNotNull(bytes);

            Assert.IsTrue(PfeWorldContractCodec.TryDeserialize(bytes, out PfeWorldContract read, out reason), reason);

            Assert.AreEqual(Contract().WorldSeed, read.WorldSeed);
            Assert.AreEqual(12, read.RoomCount);
            Assert.AreEqual(0xDEADBEEFCAFEBABEUL, read.RoomSetHash);
            Assert.AreEqual("surf", read.LandId);
            Assert.AreEqual("m_02", read.MissionId);
            Assert.IsTrue(read.HasCheckpoint);
            Assert.AreEqual("cp_3", read.CheckpointCode);
            Assert.AreEqual(2, read.Difficulty);
            Assert.AreEqual(1, read.LandStage);
            Assert.IsTrue(read.LandVisited);
            Assert.IsFalse(read.LandMbaseVisited);
            Assert.AreEqual(33, read.RuleFlags,
                "the host's rule set must survive the contract — the client adopts it before comparing " +
                "worlds, and SkipTraining is what decides the start land");
            Assert.AreEqual(0x0123456789ABCDEFUL, read.ContentHash,
                "the interned content digest must survive the contract — the client compares it before " +
                "trusting a WeaponKey/DefinitionId ordinal");
        }

        [Test]
        public void WorldContract_RefusesToSendAnUnbuiltWorld()
        {
            PfeWorldContract contract = Contract();
            contract.RoomCount = 0;

            Assert.IsFalse(PfeWorldContractCodec.TrySerialize(contract, out byte[] bytes, out string reason),
                "A world with no rooms was serialised; the peer would compare against nothing.");
            Assert.IsNull(bytes);
            Assert.That(reason, Does.Contain("not built"));
        }

        [Test]
        public void WorldContract_RefusesATruncatedFrameWithAReason()
        {
            Assert.IsTrue(PfeWorldContractCodec.TrySerialize(Contract(), out byte[] bytes, out _));
            var half = new byte[bytes.Length / 2];
            Array.Copy(bytes, half, half.Length);

            Assert.IsFalse(PfeWorldContractCodec.TryDeserialize(half, out PfeWorldContract value, out string reason),
                "A truncated world contract was accepted.");
            Assert.IsNull(value);
            Assert.That(reason, Is.Not.EqualTo("none"), "A refusal must name why, or the overlay cannot report it.");
        }

        /// <summary>
        /// v5 is an append, so the bytes before <c>ContentHash</c> are exactly a v4 frame. The codec
        /// must refuse a v4 peer by version and a v5 frame whose trailing digest is missing by bounds,
        /// never misread either.
        /// </summary>
        [Test]
        public void WorldContract_RefusesV4FrameAndTruncatedV5ContentHash()
        {
            Assert.IsTrue(PfeWorldContractCodec.TrySerialize(Contract(), out byte[] v5, out _));

            var v4 = new byte[v5.Length - 8];
            Array.Copy(v5, v4, v4.Length);
            WriteInt32LittleEndian(v4, 4, 4);

            Assert.IsFalse(PfeWorldContractCodec.TryDeserialize(v4, out PfeWorldContract v4Value, out string v4Reason),
                "A v4 frame was accepted by the v5 codec.");
            Assert.IsNull(v4Value);
            Assert.That(v4Reason, Does.Contain("version"), "A v4 frame must be refused by version, not misread.");

            var truncated = new byte[v5.Length - 8];
            Array.Copy(v5, truncated, truncated.Length);

            Assert.IsFalse(PfeWorldContractCodec.TryDeserialize(truncated, out PfeWorldContract truncatedValue, out string reason),
                "A v5 frame missing its ContentHash tail was accepted.");
            Assert.IsNull(truncatedValue);
            Assert.That(reason, Does.Contain("content hash"),
                "The refusal must name the missing digest, or the overlay cannot report it.");
        }

        [Test]
        public void WorldContract_CompareContentHashPositiveAndNegativeControls()
        {
            PfeWorldContract host = Contract();
            PfeWorldContract local = Contract();

            Assert.AreEqual(PfeWorldVerdict.Match,
                PfeWorldContractRules.Compare(host, local, out _),
                "Matching non-zero digests must be a match.");

            local.ContentHash = 0xFFFFFFFFFFFFFFFFUL;
            Assert.AreEqual(PfeWorldVerdict.ContentMismatch,
                PfeWorldContractRules.Compare(host, local, out string reason),
                "Two different non-zero digests are a proven content divergence.");
            Assert.That(reason, Does.Contain("content digest"));
            Assert.That(reason, Does.Contain("0x0123456789ABCDEF"));
            Assert.That(reason, Does.Contain("0xFFFFFFFFFFFFFFFF"));
            Assert.IsFalse(PfeWorldContractRules.CanApplyHostState(PfeWorldVerdict.ContentMismatch),
                "Host snapshots must be blocked when interned tables disagree.");

            // 0 is the "not populated" sentinel, not a real digest. A default-constructed contract
            // (both 0) and a one-sided 0 must stay compatible, or an offline fixture / a still-loading
            // build would freeze a healthy session.
            host.ContentHash = 0UL;
            local.ContentHash = 0UL;
            Assert.AreEqual(PfeWorldVerdict.Match,
                PfeWorldContractRules.Compare(host, local, out _));

            host.ContentHash = 0x0123456789ABCDEFUL;
            local.ContentHash = 0UL;
            Assert.AreEqual(PfeWorldVerdict.Match,
                PfeWorldContractRules.Compare(host, local, out _),
                "A one-sided zero digest is unknown, not a proven mismatch.");
        }

        [Test]
        public void WorldContract_RetriesContentHashUntilLocalTablesLoad()
        {
            int cadence = PfeWorldContractRules.LocalWorldRetryTicks;

            PfeWorldContract host = Contract();
            PfeWorldContract local = Contract();
            local.ContentHash = 0UL;

            // Positive control: the host already knows its digest, the client does not. The comparison
            // reads Match (zero is "unknown"), so only this retry can ever learn the truth later.
            Assert.IsTrue(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.Match, cadence),
                "A host digest with a still-loading local digest must re-capture on the retry cadence, " +
                "or a genuine content divergence slips past the handshake silently.");

            // Off-cadence ticks are cheap: no capture, no comparison.
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.Match, cadence + 1),
                "An off-cadence tick must not re-capture.");

            // Once both digests are non-zero the handshake has resolved content for good.
            local.ContentHash = host.ContentHash;
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.Match, cadence),
                "A resolved pair of non-zero digests must not re-capture — that is steady-state cost for nothing.");

            // A host that has not populated its own tables cannot be compared against at all.
            host.ContentHash = 0UL;
            local.ContentHash = 0UL;
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.Match, cadence),
                "A zero host digest is unknown; re-capturing cannot resolve it.");

            // A terminal mismatch is final: re-capturing would only re-print the same refusal.
            host.ContentHash = Contract().ContentHash;
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.WorldMismatch, cadence),
                "A proven world mismatch must not be retried.");
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.ContentMismatch, cadence),
                "A proven content mismatch must not be retried.");

            // The existing "no local world" path is preserved by the new rule too.
            Assert.IsTrue(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.NoLocalWorld, cadence),
                "The new rule must subsume the original no-local-world retry.");
        }

        /// <summary>
        /// The whole late-content path as one flow: a still-loading client compares as Match (and asks
        /// to retry), then finishes loading a divergent table and the next comparison blocks host state.
        /// </summary>
        [Test]
        public void WorldContract_LateContentLoadEndsInAContentMismatch()
        {
            int cadence = PfeWorldContractRules.LocalWorldRetryTicks;

            PfeWorldContract host = Contract();
            PfeWorldContract local = Contract();
            local.ContentHash = 0UL;

            Assert.AreEqual(PfeWorldVerdict.Match,
                PfeWorldContractRules.Compare(host, local, out _),
                "A zero local digest is unknown, so the first comparison must not yet fail.");
            Assert.IsTrue(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.Match, cadence),
                "The first comparison must ask for a retry so the late load is observed.");

            // The client's tables finish loading — and they name a different content build.
            local.ContentHash = 0xFFFFFFFFFFFFFFFFUL;

            Assert.AreEqual(PfeWorldVerdict.ContentMismatch,
                PfeWorldContractRules.Compare(host, local, out string reason),
                "Once both digests are non-zero, a divergence must fail the handshake.");
            Assert.That(reason, Does.Contain("content digest"));
            Assert.IsFalse(PfeWorldContractRules.CanApplyHostState(PfeWorldVerdict.ContentMismatch),
                "Host snapshots must be blocked once the interned tables are proven to disagree.");
            Assert.IsFalse(
                PfeWorldContractRules.ShouldRetryContentHash(host, local, PfeWorldVerdict.ContentMismatch, cadence),
                "A terminal content mismatch must not be retried.");
        }

        [Test]
        public void ContentInternTable_ContentHashIsDeterministicAndCombineUsesZeroSentinel()
        {
            ContentInternTable forward = ContentInternTable.Build(new[] { "sniper", "pistol", "plasma" });
            ContentInternTable reversed = ContentInternTable.Build(new[] { "plasma", "pistol", "sniper" });

            Assert.AreEqual(forward.ContentHash, reversed.ContentHash,
                "The digest must not depend on registration order.");

            Assert.AreNotEqual(forward.ContentHash,
                ContentInternTable.Build(new[] { "sniper", "pistol", "plasma", "acidgr" }).ContentHash,
                "Adding a definition must move the digest.");
            Assert.AreNotEqual(forward.ContentHash,
                ContentInternTable.Build(new[] { "sniper", "pistol", "plasmaX" }).ContentHash,
                "Renaming a definition must move the digest.");

            Assert.AreEqual(0UL, ContentInternTable.Empty.ContentHash,
                "An empty table is the unconfigured sentinel, never a real digest.");

            ContentInternTable units = ContentInternTable.Build(new[] { "zombie", "skeleton" });
            ContentInternTable weapons = ContentInternTable.Build(new[] { "pistol" });

            Assert.AreEqual(0UL,
                ContentInternTable.CombineContentHash(ContentInternTable.Empty, ContentInternTable.Empty),
                "Both empty is the unconfigured sentinel.");
            Assert.AreNotEqual(0UL, ContentInternTable.CombineContentHash(units, weapons));
            Assert.AreEqual(ContentInternTable.CombineContentHash(units, weapons),
                ContentInternTable.CombineContentHash(units, weapons));
            Assert.AreNotEqual(ContentInternTable.CombineContentHash(units, weapons),
                ContentInternTable.CombineContentHash(ContentInternTable.Build(new[] { "zombie" }), weapons),
                "A unit-table change must move the combined digest.");
        }

        private static void WriteInt32LittleEndian(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
    }

    [TestFixture]
    public class PfeRemoteProjectileRulesTests
    {
        private const float SimDt = 1f / 30f;

        [Test]
        public void Constants_MatchTheSnapshotCadenceAndExtrapolationBudget()
        {
            Assert.That(PfeRemoteProjectileRules.DefaultSampleWindowSeconds,
                Is.EqualTo(2f / 30f).Within(1e-6f));
            Assert.That(PfeRemoteProjectileRules.MinSampleWindowSeconds,
                Is.EqualTo(1f / 30f).Within(1e-6f));
            Assert.That(PfeRemoteProjectileRules.MaxSampleWindowSeconds,
                Is.EqualTo(0.20f).Within(1e-6f));
            Assert.That(PfeRemoteProjectileRules.MaxExtrapolationSeconds,
                Is.EqualTo(0.12f).Within(1e-6f));
        }

        [Test]
        public void ComputeSampleWindowSeconds_UsesTickDeltaWhenValid()
        {
            float window = PfeRemoteProjectileRules.ComputeSampleWindowSeconds(10L, 12L, SimDt);
            Assert.That(window, Is.EqualTo(2f / 30f).Within(1e-5f),
                "Two sim ticks between 15 Hz snapshots is one 66.7 ms window.");
        }

        [Test]
        public void ComputeSampleWindowSeconds_ClampsToMinAndMaxBounds()
        {
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(10L, 11L, 0.001f),
                Is.EqualTo(PfeRemoteProjectileRules.MinSampleWindowSeconds).Within(1e-6f),
                "Tiny tick deltas must not shrink the window below one sim tick.");
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(10L, 1000L, SimDt),
                Is.EqualTo(PfeRemoteProjectileRules.MaxSampleWindowSeconds).Within(1e-6f),
                "A long tick gap must not open an unbounded interpolation window.");
        }

        [Test]
        public void ComputeSampleWindowSeconds_FallsBackToDefaultOnInvalidInputs()
        {
            float fallback = PfeRemoteProjectileRules.DefaultSampleWindowSeconds;

            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(0L, 12L, SimDt),
                Is.EqualTo(fallback).Within(1e-6f), "Tick 0 is the no-previous-tick sentinel.");
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(12L, 12L, SimDt),
                Is.EqualTo(fallback).Within(1e-6f), "Equal ticks have no elapsed interval.");
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(12L, 10L, SimDt),
                Is.EqualTo(fallback).Within(1e-6f), "A backwards tick delta is not a window.");
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(10L, 12L, 0f),
                Is.EqualTo(fallback).Within(1e-6f), "Zero sim dt cannot produce a duration.");
            Assert.That(PfeRemoteProjectileRules.ComputeSampleWindowSeconds(10L, 12L, -SimDt),
                Is.EqualTo(fallback).Within(1e-6f), "Negative sim dt cannot produce a duration.");
        }

        [Test]
        public void EvaluatePosition_FirstSampleIntegratesVelocityAndAcceleration()
        {
            PfeRemoteProjectileRules.EvaluatePosition(
                0f, 0f, 100f, 200f,
                300f, -150f, 60f, 30f,
                0.05f, PfeRemoteProjectileRules.DefaultSampleWindowSeconds,
                isImpacting: false, hasMultipleSamples: false,
                out float px, out float py);

            Assert.That(px, Is.EqualTo(100f + 300f * 0.05f + 0.5f * 60f * 0.05f * 0.05f).Within(1e-4f));
            Assert.That(py, Is.EqualTo(200f - 150f * 0.05f + 0.5f * 30f * 0.05f * 0.05f).Within(1e-4f),
                "First-sample ballistic motion must be visible immediately, not frozen at the spawn point.");
        }

        [Test]
        public void EvaluatePosition_FirstSampleClampsExtrapolationHorizon()
        {
            const float vx = 300f;
            const float ax = 60f;

            PfeRemoteProjectileRules.EvaluatePosition(
                0f, 0f, 100f, 0f, vx, 0f, ax, 0f,
                5f, PfeRemoteProjectileRules.DefaultSampleWindowSeconds,
                isImpacting: false, hasMultipleSamples: false,
                out float clampedPx, out float _);

            float max = PfeRemoteProjectileRules.MaxExtrapolationSeconds;
            float expected = 100f + vx * max + 0.5f * ax * max * max;
            Assert.That(clampedPx, Is.EqualTo(expected).Within(1e-3f),
                "A lost sample must stop dead-reckoning at the bounded extrapolation horizon.");
        }

        [Test]
        public void EvaluatePosition_FirstSampleNegativeElapsedStaysAtTarget()
        {
            PfeRemoteProjectileRules.EvaluatePosition(
                99f, 99f, 100f, 200f, 300f, -150f, 60f, 30f,
                -1f, PfeRemoteProjectileRules.DefaultSampleWindowSeconds,
                isImpacting: false, hasMultipleSamples: false,
                out float px, out float py);

            Assert.That(px, Is.EqualTo(100f).Within(1e-5f));
            Assert.That(py, Is.EqualTo(200f).Within(1e-5f));
        }

        [Test]
        public void EvaluatePosition_MultiSampleInterpolatesAndExtrapolatesFromTickWindow()
        {
            float window = PfeRemoteProjectileRules.ComputeSampleWindowSeconds(30L, 32L, SimDt);
            Assert.That(window, Is.EqualTo(2f / 30f).Within(1e-5f));

            PfeRemoteProjectileRules.EvaluatePosition(
                0f, 0f, 100f, 50f, 0f, 0f, 0f, 0f,
                0f, window, isImpacting: false, hasMultipleSamples: true,
                out float startPx, out float startPy);
            Assert.That(startPx, Is.EqualTo(0f).Within(1e-5f));
            Assert.That(startPy, Is.EqualTo(0f).Within(1e-5f));

            PfeRemoteProjectileRules.EvaluatePosition(
                0f, 0f, 100f, 50f, 0f, 0f, 0f, 0f,
                window * 0.5f, window, isImpacting: false, hasMultipleSamples: true,
                out float midPx, out float midPy);
            Assert.That(midPx, Is.EqualTo(50f).Within(1e-4f));
            Assert.That(midPy, Is.EqualTo(25f).Within(1e-4f));

            PfeRemoteProjectileRules.EvaluatePosition(
                0f, 0f, 100f, 50f, 0f, 0f, 0f, 0f,
                window, window, isImpacting: false, hasMultipleSamples: true,
                out float endPx, out float endPy);
            Assert.That(endPx, Is.EqualTo(100f).Within(1e-4f));
            Assert.That(endPy, Is.EqualTo(50f).Within(1e-4f));
        }

        [Test]
        public void EvaluatePosition_MultiSampleKeepsVelocityDuringWindow()
        {
            const float window = 2f / 30f;
            const float targetPx = 100f;
            const float vx = 300f;
            const float ax = 60f;
            const float elapsed = 0.05f;

            PfeRemoteProjectileRules.EvaluatePosition(
                targetPx, 0f, targetPx, 0f, vx, 0f, ax, 0f,
                elapsed, window, isImpacting: false, hasMultipleSamples: true,
                out float px, out float _);

            float expected = targetPx + vx * elapsed + 0.5f * ax * elapsed * elapsed;
            Assert.That(px, Is.EqualTo(expected).Within(1e-3f),
                "When prev and target coincide after extrapolation, the buffer must keep moving kinematically.");
        }

        [Test]
        public void EvaluatePosition_MultiSampleDecaysPositionErrorAcrossWindow()
        {
            const float window = 2f / 30f;
            const float targetPx = 100f;
            const float prevPx = 200f;

            PfeRemoteProjectileRules.EvaluatePosition(
                prevPx, 0f, targetPx, 0f, 0f, 0f, 0f, 0f,
                window * 0.5f, window, isImpacting: false, hasMultipleSamples: true,
                out float midPx, out float _);
            Assert.That(midPx, Is.EqualTo(150f).Within(1e-4f));

            PfeRemoteProjectileRules.EvaluatePosition(
                prevPx, 0f, targetPx, 0f, 0f, 0f, 0f, 0f,
                window, window, isImpacting: false, hasMultipleSamples: true,
                out float endPx, out float _);
            Assert.That(endPx, Is.EqualTo(100f).Within(1e-4f));
        }

        [Test]
        public void EvaluatePosition_MultiSampleContinuesSmoothlyAfterWindowAndClamps()
        {
            float window = PfeRemoteProjectileRules.ComputeSampleWindowSeconds(30L, 32L, SimDt);
            const float targetPx = 100f;
            const float vx = 300f;
            const float ax = 60f;

            PfeRemoteProjectileRules.EvaluatePosition(
                200f, 0f, targetPx, 0f, vx, 0f, ax, 0f,
                window, window, isImpacting: false, hasMultipleSamples: true,
                out float atWindowPx, out float _);
            PfeRemoteProjectileRules.EvaluatePosition(
                200f, 0f, targetPx, 0f, vx, 0f, ax, 0f,
                window + 1e-5f, window, isImpacting: false, hasMultipleSamples: true,
                out float justAfterPx, out float _);
            Assert.That(justAfterPx, Is.EqualTo(atWindowPx).Within(1e-2f),
                "Post-window extrapolation must join the interpolation window continuously.");

            float extra = 0.06f;
            PfeRemoteProjectileRules.EvaluatePosition(
                200f, 0f, targetPx, 0f, vx, 0f, ax, 0f,
                window + extra, window, isImpacting: false, hasMultipleSamples: true,
                out float continuedPx, out float _);
            float total = window + extra;
            float expectedContinued = targetPx + vx * total + 0.5f * ax * total * total;
            Assert.That(continuedPx, Is.EqualTo(expectedContinued).Within(1e-3f),
                "After the window, the bullet must continue along the sample velocity instead of stalling.");

            PfeRemoteProjectileRules.EvaluatePosition(
                200f, 0f, targetPx, 0f, vx, 0f, ax, 0f,
                window + 5f, window, isImpacting: false, hasMultipleSamples: true,
                out float clampedPx, out float _);
            float maxTotal = window + PfeRemoteProjectileRules.MaxExtrapolationSeconds;
            float expectedClamped = targetPx + vx * maxTotal + 0.5f * ax * maxTotal * maxTotal;
            Assert.That(clampedPx, Is.EqualTo(expectedClamped).Within(1e-3f),
                "Dead reckoning after the window must still be bounded by MaxExtrapolationSeconds.");
            Assert.That(continuedPx, Is.GreaterThan(atWindowPx),
                "The post-window path must keep advancing, not freeze at the window boundary.");
        }

        [Test]
        public void EvaluatePosition_ImpactEasesToTargetAndStops()
        {
            const float window = 2f / 30f;

            PfeRemoteProjectileRules.EvaluatePosition(
                10f, 0f, 100f, 0f, 5000f, 2000f, 1000f, 500f,
                window * 0.5f, window, isImpacting: true, hasMultipleSamples: true,
                out float midPx, out float _);
            Assert.That(midPx, Is.EqualTo(55f).Within(1e-4f),
                "An impacting round eases toward the impact point during its window.");

            PfeRemoteProjectileRules.EvaluatePosition(
                10f, 0f, 100f, 0f, 5000f, 2000f, 1000f, 500f,
                window, window, isImpacting: true, hasMultipleSamples: true,
                out float endPx, out float endPy);
            Assert.That(endPx, Is.EqualTo(100f).Within(1e-4f));
            Assert.That(endPy, Is.EqualTo(0f).Within(1e-4f));

            PfeRemoteProjectileRules.EvaluatePosition(
                10f, 0f, 100f, 0f, 5000f, 2000f, 1000f, 500f,
                5f, window, isImpacting: true, hasMultipleSamples: true,
                out float heldPx, out float heldPy);
            Assert.That(heldPx, Is.EqualTo(100f).Within(1e-4f),
                "An impacting round must never extrapolate past its impact point.");
            Assert.That(heldPy, Is.EqualTo(0f).Within(1e-4f));
        }

        [Test]
        public void EvaluatePosition_FirstSampleImpactingStopsAtTarget()
        {
            PfeRemoteProjectileRules.EvaluatePosition(
                100f, 50f, 100f, 50f, 5000f, 2000f, 1000f, 500f,
                1f, PfeRemoteProjectileRules.DefaultSampleWindowSeconds,
                isImpacting: true, hasMultipleSamples: false,
                out float px, out float py);

            Assert.That(px, Is.EqualTo(100f).Within(1e-4f));
            Assert.That(py, Is.EqualTo(50f).Within(1e-4f));
        }
    }
}
