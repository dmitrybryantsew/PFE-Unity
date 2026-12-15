using System;
using System.IO;

namespace PFE.Sim.Replication
{
    /// <summary>The messages the transport-neutral replication loop exchanges.</summary>
    public enum SimReplicationMessageKind : byte
    {
        None = 0,
        JoinRequest = 1,
        JoinAccept = 2,
        JoinReject = 3,
        BaselineChunk = 4,
        Snapshot = 5,
        SnapshotAck = 6,
        InterestUpdate = 7,
        /// <summary>
        /// Phase 5: client → host, a redundant last-N window of <c>PlayerCommand</c>s. This is the
        /// first message kind that carries *intent* rather than state, which is why admitting it bumps
        /// the protocol version: a v4 peer silently ignores the kind while still believing it is in
        /// the same session.
        /// </summary>
        PlayerCommandBatch = 8,
        /// <summary>
        /// Client → host: the local player crossed into another room (door, edge, Z layer or prob
        /// entry). The host simulates the peer's body, and a room change is a discontinuous
        /// teleport the command stream cannot express — intents alone would leave the host body
        /// walking against the old room's wall forever. Carries the target room id and the
        /// arrival position in world pixels so both sides place the body at the same spot.
        /// Admitted on the same ordered per-peer channel as acks, interest and commands.
        /// </summary>
        PeerRoomTransition = 9,
        /// <summary>Client → host (reliable): request to collect a host-authoritative floor drop.</summary>
        TakeDropRequest = 10,
        /// <summary>Client → host (reliable): request to spawn a dropped item/weapon from client inventory.</summary>
        DropItemRequest = 11,
        /// <summary>Host → client (reliable): atomic grant of a collected drop to the winning peer's inventory.</summary>
        GrantItem = 12,
        /// <summary>Host → client (reliable): procedural land expansion triggered by any player entering a frontier room.</summary>
        LandExpansion = 13,
        /// <summary>Host → client (reliable): host-coordinated land transition / bootstrap alignment.</summary>
        LandTransition = 14,
        /// <summary>Host → client (reliable): a remote peer disconnected so clients can remove its avatar.</summary>
        PeerLeft = 15,
        /// <summary>Client → host (unreliable): lightweight liveness ping so idle/paused WAN peers don't time out.</summary>
        Heartbeat = 16,
        /// <summary>
        /// Client → host (reliable): the peer's character as the host must simulate it — level, xp, the
        /// organ ceilings, skills, perks, and what they own.
        ///
        /// <para>Without it a peer body on the host is <c>new UnitStats()</c>: 100 hp, no armour, no
        /// perks, and a weapon mount that cannot spend ammo because the ammo lives on another machine.
        /// Sent on join and again whenever the sheet changes; see <see cref="SimPeerLoadout"/> for why
        /// it carries inputs rather than derived stats.</para>
        /// </summary>
        PeerLoadout = 17,
        /// <summary>
        /// Host → client (reliable): one script presentation call — a dialogue row, the message banner,
        /// the control lock, a blackout, a camera turn.
        ///
        /// <para><b>Why this kind had to exist.</b> Scripts are host-only now, because they mutate
        /// campaign state. But a script is also how a cutscene <i>speaks</i>: gating the interpreter
        /// without replicating its output left a client watching a silent, frozen, input-locked
        /// cutscene. This kind is the presentation half of that split — it carries no state, only "put
        /// this on screen", so it is safe to replay on every peer.</para>
        /// </summary>
        ScriptPresentation = 18,
        /// <summary>
        /// Host → client (reliable): the host's full campaign state — land/mission/checkpoint, the
        /// trigger table, quest progress and per-land runtime state. Sent with every baseline so a
        /// joiner never starts from default flags, and re-sent when the campaign identity changes.
        /// </summary>
        CampaignState = 19,
        /// <summary>Host → client (reliable): one story-trigger write (or unset/removal).</summary>
        CampaignFlag = 20,
        /// <summary>Host → client (reliable): one quest's runtime state, replaced wholesale.</summary>
        CampaignQuest = 21,
    }

    /// <summary>Why a join was refused. There is deliberately no "accepted anyway" member.</summary>
    public enum SimJoinRejectReason : byte
    {
        None = 0,
        IncompatibleProtocol = 1,
        AlreadyJoined = 2,
        /// <summary>
        /// Phase 5: the host ran out of controller slots. A peer id above <c>byte.MaxValue</c> cannot
        /// own a <c>PlayerCommand.SlotIndex</c>, so admitting it would create a peer that can receive
        /// state but can never send intent — indistinguishable from an idle player. Refuse at the
        /// handshake instead.
        /// </summary>
        NoControllerSlot = 3,
    }

    /// <summary>
    /// Phase 4 (F-11): the one version a peer must agree on before a single byte of state is read.
    ///
    /// <para><b>Why the snapshot codec's version, not a new constant.</b> Two numbers that must move
    /// together would drift: a handshake that says "v4" while the payload is encoded as v5 is exactly
    /// the incompatible peer the handshake exists to refuse. The replication protocol <i>is</i> the
    /// snapshot protocol, so it names the same constant.</para>
    ///
    /// <para><b>Why nothing here names a transport.</b> FishNet (or any other stack) enters later as a
    /// <see cref="ISimReplicationWire"/> implementation in the view assembly. These rules are pure C#
    /// so the offline wall can execute a whole host → wire → client → ack → host loop with no socket,
    /// no package and no <c>MonoBehaviour</c>.</para>
    /// </summary>
    public static class SimReplicationProtocolRules
    {
        public const uint CurrentProtocolVersion = State.SimSnapshotSerializer.CurrentProtocolVersion;

        /// <summary>
        /// The highest kind this build understands — <b>the one place the wire's kind range is
        /// declared</b>.
        ///
        /// <para><b>Why a constant and not a literal at the admission site.</b> The transport
        /// boundary used to hard-code <c>kind &lt;= PeerRoomTransition</c>. Every v11 kind was then
        /// admitted by the pure endpoint and silently dropped by the adapter before it got there:
        /// the host counted a refused envelope, the client never saw a grant, and nothing in the
        /// overlay said "the wire refused a message the protocol defines". Adding a kind now means
        /// touching the enum and this line — and the enum's last member <i>is</i> this line, so the
        /// two cannot disagree.</para>
        /// </summary>
        public const SimReplicationMessageKind HighestKnownKind = SimReplicationMessageKind.CampaignQuest;

        /// <summary>Whether a kind is one this build defines. Used by the transport boundary
        /// before a payload is interpreted.</summary>
        public static bool IsKnownKind(SimReplicationMessageKind kind)
        {
            return kind >= SimReplicationMessageKind.JoinRequest && kind <= HighestKnownKind;
        }

        /// <summary>
        /// Whether a kind is allowed to carry a zero-length payload.
        ///
        /// <para><b>Why this exists.</b> Admissibility used to require <c>Payload.Length &gt; 0</c>
        /// for every kind. That is the right rule for anything that names a session, a room or an
        /// item — an empty body there is a truncated packet — but <see cref="SimReplicationMessageKind.Heartbeat"/>
        /// is a pure liveness ping whose whole meaning is "I am still here", and it deliberately
        /// carries nothing. The blanket rule made the heartbeat un-sendable: the sender incremented
        /// its counter, the receiver refused the datagram, and an idle peer timed out anyway.</para>
        /// </summary>
        public static bool AllowsEmptyPayload(SimReplicationMessageKind kind)
        {
            return kind == SimReplicationMessageKind.Heartbeat;
        }

        private const byte Magic0 = (byte)'P';
        private const byte Magic1 = (byte)'F';
        private const byte Magic2 = (byte)'E';
        private const byte Magic3 = (byte)'R';

        /// <summary>
        /// The envelope sequence's successor. Envelope ordering is wrap-safe and per-sender, and is
        /// deliberately separate from <c>SimSnapshot.SnapshotSequence</c>: one reliable envelope can
        /// carry a baseline chunk, which is not a snapshot at all.
        /// </summary>
        public static uint NextEnvelopeSequence(uint current)
        {
            return unchecked(current + 1);
        }

        /// <summary>
        /// Whether an ordered envelope may be delivered. Duplicate and out-of-order deliveries are
        /// refused rather than applied twice, because a re-delivered ack must not trim the journal
        /// twice and a re-delivered snapshot must not overwrite a newer one.
        /// </summary>
        public static bool AcceptEnvelope(uint incoming, uint current)
        {
            return State.SimStalenessRules.IsNewer(incoming, current);
        }

        /// <summary>True when a peer's declared protocol can be admitted before any payload is read.</summary>
        public static bool IsCompatible(uint protocolVersion)
        {
            return protocolVersion == CurrentProtocolVersion;
        }

        /// <summary>
        /// FNV-1a 64 over the payload bytes. Used to prove that reassembled baseline chunks are the
        /// bytes the host split, rather than merely the right number of bytes.
        /// </summary>
        public static ulong ComputePayloadHash(byte[] payload)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                if (payload == null) return hash;
                for (int i = 0; i < payload.Length; i++)
                {
                    hash ^= payload[i];
                    hash *= 1099511628211UL;
                }
                return hash;
            }
        }

        public static void WriteMagic(BinaryWriter writer)
        {
            writer.Write(Magic0);
            writer.Write(Magic1);
            writer.Write(Magic2);
            writer.Write(Magic3);
        }

        public static void ReadMagic(BinaryReader reader)
        {
            byte a = reader.ReadByte();
            byte b = reader.ReadByte();
            byte c = reader.ReadByte();
            byte d = reader.ReadByte();
            if (a != Magic0 || b != Magic1 || c != Magic2 || d != Magic3)
            {
                throw new InvalidDataException("Not a PFE replication envelope (bad magic).");
            }
        }
    }

    /// <summary>
    /// The whole wire shape. One struct, one <c>Send</c> seam, no transport type.
    ///
    /// <para><b>Why <c>SessionId</c> is in the envelope and not just the join reply.</b> A peer that
    /// disconnected and reconnected owns a new session. A late packet from the old session must be
    /// refused by value, not by a connection handle the Sim layer does not have — this is the only
    /// place a pure endpoint can tell "this host session" from "the previous one".</para>
    ///
    /// <para><b>Why <c>Kind</c> precedes the payload.</b> A receiver can refuse a snapshot that arrives
    /// before a join accept without deserializing a snapshot. F-11's ordering rule (later reliable
    /// events follow the baseline's final chunk) is a rule about kinds, and kinds live here.</para>
    /// </summary>
    [Serializable]
    public struct SimReplicationEnvelope : IEquatable<SimReplicationEnvelope>
    {
        public uint ProtocolVersion;
        public ulong SessionId;
        public uint PeerId;
        public SimReplicationMessageKind Kind;
        public uint Sequence;
        public byte[] Payload;

        public readonly void WriteTo(BinaryWriter writer)
        {
            SimReplicationProtocolRules.WriteMagic(writer);
            writer.Write(ProtocolVersion);
            writer.Write(SessionId);
            writer.Write(PeerId);
            writer.Write((byte)Kind);
            writer.Write(Sequence);

            byte[] payload = Payload;
            writer.Write(payload?.Length ?? 0);
            if (payload != null) writer.Write(payload);
        }

        public static SimReplicationEnvelope ReadFrom(BinaryReader reader)
        {
            SimReplicationProtocolRules.ReadMagic(reader);

            uint version = reader.ReadUInt32();
            if (!SimReplicationProtocolRules.IsCompatible(version))
            {
                throw new InvalidDataException(
                    "Unsupported replication protocol version " + version + "; this endpoint reads " +
                    SimReplicationProtocolRules.CurrentProtocolVersion + ".");
            }

            ulong session = reader.ReadUInt64();
            uint peer = reader.ReadUInt32();
            byte kind = reader.ReadByte();
            uint sequence = reader.ReadUInt32();

            int length = reader.ReadInt32();
            if (length < 0) throw new InvalidDataException("Negative envelope payload length.");
            byte[] payload = reader.ReadBytes(length);
            if (payload.Length != length)
            {
                throw new EndOfStreamException("Truncated envelope payload.");
            }

            return new SimReplicationEnvelope
            {
                ProtocolVersion = version,
                SessionId = session,
                PeerId = peer,
                Kind = (SimReplicationMessageKind)kind,
                Sequence = sequence,
                Payload = payload,
            };
        }

        public readonly bool Equals(SimReplicationEnvelope other)
        {
            if (ProtocolVersion != other.ProtocolVersion || SessionId != other.SessionId
                || PeerId != other.PeerId || Kind != other.Kind || Sequence != other.Sequence)
            {
                return false;
            }

            byte[] a = Payload;
            byte[] b = other.Payload;
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        public override readonly bool Equals(object obj) => obj is SimReplicationEnvelope other && Equals(other);

        public override readonly int GetHashCode()
        {
            unchecked
            {
                int hash = (int)ProtocolVersion;
                hash = (hash * 397) ^ SessionId.GetHashCode();
                hash = (hash * 397) ^ (int)PeerId;
                hash = (hash * 397) ^ (int)Kind;
                hash = (hash * 397) ^ (int)Sequence;
                hash = (hash * 397) ^ (Payload?.Length ?? 0);
                return hash;
            }
        }
    }

    /// <summary>
    /// Strict byte codec for <see cref="SimReplicationEnvelope"/>. A transport hands over bytes; this
    /// is the last point at which a malformed or incompatible packet can be refused before an endpoint
    /// interprets it.
    /// </summary>
    public static class SimReplicationEnvelopeSerializer
    {
        // Per-thread reusable writer state: Serialize is called on the outgoing packet path many
        // times per second, and allocating a fresh MemoryStream + BinaryWriter per call was a steady
        // source of GC pressure. [ThreadStatic] keeps the pooled instances thread-confined without
        // any lock; the writers are never disposed, only rewound.
        [ThreadStatic]
        private static MemoryStream _serializeStream;

        [ThreadStatic]
        private static BinaryWriter _serializeWriter;

        /// <summary>
        /// Serializes <paramref name="envelope"/> into <paramref name="buffer"/> and returns the
        /// byte count written. Nothing is allocated: the writer state is thread-pooled and the
        /// bytes are copied straight out of it. Rent the buffer from <c>ArrayPool&lt;byte&gt;</c>
        /// on hot send paths; the returned count, not the buffer length, is the payload length.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is null.</exception>
        /// <exception cref="ArgumentException">The buffer is too small for the envelope.</exception>
        public static int WriteTo(in SimReplicationEnvelope envelope, byte[] buffer)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));

            MemoryStream stream = RentPooled(out BinaryWriter writer);
            envelope.WriteTo(writer);
            writer.Flush();
            if (stream.Length > buffer.Length)
            {
                throw new ArgumentException(
                    $"Buffer of {buffer.Length} bytes is too small for a {stream.Length}-byte " +
                    "envelope.", nameof(buffer));
            }
            Buffer.BlockCopy(stream.GetBuffer(), 0, buffer, 0, (int)stream.Length);
            return (int)stream.Length;
        }

        public static byte[] Serialize(in SimReplicationEnvelope envelope)
        {
            // The byte[] overload keeps its exact contract (the transport takes ownership of the
            // returned array); internally it is the same pooled path plus the one exact-size copy
            // a byte[] return requires.
            MemoryStream stream = RentPooled(out BinaryWriter writer);
            envelope.WriteTo(writer);
            writer.Flush();
            return stream.ToArray();
        }

        private static MemoryStream RentPooled(out BinaryWriter writer)
        {
            MemoryStream stream = _serializeStream;
            if (stream == null)
            {
                stream = new MemoryStream();
                _serializeStream = stream;
                _serializeWriter = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            }
            BinaryWriter pooled = _serializeWriter;
            stream.Position = 0;
            stream.SetLength(0);
            writer = pooled;
            return stream;
        }

        public static SimReplicationEnvelope Deserialize(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));

            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                SimReplicationEnvelope envelope = SimReplicationEnvelope.ReadFrom(reader);
                if (stream.Position != stream.Length)
                {
                    throw new InvalidDataException("Trailing bytes after replication envelope.");
                }
                return envelope;
            }
        }
    }
}
