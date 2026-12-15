using System;
using System.IO;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// The wire form of a peer's interest. Kept as hashes, not room ids: the pure layer has no content
    /// table and §9 already collapsed room identity to <c>RoomHash</c>.
    /// </summary>
    internal static class SimInterestPayload
    {
        public static void WriteTo(BinaryWriter writer, ulong localRoomHash, ulong[] adjacent)
        {
            writer.Write(localRoomHash);
            ulong[] rooms = adjacent;
            writer.Write(rooms?.Length ?? 0);
            if (rooms == null) return;
            for (int i = 0; i < rooms.Length; i++) writer.Write(rooms[i]);
        }

        public static void ReadFrom(BinaryReader reader, out ulong localRoomHash, out ulong[] adjacent)
        {
            localRoomHash = reader.ReadUInt64();
            int count = reader.ReadInt32();
            if (count < 0 || count > 4096) throw new InvalidDataException("Absurd interest room count.");
            adjacent = new ulong[count];
            for (int i = 0; i < count; i++) adjacent[i] = reader.ReadUInt64();
        }

        public static SimPeerInterest ToInterest(ulong localRoomHash, ulong[] adjacent)
        {
            return new SimPeerInterest(localRoomHash, adjacent);
        }
    }

    /// <summary>
    /// Client → host. The nonce is per attempt, so a retried join is not a new session. The peer
    /// declares its local + adjacent rooms here, because the host cannot filter a peer it knows
    /// nothing about and a default "send everything" would silently defeat interest management.
    /// </summary>
    [Serializable]
    public struct SimJoinRequest : IEquatable<SimJoinRequest>
    {
        public uint ProtocolVersion;
        public ulong ClientNonce;
        public ulong LocalRoomHash;
        public ulong[] AdjacentRoomHashes;

        public SimJoinRequest(uint protocolVersion, ulong clientNonce, SimPeerInterest interest)
        {
            ProtocolVersion = protocolVersion;
            ClientNonce = clientNonce;
            LocalRoomHash = interest?.LocalRoomHash ?? 0UL;
            AdjacentRoomHashes = interest?.ToArray() ?? Array.Empty<ulong>();
        }

        public readonly SimPeerInterest ToInterest() =>
            SimInterestPayload.ToInterest(LocalRoomHash, AdjacentRoomHashes);

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(ProtocolVersion);
            writer.Write(ClientNonce);
            SimInterestPayload.WriteTo(writer, LocalRoomHash, AdjacentRoomHashes);
        }

        public static SimJoinRequest ReadFrom(BinaryReader reader)
        {
            uint version = reader.ReadUInt32();
            ulong nonce = reader.ReadUInt64();
            ulong local;
            ulong[] adjacent;
            SimInterestPayload.ReadFrom(reader, out local, out adjacent);
            return new SimJoinRequest
            {
                ProtocolVersion = version,
                ClientNonce = nonce,
                LocalRoomHash = local,
                AdjacentRoomHashes = adjacent,
            };
        }

        public readonly bool Equals(SimJoinRequest other) =>
            ProtocolVersion == other.ProtocolVersion && ClientNonce == other.ClientNonce
            && LocalRoomHash == other.LocalRoomHash;
        public override readonly bool Equals(object obj) => obj is SimJoinRequest other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked((int)ProtocolVersion * 397 ^ ClientNonce.GetHashCode());
    }

    /// <summary>
    /// Client → host when the peer's room graph changes. An added room is a reliable lifetime change
    /// (<see cref="SimReplicationInterestRules.RequiresNewLifetime"/>): the peer has no history there,
    /// so the host re-sends a full baseline rather than a delta against rooms it never saw.
    /// </summary>
    [Serializable]
    public struct SimInterestUpdate : IEquatable<SimInterestUpdate>
    {
        public ulong LocalRoomHash;
        public ulong[] AdjacentRoomHashes;

        public SimInterestUpdate(SimPeerInterest interest)
        {
            LocalRoomHash = interest?.LocalRoomHash ?? 0UL;
            AdjacentRoomHashes = interest?.ToArray() ?? Array.Empty<ulong>();
        }

        public readonly SimPeerInterest ToInterest() =>
            SimInterestPayload.ToInterest(LocalRoomHash, AdjacentRoomHashes);

        public readonly void WriteTo(BinaryWriter writer)
        {
            SimInterestPayload.WriteTo(writer, LocalRoomHash, AdjacentRoomHashes);
        }

        public static SimInterestUpdate ReadFrom(BinaryReader reader)
        {
            ulong local;
            ulong[] adjacent;
            SimInterestPayload.ReadFrom(reader, out local, out adjacent);
            return new SimInterestUpdate
            {
                LocalRoomHash = local,
                AdjacentRoomHashes = adjacent,
            };
        }

        public readonly bool Equals(SimInterestUpdate other) => LocalRoomHash == other.LocalRoomHash;
        public override readonly bool Equals(object obj) => obj is SimInterestUpdate other && Equals(other);
        public override readonly int GetHashCode() => LocalRoomHash.GetHashCode();
    }

    /// <summary>
    /// Host → client. <c>SessionId</c> is host-owned: the client cannot invent a session it then
    /// accepts packets from. <c>WorldRevision</c> names the peer's first reliable lifetime.
    /// </summary>
    [Serializable]
    public struct SimJoinAccept : IEquatable<SimJoinAccept>
    {
        public ulong SessionId;
        public uint PeerId;
        public uint ProtocolVersion;
        public long WorldRevision;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(SessionId);
            writer.Write(PeerId);
            writer.Write(ProtocolVersion);
            writer.Write(WorldRevision);
        }

        public static SimJoinAccept ReadFrom(BinaryReader reader)
        {
            return new SimJoinAccept
            {
                SessionId = reader.ReadUInt64(),
                PeerId = reader.ReadUInt32(),
                ProtocolVersion = reader.ReadUInt32(),
                WorldRevision = reader.ReadInt64(),
            };
        }

        public readonly bool Equals(SimJoinAccept other) =>
            SessionId == other.SessionId && PeerId == other.PeerId
            && ProtocolVersion == other.ProtocolVersion && WorldRevision == other.WorldRevision;
        public override readonly bool Equals(object obj) => obj is SimJoinAccept other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(SessionId.GetHashCode() * 397 ^ (int)PeerId * 31 ^ (int)WorldRevision);
    }

    [Serializable]
    public struct SimJoinReject : IEquatable<SimJoinReject>
    {
        public SimJoinRejectReason Reason;
        public uint ExpectedProtocolVersion;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write((byte)Reason);
            writer.Write(ExpectedProtocolVersion);
        }

        public static SimJoinReject ReadFrom(BinaryReader reader)
        {
            return new SimJoinReject
            {
                Reason = (SimJoinRejectReason)reader.ReadByte(),
                ExpectedProtocolVersion = reader.ReadUInt32(),
            };
        }

        public readonly bool Equals(SimJoinReject other) =>
            Reason == other.Reason && ExpectedProtocolVersion == other.ExpectedProtocolVersion;
        public override readonly bool Equals(object obj) => obj is SimJoinReject other && Equals(other);
        public override readonly int GetHashCode() => unchecked((int)Reason * 397 ^ (int)ExpectedProtocolVersion);
    }

    /// <summary>
    /// F-11's <c>WorldPartMessage { total, offset, data }</c> in pure form. Indexed rather than
    /// streamed, so a duplicate chunk is idempotent and a chunk delivered after a later one still
    /// lands in its own slot.
    /// </summary>
    [Serializable]
    public struct SimBaselineChunk : IEquatable<SimBaselineChunk>
    {
        public long WorldRevision;
        public int ChunkIndex;
        public int ChunkCount;
        public ulong PayloadHash;
        public byte[] Bytes;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(WorldRevision);
            writer.Write(ChunkIndex);
            writer.Write(ChunkCount);
            writer.Write(PayloadHash);
            byte[] bytes = Bytes;
            writer.Write(bytes?.Length ?? 0);
            if (bytes != null) writer.Write(bytes);
        }

        public static SimBaselineChunk ReadFrom(BinaryReader reader)
        {
            long revision = reader.ReadInt64();
            int index = reader.ReadInt32();
            int count = reader.ReadInt32();
            ulong hash = reader.ReadUInt64();
            int length = reader.ReadInt32();
            if (length < 0) throw new InvalidDataException("Negative baseline chunk length.");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException("Truncated baseline chunk.");
            return new SimBaselineChunk
            {
                WorldRevision = revision,
                ChunkIndex = index,
                ChunkCount = count,
                PayloadHash = hash,
                Bytes = bytes,
            };
        }

        public readonly bool Equals(SimBaselineChunk other)
        {
            if (WorldRevision != other.WorldRevision || ChunkIndex != other.ChunkIndex
                || ChunkCount != other.ChunkCount || PayloadHash != other.PayloadHash) return false;
            byte[] a = Bytes;
            byte[] b = other.Bytes;
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
        public override readonly bool Equals(object obj) => obj is SimBaselineChunk other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(ChunkIndex * 397 ^ ChunkCount * 31 ^ PayloadHash.GetHashCode());
    }

    /// <summary>
    /// Client → host. The receiver's own last applied sequence, not a number the client guessed:
    /// <c>LastEventSequence</c> is the readback of <see cref="SimSnapshotReceiver"/>, so an ack cannot
    /// claim geometry the receiver refused.
    /// </summary>
    [Serializable]
    public struct SimSnapshotAck : IEquatable<SimSnapshotAck>
    {
        public long WorldRevision;
        public uint LastEventSequence;
        public uint SnapshotSequence;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(WorldRevision);
            writer.Write(LastEventSequence);
            writer.Write(SnapshotSequence);
        }

        public static SimSnapshotAck ReadFrom(BinaryReader reader)
        {
            return new SimSnapshotAck
            {
                WorldRevision = reader.ReadInt64(),
                LastEventSequence = reader.ReadUInt32(),
                SnapshotSequence = reader.ReadUInt32(),
            };
        }

        public readonly bool Equals(SimSnapshotAck other) =>
            WorldRevision == other.WorldRevision
            && LastEventSequence == other.LastEventSequence
            && SnapshotSequence == other.SnapshotSequence;
        public override readonly bool Equals(object obj) => obj is SimSnapshotAck other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(WorldRevision.GetHashCode() * 397 ^ (int)LastEventSequence * 31 ^ (int)SnapshotSequence);
    }

    /// <summary>
    /// Client → host: one peer's room change. A room transition is a discontinuous teleport —
    /// intents flowing in command batches integrate continuous motion and cannot say "I stepped
    /// through a door and am now in room X at this spot". The host simulates the peer's body, so
    /// without this message the body keeps colliding against the room the peer already left,
    /// which reads on both screens as a position desync.
    ///
    /// <para><c>RoomId</c> is the room's own id (the same string <c>SimSnapshotProjectionRules
    /// .RoomKey</c> hashes), not the hash: the host must find the live <c>RoomInstance</c>, and a
    /// hash collision would silently bind the body to the wrong room. The position is WORLD
    /// pixels — the one space both processes agree on verbatim (the world contract guarantees
    /// identical geometry), whereas room-local pixels would need the very room lookup the host
    /// is about to do.</para>
    ///
    /// <para>Declared once after join even when the peer never moves: the host builds the peer's
    /// body from the declaration instead of guessing the host player's own room.</para>
    /// </summary>
    [Serializable]
    public struct SimPeerRoomTransition : IEquatable<SimPeerRoomTransition>
    {
        /// <summary>The longest room id the wire admits. Room ids are short coordinate strings;
        /// a length prefix above this is corruption, not a big room.</summary>
        public const int MaxRoomIdLength = 128;

        public ulong SessionId;
        public uint PeerId;
        public string RoomId;
        public float WorldPixelX;
        public float WorldPixelY;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(SessionId);
            writer.Write(PeerId);
            writer.Write(RoomId ?? string.Empty);
            writer.Write(WorldPixelX);
            writer.Write(WorldPixelY);
        }

        /// <summary>Strict read. Refuses a null/oversized room id and non-finite coordinates:
        /// a NaN arrival position would silently poison the host body's authoritative pixel state.</summary>
        public static SimPeerRoomTransition ReadFrom(BinaryReader reader)
        {
            ulong session = reader.ReadUInt64();
            uint peer = reader.ReadUInt32();
            string roomId = reader.ReadString();
            float px = reader.ReadSingle();
            float py = reader.ReadSingle();

            if (string.IsNullOrEmpty(roomId) || roomId.Length > MaxRoomIdLength)
            {
                throw new InvalidDataException("Peer room transition names no room or an absurd one.");
            }
            if (float.IsNaN(px) || float.IsInfinity(px) || float.IsNaN(py) || float.IsInfinity(py))
            {
                throw new InvalidDataException("Peer room transition carries a non-finite position.");
            }

            return new SimPeerRoomTransition
            {
                SessionId = session,
                PeerId = peer,
                RoomId = roomId,
                WorldPixelX = px,
                WorldPixelY = py,
            };
        }

        public readonly bool Equals(SimPeerRoomTransition other) =>
            SessionId == other.SessionId && PeerId == other.PeerId
            && string.Equals(RoomId, other.RoomId, StringComparison.Ordinal)
            && WorldPixelX.Equals(other.WorldPixelX) && WorldPixelY.Equals(other.WorldPixelY);
        public override readonly bool Equals(object obj) => obj is SimPeerRoomTransition other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(SessionId.GetHashCode() * 397 ^ (int)PeerId * 31 ^ (RoomId?.Length ?? 0));
    }

    /// <summary>The host-side consumer of admitted peer room transitions. The view layer implements
    /// this to move the peer's simulated body into the named room; keeping it as one method means
    /// the pure layer never learns what a <c>MonoBehaviour</c>, a slot or a motor is — the same
    /// seam shape as <see cref="ISimCommandSink"/>.</summary>
    public interface ISimRoomTransitionSink
    {
        /// <summary>One admitted transition. <paramref name="slot"/> is the host-assigned controller
        /// slot for the peer; the position is world pixels, matching
        /// <see cref="SimPeerRoomTransition"/>.</summary>
        void Apply(uint peerId, byte slot, string roomId, float worldPixelX, float worldPixelY);
    }

    /// <summary>Client → host: request to atomically collect a replicated floor drop.</summary>
    [Serializable]
    public struct SimTakeDropRequest : IEquatable<SimTakeDropRequest>
    {
        public ulong SessionId;
        public uint PeerId;
        public ulong RoomHash;
        public ulong DropEntityHash;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(SessionId);
            writer.Write(PeerId);
            writer.Write(RoomHash);
            writer.Write(DropEntityHash);
        }

        public static SimTakeDropRequest ReadFrom(BinaryReader reader)
        {
            ulong session = reader.ReadUInt64();
            uint peer = reader.ReadUInt32();
            ulong roomHash = reader.ReadUInt64();
            ulong dropHash = reader.ReadUInt64();
            if (roomHash == 0UL || dropHash == 0UL)
                throw new InvalidDataException("TakeDropRequest names a zero room or drop hash.");
            return new SimTakeDropRequest
            {
                SessionId = session,
                PeerId = peer,
                RoomHash = roomHash,
                DropEntityHash = dropHash,
            };
        }

        public readonly bool Equals(SimTakeDropRequest other) =>
            SessionId == other.SessionId && PeerId == other.PeerId
            && RoomHash == other.RoomHash && DropEntityHash == other.DropEntityHash;
        public override readonly bool Equals(object obj) => obj is SimTakeDropRequest other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(RoomHash.GetHashCode() * 397 ^ DropEntityHash.GetHashCode());
    }

    /// <summary>Client → host: request to spawn an item/weapon dropped from the peer's local inventory.</summary>
    [Serializable]
    public struct SimDropItemRequest : IEquatable<SimDropItemRequest>
    {
        public const int MaxItemIdLength = 128;

        public ulong SessionId;
        public uint PeerId;
        public ulong RoomHash;
        public string ItemId;
        public bool IsWeapon;
        public int Quantity;
        public int Variant;
        public float Condition;
        public float WorldPixelX;
        public float WorldPixelY;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(SessionId);
            writer.Write(PeerId);
            writer.Write(RoomHash);
            writer.Write(ItemId ?? string.Empty);
            writer.Write(IsWeapon);
            writer.Write(Quantity);
            writer.Write(Variant);
            writer.Write(Condition);
            writer.Write(WorldPixelX);
            writer.Write(WorldPixelY);
        }

        public static SimDropItemRequest ReadFrom(BinaryReader reader)
        {
            ulong session = reader.ReadUInt64();
            uint peer = reader.ReadUInt32();
            ulong roomHash = reader.ReadUInt64();
            string itemId = reader.ReadString();
            bool isWeapon = reader.ReadBoolean();
            int qty = reader.ReadInt32();
            int variant = reader.ReadInt32();
            float cond = reader.ReadSingle();
            float px = reader.ReadSingle();
            float py = reader.ReadSingle();

            if (roomHash == 0UL || string.IsNullOrEmpty(itemId) || itemId.Length > MaxItemIdLength || qty <= 0)
                throw new InvalidDataException("DropItemRequest carries invalid room, item id, or quantity.");
            if (float.IsNaN(cond) || float.IsInfinity(cond)
                || float.IsNaN(px) || float.IsInfinity(px)
                || float.IsNaN(py) || float.IsInfinity(py))
                throw new InvalidDataException("DropItemRequest carries non-finite condition or coordinates.");

            return new SimDropItemRequest
            {
                SessionId = session,
                PeerId = peer,
                RoomHash = roomHash,
                ItemId = itemId,
                IsWeapon = isWeapon,
                Quantity = qty,
                Variant = variant,
                Condition = cond,
                WorldPixelX = px,
                WorldPixelY = py,
            };
        }

        public readonly bool Equals(SimDropItemRequest other) =>
            SessionId == other.SessionId && PeerId == other.PeerId && RoomHash == other.RoomHash
            && string.Equals(ItemId, other.ItemId, StringComparison.Ordinal)
            && IsWeapon == other.IsWeapon && Quantity == other.Quantity
            && Variant == other.Variant && Condition.Equals(other.Condition)
            && WorldPixelX.Equals(other.WorldPixelX) && WorldPixelY.Equals(other.WorldPixelY);
        public override readonly bool Equals(object obj) => obj is SimDropItemRequest other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(RoomHash.GetHashCode() * 397 ^ (ItemId?.GetHashCode() ?? 0) ^ Quantity);
    }

    /// <summary>Host → client: atomic grant of a floor drop to the requesting peer's independent inventory.</summary>
    [Serializable]
    public struct SimGrantItem : IEquatable<SimGrantItem>
    {
        public ulong RoomHash;
        public ulong DropEntityHash;
        public string ItemId;
        public bool IsWeapon;
        public int Quantity;
        public int Variant;
        public float Condition;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(RoomHash);
            writer.Write(DropEntityHash);
            writer.Write(ItemId ?? string.Empty);
            writer.Write(IsWeapon);
            writer.Write(Quantity);
            writer.Write(Variant);
            writer.Write(Condition);
        }

        public static SimGrantItem ReadFrom(BinaryReader reader)
        {
            ulong roomHash = reader.ReadUInt64();
            ulong dropHash = reader.ReadUInt64();
            string itemId = reader.ReadString();
            bool isWeapon = reader.ReadBoolean();
            int qty = reader.ReadInt32();
            int variant = reader.ReadInt32();
            float cond = reader.ReadSingle();

            if (string.IsNullOrEmpty(itemId) || itemId.Length > SimDropItemRequest.MaxItemIdLength || qty <= 0)
                throw new InvalidDataException("GrantItem carries invalid item id or quantity.");
            if (float.IsNaN(cond) || float.IsInfinity(cond))
                throw new InvalidDataException("GrantItem carries non-finite condition.");

            return new SimGrantItem
            {
                RoomHash = roomHash,
                DropEntityHash = dropHash,
                ItemId = itemId,
                IsWeapon = isWeapon,
                Quantity = qty,
                Variant = variant,
                Condition = cond,
            };
        }

        public readonly bool Equals(SimGrantItem other) =>
            RoomHash == other.RoomHash && DropEntityHash == other.DropEntityHash
            && string.Equals(ItemId, other.ItemId, StringComparison.Ordinal)
            && IsWeapon == other.IsWeapon && Quantity == other.Quantity
            && Variant == other.Variant && Condition.Equals(other.Condition);
        public override readonly bool Equals(object obj) => obj is SimGrantItem other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(DropEntityHash.GetHashCode() * 397 ^ (ItemId?.GetHashCode() ?? 0));
    }

    /// <summary>Host → client: procedural land expansion triggered on the host at <c>(TriggerX, TriggerY)</c>.</summary>
    [Serializable]
    public struct SimLandExpansion : IEquatable<SimLandExpansion>
    {
        public string LandId;
        public int TriggerX;
        public int TriggerY;
        public int MinX;
        public int MinY;
        public int MaxX;
        public int MaxY;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(LandId ?? string.Empty);
            writer.Write(TriggerX);
            writer.Write(TriggerY);
            writer.Write(MinX);
            writer.Write(MinY);
            writer.Write(MaxX);
            writer.Write(MaxY);
        }

        public static SimLandExpansion ReadFrom(BinaryReader reader)
        {
            string landId = reader.ReadString();
            int tx = reader.ReadInt32();
            int ty = reader.ReadInt32();
            int minX = reader.ReadInt32();
            int minY = reader.ReadInt32();
            int maxX = reader.ReadInt32();
            int maxY = reader.ReadInt32();
            if (string.IsNullOrEmpty(landId) || landId.Length > SimPeerRoomTransition.MaxRoomIdLength)
                throw new InvalidDataException("LandExpansion names no land or an absurd one.");
            return new SimLandExpansion
            {
                LandId = landId,
                TriggerX = tx,
                TriggerY = ty,
                MinX = minX,
                MinY = minY,
                MaxX = maxX,
                MaxY = maxY,
            };
        }

        public readonly bool Equals(SimLandExpansion other) =>
            string.Equals(LandId, other.LandId, StringComparison.Ordinal)
            && TriggerX == other.TriggerX && TriggerY == other.TriggerY
            && MinX == other.MinX && MinY == other.MinY
            && MaxX == other.MaxX && MaxY == other.MaxY;
        public override readonly bool Equals(object obj) => obj is SimLandExpansion other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked((LandId?.GetHashCode() ?? 0) * 397 ^ TriggerX * 31 ^ TriggerY);
    }

    /// <summary>Host → client: host-driven land transition / bootstrap alignment.</summary>
    [Serializable]
    public struct SimLandTransition : IEquatable<SimLandTransition>
    {
        public string LandId;
        public ulong WorldSeed;
        public int LandStage;
        public bool LandVisited;
        public bool LandMbaseVisited;
        public bool HasEntryCoord;
        public int EntryX;
        public int EntryY;
        public int EntryZ;

        /// <summary>
        /// AS3 <c>param3</c> — the run difficulty the host built this land at
        /// (<c>DifficultyRules.RunDifficulty</c>).
        ///
        /// <para><b>Why the client must not compute this itself.</b> The value is
        /// <c>max(1, pers.level - 1)</c> after the first land, so a client that derived it from its own
        /// character would build every room at a different enemy level and loot cap than the host —
        /// two machines in one world, disagreeing about what the world is. Sending the host's resolved
        /// number makes the rule structural rather than a convention: dungeon difficulty belongs to the
        /// session owner, and a lower-level client gets the consequences.</para>
        ///
        /// <para>Added in protocol v13. It is an <c>int</c> in the middle of the record, so a v12 peer
        /// would misread every field after it — which is why the version bump is not optional.</para>
        /// </summary>
        public int RunDifficulty;

        /// <summary>
        /// True when this land is built by a mod's <c>IProceduralLandProvider</c>, i.e. when the
        /// three fields below describe a real launch rather than an authored land.
        ///
        /// <para><b>Why the flag and not "empty seed means authored".</b> A procedural land can
        /// legitimately have any seed including 0, and an authored land carries no procedural
        /// fields at all; an explicit flag is the only way to tell "not procedural" from "procedural
        /// with defaults" without a sentinel nobody can see.</para>
        /// </summary>
        public bool HasProceduralLaunch;

        /// <summary>
        /// The seed the host's procedural build uses — already resolved, not "a seed to resolve".
        ///
        /// <para><b>The bug this closes.</b> The host rolled the seed inside <c>BuildInitialLand</c>
        /// when the launch request did not name one, and the client's request never did. So each
        /// machine generated a dungeon from its own clock-seeded RNG: both arrived in "Random Rooms"
        /// and neither was in the same building — different rooms, different doors, different growth
        /// frontier. The seed is the whole identity of a procedural land, so it belongs on the wire
        /// for the same reason <see cref="RunDifficulty"/> does: the session owner decides, the client
        /// gets the consequences.</para>
        /// </summary>
        public uint ProceduralSeed;

        /// <summary>
        /// The biome the host built, e.g. <c>"mane"</c>. The client used to fall back to the
        /// descriptor's default biome regardless of what the host picked in the F2 Lands tab, which
        /// changed the room archetypes, the vertical axis and the enemy table even at one seed.
        /// </summary>
        public string ProceduralBiome;

        /// <summary>
        /// The host's build-affecting mod settings, encoded by
        /// <see cref="PFE.ModAPI.ProceduralLaunchSettings"/> as <c>key=value&amp;…</c>.
        ///
        /// <para>Geometry is a function of (seed, biome, settings). The first two are fields above;
        /// this is the third, and it used to be read from each machine's own Mods tab — so a client
        /// whose land grid, room canvas or endless-growth flag differed built a different world from
        /// the same seed. Empty is legal: it means "this provider freezes nothing", and the receiver
        /// then uses its own values.</para>
        ///
        /// <para>Added in protocol v15 with the two fields above. Appending keeps the record's
        /// prefix readable by a v15 reader, but a v14 peer would stop after
        /// <see cref="RunDifficulty"/> and silently miss the launch — which is why the version bump
        /// is not optional.</para>
        /// </summary>
        public string ProceduralSettings;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(LandId ?? string.Empty);
            writer.Write(WorldSeed);
            writer.Write(LandStage);
            writer.Write(LandVisited);
            writer.Write(LandMbaseVisited);
            writer.Write(HasEntryCoord);
            writer.Write(EntryX);
            writer.Write(EntryY);
            writer.Write(EntryZ);
            writer.Write(RunDifficulty);
            writer.Write(HasProceduralLaunch);
            writer.Write(ProceduralSeed);
            writer.Write(ProceduralBiome ?? string.Empty);
            writer.Write(ProceduralSettings ?? string.Empty);
        }

        public static SimLandTransition ReadFrom(BinaryReader reader)
        {
            string landId = reader.ReadString();
            ulong seed = reader.ReadUInt64();
            int stage = reader.ReadInt32();
            bool visited = reader.ReadBoolean();
            bool mbase = reader.ReadBoolean();
            bool hasEntry = reader.ReadBoolean();
            int ex = reader.ReadInt32();
            int ey = reader.ReadInt32();
            int ez = reader.ReadInt32();
            int runDifficulty = reader.ReadInt32();
            bool hasProcedural = reader.ReadBoolean();
            uint proceduralSeed = reader.ReadUInt32();
            string proceduralBiome = reader.ReadString();
            string proceduralSettings = reader.ReadString();
            if (string.IsNullOrEmpty(landId) || landId.Length > SimPeerRoomTransition.MaxRoomIdLength)
                throw new InvalidDataException("LandTransition names no land or an absurd one.");
            if (runDifficulty < 0 || runDifficulty > 100)
                throw new InvalidDataException("LandTransition carries an impossible run difficulty.");
            if (proceduralBiome.Length > MaxProceduralBiomeLength)
                throw new InvalidDataException("LandTransition carries an absurd procedural biome.");
            if (proceduralSettings.Length > PFE.ModAPI.ProceduralLaunchSettings.MaxEncodedLength)
                throw new InvalidDataException("LandTransition carries an oversized procedural settings snapshot.");
            return new SimLandTransition
            {
                LandId = landId,
                WorldSeed = seed,
                LandStage = stage,
                LandVisited = visited,
                LandMbaseVisited = mbase,
                HasEntryCoord = hasEntry,
                EntryX = ex,
                EntryY = ey,
                EntryZ = ez,
                RunDifficulty = runDifficulty,
                HasProceduralLaunch = hasProcedural,
                ProceduralSeed = proceduralSeed,
                ProceduralBiome = proceduralBiome,
                ProceduralSettings = proceduralSettings,
            };
        }

        /// <summary>Longest biome id the wire accepts. The providers declare short lowercase ids.</summary>
        public const int MaxProceduralBiomeLength = 32;

        public readonly bool Equals(SimLandTransition other) =>
            string.Equals(LandId, other.LandId, StringComparison.Ordinal)
            && WorldSeed == other.WorldSeed && LandStage == other.LandStage
            && LandVisited == other.LandVisited && LandMbaseVisited == other.LandMbaseVisited
            && HasEntryCoord == other.HasEntryCoord
            && EntryX == other.EntryX && EntryY == other.EntryY && EntryZ == other.EntryZ
            && RunDifficulty == other.RunDifficulty
            && HasProceduralLaunch == other.HasProceduralLaunch
            && ProceduralSeed == other.ProceduralSeed
            && string.Equals(ProceduralBiome, other.ProceduralBiome, StringComparison.Ordinal)
            && string.Equals(ProceduralSettings, other.ProceduralSettings, StringComparison.Ordinal);
        public override readonly bool Equals(object obj) => obj is SimLandTransition other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked((LandId?.GetHashCode() ?? 0) * 397 ^ WorldSeed.GetHashCode());
    }

    /// <summary>Host → client: announces that a peer left so clients can despawn its remote body.</summary>
    [Serializable]
    public struct SimPeerLeft : IEquatable<SimPeerLeft>
    {
        public uint LeftPeerId;
        public byte LeftSlot;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(LeftPeerId);
            writer.Write(LeftSlot);
        }

        public static SimPeerLeft ReadFrom(BinaryReader reader)
        {
            return new SimPeerLeft
            {
                LeftPeerId = reader.ReadUInt32(),
                LeftSlot = reader.ReadByte(),
            };
        }

        public readonly bool Equals(SimPeerLeft other) =>
            LeftPeerId == other.LeftPeerId && LeftSlot == other.LeftSlot;
        public override readonly bool Equals(object obj) => obj is SimPeerLeft other && Equals(other);
        public override readonly int GetHashCode() => unchecked((int)LeftPeerId * 397 ^ LeftSlot);
    }

    /// <summary>
    /// The <see cref="PFE.Systems.Map.Scripting.IScriptPresentationHost"/> verb a
    /// <see cref="SimScriptPresentation"/> replays on the client.
    ///
    /// <para><b>Why one message with a verb tag instead of fourteen message kinds.</b> Every verb has the
    /// same shape — "show this to the player" — and none of them carries state a late joiner must
    /// reconstruct. Fourteen kinds would have meant fourteen enum members, fourteen entries in the
    /// admission ceiling and fourteen pinned literals, all to say the same thing. The verb is a byte in
    /// the payload, so adding a verb later is a payload change, not a wire-range change.</para>
    ///
    /// <para><b>What is deliberately absent.</b> Nothing here mutates the campaign: no <c>off</c>, no
    /// <c>gotoland</c>, no quest flag. Those are the host's alone (<c>SimAuthorityContext
    /// .IsCampaignAuthority</c>); this record only tells the client what to put on screen. A client that
    /// received a quest-flag write would be a second author of the story.</para>
    /// </summary>
    public enum SimScriptPresentationVerb : byte
    {
        None = 0,
        /// <summary><c>ShowMessage(messKey, down, push)</c> — the Littlepip banner.</summary>
        Message = 1,
        /// <summary><c>ShowDialogue(dialogueId, lineIndex, down, wait)</c> — a table row.</summary>
        Dialogue = 2,
        /// <summary><c>ShowRawDialogue(text, mod, push, wait)</c> — inline text, no table.</summary>
        RawDialogue = 3,
        /// <summary><c>HideDialogue()</c>.</summary>
        HideDialogue = 4,
        /// <summary><c>SetControlEnabled(enabled)</c> — the cutscene input lock.</summary>
        Control = 5,
        /// <summary><c>SetGuiEnabled(enabled)</c> — the HUD bar.</summary>
        Gui = 6,
        /// <summary><c>SetBlack(alpha)</c> — the blackout overlay.</summary>
        Black = 7,
        /// <summary><c>SetBlackFade(rate)</c>.</summary>
        BlackFade = 8,
        /// <summary><c>PlayPlayerAnimation(animation, flag)</c>.</summary>
        Anim = 9,
        /// <summary><c>TurnPlayer(faceRight)</c>.</summary>
        Turn = 10,
        /// <summary><c>PlayMusic(trackId, loops)</c>.</summary>
        Music = 11,
        /// <summary><c>ClearCameraIntro()</c>.</summary>
        ClearIntro = 12,
        /// <summary><c>OpenPipPage(page, subPage)</c>.</summary>
        Pip = 13,
        /// <summary><c>ShowLandLevel(landId)</c>.</summary>
        LandLevel = 14,
    }

    /// <summary>
    /// Host → client (reliable): one script presentation call, replayed verbatim on the client's own
    /// <see cref="PFE.Systems.Map.Scripting.IScriptPresentationHost"/>.
    ///
    /// <para><b>The problem it solves.</b> A script runs only on the host now
    /// (<c>SimAuthorityContext.IsCampaignAuthority</c>), because it mutates campaign state. But a script
    /// is also how a cutscene talks: <c>beginBeg</c>'s thirteen actions are dialogue lines, a control
    /// lock, a blackout and a camera turn. Gating the script without replicating its presentation gave a
    /// client a silent, frozen cutscene — the host's player watched it, the client's player stood still
    /// in the dark with no text and no input. This record is the missing half.</para>
    ///
    /// <para><b>Why the client re-runs the host's call rather than receiving rendered text.</b> Both
    /// machines ship the same text tables and the same UI. Sending "show row 2 of <c>begDial</c>" keeps
    /// the client's own language pack and its own layout in charge; sending the resolved string would
    /// pin the host's language onto every peer and break on a client running a different pack.</para>
    ///
    /// <para><b>Field sharing, and why the names are neutral.</b> The verbs do not share a signature —
    /// <c>ShowDialogue</c> wants an id, a row index and two flags; <c>SetBlack</c> wants a float;
    /// <c>OpenPipPage</c> wants two strings. Fourteen bespoke records would be fourteen readers for one
    /// message kind. The fields are named for their <i>position</i> instead, and the single function
    /// that says which position means what per verb lives on the view side
    /// (<c>ScriptPresentationReplay.Apply</c>), because that is the assembly that owns
    /// <c>IScriptPresentationHost</c> — this record cannot reference it without inverting the assembly
    /// direction.</para>
    /// </summary>
    [Serializable]
    public struct SimScriptPresentation : IEquatable<SimScriptPresentation>
    {
        public SimScriptPresentationVerb Verb;

        /// <summary>The primary string: dialogue id, message key, raw text, animation, track, page or
        /// land id. Empty is legal — <c>HideDialogue</c> and <c>ClearIntro</c> carry nothing.</summary>
        public string Text;

        /// <summary>The secondary string. Only <c>Pip</c> uses it (<c>subPage</c>).</summary>
        public string Sub;

        /// <summary>The integer slot: dialogue row index, <c>mod</c>, or loop count.</summary>
        public int Number;

        /// <summary>The float slot: blackout alpha or fade rate.</summary>
        public float Value;

        /// <summary>First flag: <c>down</c>, <c>push</c>, <c>enabled</c>, <c>faceRight</c>, or
        /// <c>wait</c>, depending on the verb.</summary>
        public bool FlagA;

        /// <summary>Second flag. Only the dialogue verbs use it (<c>push</c> / <c>wait</c>).</summary>
        public bool FlagB;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write((byte)Verb);
            writer.Write(Text ?? string.Empty);
            writer.Write(Sub ?? string.Empty);
            writer.Write(Number);
            writer.Write(Value);
            writer.Write(FlagA);
            writer.Write(FlagB);
        }

        public static SimScriptPresentation ReadFrom(BinaryReader reader)
        {
            var value = new SimScriptPresentation
            {
                Verb = (SimScriptPresentationVerb)reader.ReadByte(),
                Text = reader.ReadString(),
                Sub = reader.ReadString(),
                Number = reader.ReadInt32(),
                Value = reader.ReadSingle(),
                FlagA = reader.ReadBoolean(),
                FlagB = reader.ReadBoolean(),
            };

            // Refuse an unknown verb here rather than at the consumer: a verb this build does not
            // define is a payload from a newer host, and letting it through would have the client
            // silently drop a cutscene line it could have reported.
            if (value.Verb < SimScriptPresentationVerb.None
                || value.Verb > SimScriptPresentationVerb.LandLevel)
            {
                throw new InvalidDataException(
                    "Unknown script presentation verb " + (byte)value.Verb + ".");
            }

            return value;
        }

        public readonly bool Equals(SimScriptPresentation other) =>
            Verb == other.Verb
            && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && string.Equals(Sub, other.Sub, StringComparison.Ordinal)
            && Number == other.Number
            && Value.Equals(other.Value)
            && FlagA == other.FlagA && FlagB == other.FlagB;

        public override readonly bool Equals(object obj) =>
            obj is SimScriptPresentation other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked((int)Verb * 397 ^ (Text?.GetHashCode() ?? 0) * 31 ^ Number);
    }

    /// <summary>
    /// One entry of the campaign's story-trigger table, in the wire's own vocabulary.
    ///
    /// <para>The Sim layer cannot reference <c>PFE.Systems.Campaign.TriggerValue</c> — that lives in a
    /// Unity-dependent assembly — so the union is restated here as <see cref="Kind"/> plus the two
    /// payload slots. <c>0</c> is "unset", which is also the delta meaning "remove this trigger".</para>
    /// </summary>
    [Serializable]
    public struct SimCampaignTrigger : IEquatable<SimCampaignTrigger>
    {
        public const int MaxNameLength = 128;
        public const int MaxValueLength = 128;
        public const byte KindUnset = 0;
        public const byte KindInt = 1;
        public const byte KindString = 2;

        public string Name;
        public byte Kind;
        public int IntValue;
        public string StringValue;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(Name ?? string.Empty);
            writer.Write(Kind);
            writer.Write(IntValue);
            writer.Write(StringValue ?? string.Empty);
        }

        public static SimCampaignTrigger ReadFrom(BinaryReader reader)
        {
            string name = reader.ReadString();
            byte kind = reader.ReadByte();
            int intValue = reader.ReadInt32();
            string stringValue = reader.ReadString();

            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                throw new InvalidDataException("Campaign trigger carries an invalid name.");
            if (kind > KindString)
                throw new InvalidDataException("Campaign trigger carries an unknown value kind.");
            if (stringValue.Length > MaxValueLength)
                throw new InvalidDataException("Campaign trigger carries an over-long string value.");

            return new SimCampaignTrigger
            {
                Name = name,
                Kind = kind,
                IntValue = intValue,
                StringValue = stringValue,
            };
        }

        public readonly bool Equals(SimCampaignTrigger other) =>
            string.Equals(Name ?? string.Empty, other.Name ?? string.Empty, StringComparison.Ordinal)
            && Kind == other.Kind && IntValue == other.IntValue
            && string.Equals(StringValue ?? string.Empty, other.StringValue ?? string.Empty, StringComparison.Ordinal);

        public override readonly bool Equals(object obj) =>
            obj is SimCampaignTrigger other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked(((Name?.GetHashCode() ?? 0) * 397 ^ Kind) * 31 ^ IntValue);
    }

    /// <summary>One land's runtime state on the wire (stage, access, visited, passed, last checkpoint code).</summary>
    [Serializable]
    public struct SimCampaignLandState : IEquatable<SimCampaignLandState>
    {
        public const int MaxLandIdLength = 128;
        public const int MaxCodeLength = 128;

        public string LandId;
        public int LandStage;
        public bool UpStage;
        public string LastCpCode;
        public bool Access;
        public bool Visited;
        public bool Passed;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(LandId ?? string.Empty);
            writer.Write(LandStage);
            writer.Write(UpStage);
            writer.Write(LastCpCode ?? string.Empty);
            writer.Write(Access);
            writer.Write(Visited);
            writer.Write(Passed);
        }

        public static SimCampaignLandState ReadFrom(BinaryReader reader)
        {
            string landId = reader.ReadString();
            int stage = reader.ReadInt32();
            bool upStage = reader.ReadBoolean();
            string lastCpCode = reader.ReadString();
            bool access = reader.ReadBoolean();
            bool visited = reader.ReadBoolean();
            bool passed = reader.ReadBoolean();

            if (string.IsNullOrEmpty(landId) || landId.Length > MaxLandIdLength)
                throw new InvalidDataException("Campaign land state carries an invalid land id.");
            if (lastCpCode.Length > MaxCodeLength)
                throw new InvalidDataException("Campaign land state carries an over-long checkpoint code.");

            return new SimCampaignLandState
            {
                LandId = landId,
                LandStage = stage,
                UpStage = upStage,
                LastCpCode = lastCpCode,
                Access = access,
                Visited = visited,
                Passed = passed,
            };
        }

        public readonly bool Equals(SimCampaignLandState other) =>
            string.Equals(LandId ?? string.Empty, other.LandId ?? string.Empty, StringComparison.Ordinal)
            && LandStage == other.LandStage && UpStage == other.UpStage
            && string.Equals(LastCpCode ?? string.Empty, other.LastCpCode ?? string.Empty, StringComparison.Ordinal)
            && Access == other.Access && Visited == other.Visited && Passed == other.Passed;

        public override readonly bool Equals(object obj) =>
            obj is SimCampaignLandState other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked((LandId?.GetHashCode() ?? 0) * 397 ^ LandStage);
    }

    /// <summary>One quest sub-objective's mutable runtime state on the wire.</summary>
    [Serializable]
    public struct SimCampaignQuestSub : IEquatable<SimCampaignQuestSub>
    {
        public const int MaxSubIdLength = 128;

        public string SubId;
        public int State;
        public int Est;
        public int Gived;
        public bool Invis;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(SubId ?? string.Empty);
            writer.Write(State);
            writer.Write(Est);
            writer.Write(Gived);
            writer.Write(Invis);
        }

        public static SimCampaignQuestSub ReadFrom(BinaryReader reader)
        {
            string subId = reader.ReadString();
            int state = reader.ReadInt32();
            int est = reader.ReadInt32();
            int gived = reader.ReadInt32();
            bool invis = reader.ReadBoolean();

            if (string.IsNullOrEmpty(subId) || subId.Length > MaxSubIdLength)
                throw new InvalidDataException("Campaign quest sub carries an invalid sub id.");

            return new SimCampaignQuestSub
            {
                SubId = subId,
                State = state,
                Est = est,
                Gived = gived,
                Invis = invis,
            };
        }

        public readonly bool Equals(SimCampaignQuestSub other) =>
            string.Equals(SubId ?? string.Empty, other.SubId ?? string.Empty, StringComparison.Ordinal)
            && State == other.State && Est == other.Est && Gived == other.Gived
            && Invis == other.Invis;

        public override readonly bool Equals(object obj) =>
            obj is SimCampaignQuestSub other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked(((SubId?.GetHashCode() ?? 0) * 397) ^ State);
    }

    /// <summary>One quest's runtime state and its ordered sub-objective rows.</summary>
    [Serializable]
    public struct SimCampaignQuest : IEquatable<SimCampaignQuest>
    {
        public const int MaxQuestIdLength = 128;
        public const int MaxSubs = 256;

        public string QuestId;
        public int State;
        public SimCampaignQuestSub[] Subs;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(QuestId ?? string.Empty);
            writer.Write(State);
            SimCampaignQuestSub[] subs = Subs;
            writer.Write(subs?.Length ?? 0);
            if (subs == null) return;
            for (int i = 0; i < subs.Length; i++) subs[i].WriteTo(writer);
        }

        public static SimCampaignQuest ReadFrom(BinaryReader reader)
        {
            string questId = reader.ReadString();
            int state = reader.ReadInt32();
            int count = reader.ReadInt32();
            if (string.IsNullOrEmpty(questId) || questId.Length > MaxQuestIdLength)
                throw new InvalidDataException("Campaign quest carries an invalid quest id.");
            if (count < 0 || count > MaxSubs)
                throw new InvalidDataException("Campaign quest declares an absurd sub-objective count.");

            var subs = new SimCampaignQuestSub[count];
            for (int i = 0; i < count; i++) subs[i] = SimCampaignQuestSub.ReadFrom(reader);

            return new SimCampaignQuest
            {
                QuestId = questId,
                State = state,
                Subs = subs,
            };
        }

        public readonly bool Equals(SimCampaignQuest other)
        {
            if (!string.Equals(QuestId ?? string.Empty, other.QuestId ?? string.Empty, StringComparison.Ordinal)
                || State != other.State) return false;
            SimCampaignQuestSub[] a = Subs;
            SimCampaignQuestSub[] b = other.Subs;
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i])) return false;
            }
            return true;
        }

        public override readonly bool Equals(object obj) =>
            obj is SimCampaignQuest other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked((QuestId?.GetHashCode() ?? 0) * 397 ^ State);
    }

    /// <summary>
    /// Host → client (reliable): the host's complete campaign state. Carried once with every baseline
    /// so a joining client adopts the host's land, mission, checkpoint, difficulty, triggers, quests
    /// and per-land runtime state instead of sitting on its own new-game defaults.
    /// </summary>
    [Serializable]
    public struct SimCampaignState : IEquatable<SimCampaignState>
    {
        public const int MaxStringLength = 128;
        public const int MaxTriggers = 4096;
        public const int MaxLandStates = 2048;
        public const int MaxQuests = 1024;

        public string LandId;
        public string MissionId;
        public bool HasCheckpoint;
        public string CheckpointLandId;
        public int CheckpointRoomX;
        public int CheckpointRoomY;
        public int CheckpointRoomZ;
        public string CheckpointCode;
        public int Difficulty;
        public int LandStage;
        public bool LandVisited;
        public bool LandMbaseVisited;
        public int RunDifficulty;

        public SimCampaignLandState[] LandStates;
        public SimCampaignTrigger[] Triggers;
        public SimCampaignQuest[] Quests;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(LandId ?? string.Empty);
            writer.Write(MissionId ?? string.Empty);
            writer.Write(HasCheckpoint);
            writer.Write(CheckpointLandId ?? string.Empty);
            writer.Write(CheckpointRoomX);
            writer.Write(CheckpointRoomY);
            writer.Write(CheckpointRoomZ);
            writer.Write(CheckpointCode ?? string.Empty);
            writer.Write(Difficulty);
            writer.Write(LandStage);
            writer.Write(LandVisited);
            writer.Write(LandMbaseVisited);
            writer.Write(RunDifficulty);

            SimCampaignLandState[] landStates = LandStates;
            writer.Write(landStates?.Length ?? 0);
            if (landStates != null)
            {
                for (int i = 0; i < landStates.Length; i++) landStates[i].WriteTo(writer);
            }

            SimCampaignTrigger[] triggers = Triggers;
            writer.Write(triggers?.Length ?? 0);
            if (triggers != null)
            {
                for (int i = 0; i < triggers.Length; i++) triggers[i].WriteTo(writer);
            }

            SimCampaignQuest[] quests = Quests;
            writer.Write(quests?.Length ?? 0);
            if (quests != null)
            {
                for (int i = 0; i < quests.Length; i++) quests[i].WriteTo(writer);
            }
        }

        public static SimCampaignState ReadFrom(BinaryReader reader)
        {
            string landId = reader.ReadString();
            string missionId = reader.ReadString();
            bool hasCheckpoint = reader.ReadBoolean();
            string checkpointLandId = reader.ReadString();
            int checkpointRoomX = reader.ReadInt32();
            int checkpointRoomY = reader.ReadInt32();
            int checkpointRoomZ = reader.ReadInt32();
            string checkpointCode = reader.ReadString();
            int difficulty = reader.ReadInt32();
            int landStage = reader.ReadInt32();
            bool landVisited = reader.ReadBoolean();
            bool landMbaseVisited = reader.ReadBoolean();
            int runDifficulty = reader.ReadInt32();

            if (landId.Length > MaxStringLength || missionId.Length > MaxStringLength
                || checkpointLandId.Length > MaxStringLength || checkpointCode.Length > MaxStringLength)
                throw new InvalidDataException("Campaign state carries an over-long string field.");
            if (runDifficulty < 0 || runDifficulty > 100)
                throw new InvalidDataException("Campaign state carries an impossible run difficulty.");

            int landStateCount = reader.ReadInt32();
            if (landStateCount < 0 || landStateCount > MaxLandStates)
                throw new InvalidDataException("Campaign state declares an absurd land-state count.");
            var landStates = new SimCampaignLandState[landStateCount];
            for (int i = 0; i < landStateCount; i++) landStates[i] = SimCampaignLandState.ReadFrom(reader);

            int triggerCount = reader.ReadInt32();
            if (triggerCount < 0 || triggerCount > MaxTriggers)
                throw new InvalidDataException("Campaign state declares an absurd trigger count.");
            var triggers = new SimCampaignTrigger[triggerCount];
            for (int i = 0; i < triggerCount; i++) triggers[i] = SimCampaignTrigger.ReadFrom(reader);

            int questCount = reader.ReadInt32();
            if (questCount < 0 || questCount > MaxQuests)
                throw new InvalidDataException("Campaign state declares an absurd quest count.");
            var quests = new SimCampaignQuest[questCount];
            for (int i = 0; i < questCount; i++) quests[i] = SimCampaignQuest.ReadFrom(reader);

            return new SimCampaignState
            {
                LandId = landId,
                MissionId = missionId,
                HasCheckpoint = hasCheckpoint,
                CheckpointLandId = checkpointLandId,
                CheckpointRoomX = checkpointRoomX,
                CheckpointRoomY = checkpointRoomY,
                CheckpointRoomZ = checkpointRoomZ,
                CheckpointCode = checkpointCode,
                Difficulty = difficulty,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
                RunDifficulty = runDifficulty,
                LandStates = landStates,
                Triggers = triggers,
                Quests = quests,
            };
        }

        public readonly bool Equals(SimCampaignState other)
        {
            if (!string.Equals(LandId ?? string.Empty, other.LandId ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(MissionId ?? string.Empty, other.MissionId ?? string.Empty, StringComparison.Ordinal)
                || HasCheckpoint != other.HasCheckpoint
                || !string.Equals(CheckpointLandId ?? string.Empty, other.CheckpointLandId ?? string.Empty, StringComparison.Ordinal)
                || CheckpointRoomX != other.CheckpointRoomX
                || CheckpointRoomY != other.CheckpointRoomY
                || CheckpointRoomZ != other.CheckpointRoomZ
                || !string.Equals(CheckpointCode ?? string.Empty, other.CheckpointCode ?? string.Empty, StringComparison.Ordinal)
                || Difficulty != other.Difficulty
                || LandStage != other.LandStage
                || LandVisited != other.LandVisited
                || LandMbaseVisited != other.LandMbaseVisited
                || RunDifficulty != other.RunDifficulty)
            {
                return false;
            }

            return ArraysEqual(LandStates, other.LandStates)
                && ArraysEqual(Triggers, other.Triggers)
                && ArraysEqual(Quests, other.Quests);
        }

        private static bool ArraysEqual<T>(T[] a, T[] b) where T : struct, IEquatable<T>
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i])) return false;
            }
            return true;
        }

        public override readonly bool Equals(object obj) =>
            obj is SimCampaignState other && Equals(other);

        public override readonly int GetHashCode() =>
            unchecked((LandId?.GetHashCode() ?? 0) * 397 ^ Difficulty);
    }

    /// <summary>Which campaign message a client queued for the view to apply.</summary>
    public enum SimCampaignEventKind : byte
    {
        None = 0,
        State = 1,
        Flag = 2,
        Quest = 3,
    }

    /// <summary>One ordered campaign update received from the host, for the view layer to apply.</summary>
    public struct SimCampaignEvent
    {
        public SimCampaignEventKind Kind;
        public SimCampaignState State;
        public SimCampaignTrigger Flag;
        public SimCampaignQuest Quest;
    }

    /// <summary>
    /// The host-side source of the initial campaign state that rides each baseline. Implemented by
    /// the view adapter, which owns the live <c>CampaignManager</c>.
    /// </summary>
    public interface ISimCampaignStateSource
    {
        bool TryCaptureCampaignState(out SimCampaignState state);
    }

    /// <summary>Host-side consumer of client loot pickup and drop requests.</summary>
    public interface ISimLootSink
    {
        void OnTakeDrop(uint peerId, byte slot, in SimTakeDropRequest request);
        void OnDropItem(uint peerId, byte slot, in SimDropItemRequest request);
    }

    // ── Peer loadout: who the peer is, in the host's terms ──────────────────────────────────────

    /// <summary>One skill row on the wire: content id plus the trained level.</summary>
    [Serializable]
    public struct SimPeerSkill : IEquatable<SimPeerSkill>
    {
        public string Id;
        public int Level;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(Id ?? string.Empty);
            writer.Write(Level);
        }

        public static SimPeerSkill ReadFrom(BinaryReader reader)
        {
            string id = reader.ReadString();
            int level = reader.ReadInt32();
            if (string.IsNullOrEmpty(id) || id.Length > SimPeerLoadout.MaxContentIdLength)
                throw new InvalidDataException("PeerLoadout carries an invalid skill id.");
            return new SimPeerSkill { Id = id, Level = level };
        }

        public readonly bool Equals(SimPeerSkill other) => Id == other.Id && Level == other.Level;
        public override readonly bool Equals(object obj) => obj is SimPeerSkill other && Equals(other);
        public override readonly int GetHashCode() => unchecked(((Id?.GetHashCode() ?? 0) * 397) ^ Level);
    }

    /// <summary>One perk row on the wire: content id plus the rank taken.</summary>
    [Serializable]
    public struct SimPeerPerk : IEquatable<SimPeerPerk>
    {
        public string Id;
        public int Rank;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(Id ?? string.Empty);
            writer.Write(Rank);
        }

        public static SimPeerPerk ReadFrom(BinaryReader reader)
        {
            string id = reader.ReadString();
            int rank = reader.ReadInt32();
            if (string.IsNullOrEmpty(id) || id.Length > SimPeerLoadout.MaxContentIdLength)
                throw new InvalidDataException("PeerLoadout carries an invalid perk id.");
            return new SimPeerPerk { Id = id, Rank = rank };
        }

        public readonly bool Equals(SimPeerPerk other) => Id == other.Id && Rank == other.Rank;
        public override readonly bool Equals(object obj) => obj is SimPeerPerk other && Equals(other);
        public override readonly int GetHashCode() => unchecked(((Id?.GetHashCode() ?? 0) * 397) ^ Rank);
    }

    /// <summary>
    /// One owned stack on the wire — the flat form of a <c>GameItemSaveData</c> /
    /// <c>GameWeaponSaveData</c> / <c>GameArmorSaveData</c> row.
    ///
    /// <para><b>Why one struct for all three.</b> The host only ever asks two questions of a row: "does
    /// this peer have it, and how many" (validation) and "what condition/variant" (the grant it sends
    /// back). Three shapes would triple the codec for no extra answer. The kind of row is carried by
    /// which array it arrived in, which is also how the host keeps weapons and armour distinguishable
    /// from ammo.</para>
    /// </summary>
    [Serializable]
    public struct SimPeerItemStack : IEquatable<SimPeerItemStack>
    {
        public string Id;
        public int Quantity;
        public int Variant;
        public float Condition;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(Id ?? string.Empty);
            writer.Write(Quantity);
            writer.Write(Variant);
            writer.Write(Condition);
        }

        public static SimPeerItemStack ReadFrom(BinaryReader reader)
        {
            string id = reader.ReadString();
            int quantity = reader.ReadInt32();
            int variant = reader.ReadInt32();
            float condition = reader.ReadSingle();

            if (string.IsNullOrEmpty(id) || id.Length > SimPeerLoadout.MaxContentIdLength)
                throw new InvalidDataException("PeerLoadout carries an invalid item id.");
            if (quantity <= 0 || quantity > SimPeerLoadout.MaxStackQuantity)
                throw new InvalidDataException("PeerLoadout carries an implausible stack quantity.");
            if (float.IsNaN(condition) || float.IsInfinity(condition))
                throw new InvalidDataException("PeerLoadout carries a non-finite condition.");

            return new SimPeerItemStack
            {
                Id = id,
                Quantity = quantity,
                Variant = variant,
                Condition = condition,
            };
        }

        public readonly bool Equals(SimPeerItemStack other) =>
            Id == other.Id && Quantity == other.Quantity && Variant == other.Variant
            && Condition.Equals(other.Condition);
        public override readonly bool Equals(object obj) => obj is SimPeerItemStack other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(((Id?.GetHashCode() ?? 0) * 397) ^ Quantity ^ Variant);
    }

    /// <summary>
    /// One tint channel as the renderer consumes it: four bytes, because every value in
    /// <c>CharacterAppearance</c> is authored as a <c>Color32</c> and re-quantising to a byte on the
    /// wire loses nothing a player can see.
    /// </summary>
    [Serializable]
    public struct SimPeerColor : IEquatable<SimPeerColor>
    {
        public byte R;
        public byte G;
        public byte B;
        public byte A;

        public SimPeerColor(byte r, byte g, byte b, byte a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(R);
            writer.Write(G);
            writer.Write(B);
            writer.Write(A);
        }

        public static SimPeerColor ReadFrom(BinaryReader reader) =>
            new SimPeerColor(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());

        public readonly bool Equals(SimPeerColor other) =>
            R == other.R && G == other.G && B == other.B && A == other.A;
        public override readonly bool Equals(object obj) => obj is SimPeerColor other && Equals(other);
        public override readonly int GetHashCode() => (R << 24) | (G << 16) | (B << 8) | A;
    }

    /// <summary>
    /// A peer's body as the OTHER machine has to draw it — the five tint channels and the two style
    /// indices of <c>CharacterAppearance</c>, in the same order.
    ///
    /// <para><b>Why this is on the loadout and not derived.</b> A remote body used to be assembled from
    /// the LOCAL player's rig (<c>PfeRemoteBody.AttachVisual</c> copied
    /// <c>ctx.VisualSource.Appearance</c>), so on a two-machine session each side drew two identical
    /// ponies — the host's colour — and the character picker changed nothing anyone else could see.
    /// Appearance is a property of the character, so it travels with the character.</para>
    ///
    /// <para><b>Kept as bytes, not as a <c>CharacterAppearance</c>.</b> This file has no
    /// <c>UnityEngine</c> reference, which is what lets the offline fixture compile and execute it.
    /// A field of the runtime type would drag the whole engine assembly into the pure layer for the
    /// sake of twenty bytes.</para>
    /// </summary>
    [Serializable]
    public struct SimPeerAppearance : IEquatable<SimPeerAppearance>
    {
        /// <summary>The style indices are <c>[Range(1, 10)]</c> in the runtime model, and the assembler
        /// indexes sprite tables by them. A value outside the range is a corrupt or older record, so
        /// it is clamped on read rather than refused: a mane index is not worth dropping a character
        /// sheet over, and an out-of-range index would throw inside the renderer.</summary>
        public const byte MinStyle = 1;
        public const byte MaxStyle = 10;

        public SimPeerColor Fur;
        public SimPeerColor PrimaryHair;
        public SimPeerColor SecondaryHair;
        public SimPeerColor Eye;
        public SimPeerColor Magic;

        public byte HairStyle;
        public byte EyeStyle;
        public bool ShowSecondaryHair;

        public readonly void WriteTo(BinaryWriter writer)
        {
            Fur.WriteTo(writer);
            PrimaryHair.WriteTo(writer);
            SecondaryHair.WriteTo(writer);
            Eye.WriteTo(writer);
            Magic.WriteTo(writer);
            writer.Write(HairStyle);
            writer.Write(EyeStyle);
            writer.Write(ShowSecondaryHair);
        }

        public static SimPeerAppearance ReadFrom(BinaryReader reader)
        {
            return new SimPeerAppearance
            {
                Fur = SimPeerColor.ReadFrom(reader),
                PrimaryHair = SimPeerColor.ReadFrom(reader),
                SecondaryHair = SimPeerColor.ReadFrom(reader),
                Eye = SimPeerColor.ReadFrom(reader),
                Magic = SimPeerColor.ReadFrom(reader),
                HairStyle = ClampStyle(reader.ReadByte()),
                EyeStyle = ClampStyle(reader.ReadByte()),
                ShowSecondaryHair = reader.ReadBoolean(),
            };
        }

        private static byte ClampStyle(byte value) =>
            value < MinStyle ? MinStyle : (value > MaxStyle ? MaxStyle : value);

        public readonly bool Equals(SimPeerAppearance other) =>
            Fur.Equals(other.Fur) && PrimaryHair.Equals(other.PrimaryHair)
            && SecondaryHair.Equals(other.SecondaryHair) && Eye.Equals(other.Eye)
            && Magic.Equals(other.Magic) && HairStyle == other.HairStyle
            && EyeStyle == other.EyeStyle && ShowSecondaryHair == other.ShowSecondaryHair;
        public override readonly bool Equals(object obj) =>
            obj is SimPeerAppearance other && Equals(other);
        public override readonly int GetHashCode() =>
            unchecked(Fur.GetHashCode() * 397 ^ HairStyle * 31 ^ EyeStyle);
    }

    /// <summary>
    /// Client → host, reliable: everything the host needs to simulate this peer's body honestly.
    ///
    /// <para><b>The defect this closes.</b> A peer body on the host is built with
    /// <c>new UnitStats()</c> — 100 hp, 100 mana, no armour, no perks — because the host has never been
    /// told anything else. So a level-10 character took damage like a level-1, a damage perk added
    /// nothing to the rounds the host fired on their behalf, and the mount could not spend ammo that
    /// lived on another machine. Three separate source comments recorded that as owed; this is the
    /// message that pays it.</para>
    ///
    /// <para><b>Inputs, not outputs.</b> The payload carries what the character sheet <i>is</i> —
    /// level, xp, the organ ceilings, skills, perks, and what they own — not the forty derived floats
    /// (<c>damage</c>, <c>armor</c>, <c>crit</c>, <c>vulner</c>) those produce. The host rebuilds the
    /// derived layer with the same <c>CharacterStats.RecalculateStats()</c> the client uses, so the two
    /// machines cannot disagree about what a perk means; sending the outputs would freeze one build's
    /// arithmetic into the wire and drift silently the first time a perk formula changed.</para>
    ///
    /// <para><b>Revision, not sequence.</b> <see cref="Revision"/> is the peer's own counter for
    /// "which version of my loadout this is". The envelope sequence already orders delivery; this one
    /// lets the host refuse a loadout older than the one it holds even if it arrives on a retransmit,
    /// and lets it report "stale loadout" as a distinct fault from "malformed".</para>
    /// </summary>
    [Serializable]
    public struct SimPeerLoadout
    {
        /// <summary>Matches <c>SimDropItemRequest.MaxItemIdLength</c>: one id length for the whole wire.</summary>
        public const int MaxContentIdLength = SimDropItemRequest.MaxItemIdLength;

        /// <summary>Ceilings on every array. A forged length prefix must not allocate without bound.</summary>
        public const int MaxSkills = 64;
        public const int MaxPerks = 128;
        public const int MaxStacks = 512;

        /// <summary>A stack larger than this is a forged or corrupt row, not a player's backpack.</summary>
        public const int MaxStackQuantity = 1_000_000;

        /// <summary>A display name is a label, not a paragraph: 32 is the width the roster's own names
        /// fit in twice over. A longer one is refused rather than truncated, because a truncated name
        /// is a different character's name.</summary>
        public const int MaxDisplayNameLength = 32;

        public uint Revision;

        // The RPGSaveData scalars. Same fields, same meanings, flat on the wire.
        public int Level;
        public int Xp;
        public float MaxHp;
        public float MaxMana;
        public float OrganMaxHp;
        public float HeadHp;
        public float TorsHp;
        public float LegsHp;
        public float BloodHp;
        public float ManaHp;

        public SimPeerSkill[] Skills;
        public SimPeerPerk[] Perks;

        /// <summary>Consumables and ammo. Ammo is an item row here exactly as it is in the inventory.</summary>
        public SimPeerItemStack[] Items;
        public SimPeerItemStack[] Weapons;
        public SimPeerItemStack[] Armors;

        public string EquippedWeaponId;
        public string EquippedArmorId;

        /// <summary>The peer's character name, as the roster spells it. Cosmetic to the sim and
        /// load-bearing to every diagnostic that has to say which peer a body is.</summary>
        public string DisplayName;

        /// <summary>How the peer's body is drawn on the OTHER machine. See <see cref="SimPeerAppearance"/>
        /// for why this travels with the loadout.</summary>
        public SimPeerAppearance Appearance;

        public readonly void WriteTo(BinaryWriter writer)
        {
            writer.Write(Revision);
            writer.Write(Level);
            writer.Write(Xp);
            writer.Write(MaxHp);
            writer.Write(MaxMana);
            writer.Write(OrganMaxHp);
            writer.Write(HeadHp);
            writer.Write(TorsHp);
            writer.Write(LegsHp);
            writer.Write(BloodHp);
            writer.Write(ManaHp);

            WriteSkillRows(writer, Skills);
            WritePerkRows(writer, Perks);
            WriteStackRows(writer, Items);
            WriteStackRows(writer, Weapons);
            WriteStackRows(writer, Armors);

            writer.Write(EquippedWeaponId ?? string.Empty);
            writer.Write(EquippedArmorId ?? string.Empty);

            // Appended, not inserted: v14 is the version that knows these fields, so the guard rejects
            // a v13 peer before a byte is interpreted either way. Appending keeps the encoder readable
            // as a diff against v13 for anyone bisecting a wire dump.
            writer.Write(DisplayName ?? string.Empty);
            Appearance.WriteTo(writer);
        }

        private static void WriteSkillRows(BinaryWriter writer, SimPeerSkill[] rows)
        {
            int count = rows?.Length ?? 0;
            writer.Write(count);
            for (int i = 0; i < count; i++) rows[i].WriteTo(writer);
        }

        private static void WritePerkRows(BinaryWriter writer, SimPeerPerk[] rows)
        {
            int count = rows?.Length ?? 0;
            writer.Write(count);
            for (int i = 0; i < count; i++) rows[i].WriteTo(writer);
        }

        private static void WriteStackRows(BinaryWriter writer, SimPeerItemStack[] rows)
        {
            int count = rows?.Length ?? 0;
            writer.Write(count);
            for (int i = 0; i < count; i++) rows[i].WriteTo(writer);
        }

        public static SimPeerLoadout ReadFrom(BinaryReader reader)
        {
            var value = new SimPeerLoadout
            {
                Revision = reader.ReadUInt32(),
                Level = reader.ReadInt32(),
                Xp = reader.ReadInt32(),
                MaxHp = ReadFinite(reader, "MaxHp"),
                MaxMana = ReadFinite(reader, "MaxMana"),
                OrganMaxHp = ReadFinite(reader, "OrganMaxHp"),
                HeadHp = ReadFinite(reader, "HeadHp"),
                TorsHp = ReadFinite(reader, "TorsHp"),
                LegsHp = ReadFinite(reader, "LegsHp"),
                BloodHp = ReadFinite(reader, "BloodHp"),
                ManaHp = ReadFinite(reader, "ManaHp"),
            };

            value.Skills = ReadRows(reader, MaxSkills, SimPeerSkill.ReadFrom);
            value.Perks = ReadRows(reader, MaxPerks, SimPeerPerk.ReadFrom);
            value.Items = ReadRows(reader, MaxStacks, SimPeerItemStack.ReadFrom);
            value.Weapons = ReadRows(reader, MaxStacks, SimPeerItemStack.ReadFrom);
            value.Armors = ReadRows(reader, MaxStacks, SimPeerItemStack.ReadFrom);

            string weaponId = reader.ReadString();
            string armorId = reader.ReadString();
            if (weaponId.Length > MaxContentIdLength || armorId.Length > MaxContentIdLength)
                throw new InvalidDataException("PeerLoadout carries an over-long equipped id.");

            value.EquippedWeaponId = weaponId;
            value.EquippedArmorId = armorId;

            string displayName = reader.ReadString();
            if (displayName.Length > MaxDisplayNameLength)
                throw new InvalidDataException("PeerLoadout carries an over-long display name.");

            value.DisplayName = displayName;
            value.Appearance = SimPeerAppearance.ReadFrom(reader);

            // A level below 1 is not a character; it is a truncated or forged record. Refusing here
            // rather than clamping keeps "the host silently believes a broken sheet" out of the fault
            // space — the sender can only produce >= 1.
            //
            // The three ceilings are checked too, because they are what <c>RPGSaveData.Validate</c>
            // refuses: a loadout the host's own loader would reject must be a counted wire refusal,
            // not an error log from deep inside the RPG model on a machine with no user watching.
            if (value.Level < 1 || value.MaxHp <= 0f || value.MaxMana <= 0f || value.OrganMaxHp <= 0f)
                throw new InvalidDataException("PeerLoadout carries an impossible character sheet.");

            return value;
        }

        private static T[] ReadRows<T>(BinaryReader reader, int max, Func<BinaryReader, T> readRow)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > max)
                throw new InvalidDataException("PeerLoadout declares an absurd row count.");

            var rows = new T[count];
            for (int i = 0; i < count; i++) rows[i] = readRow(reader);
            return rows;
        }

        private static float ReadFinite(BinaryReader reader, string field)
        {
            float value = reader.ReadSingle();
            if (float.IsNaN(value) || float.IsInfinity(value))
                throw new InvalidDataException($"PeerLoadout carries a non-finite {field}.");
            return value;
        }
    }

    /// <summary>Host-side consumer of an announced peer loadout.</summary>
    public interface ISimPeerLoadoutSink
    {
        void OnPeerLoadout(uint peerId, byte slot, in SimPeerLoadout loadout);
    }

    /// <summary>Strict single-payload codecs. Each refuses trailing bytes, so a corrupted kind cannot
    /// be read as a shorter message that happens to parse.</summary>
    public static class SimReplicationPayloadSerializer
    {
        public static byte[] Serialize(SimJoinRequest value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimJoinAccept value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimJoinReject value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimBaselineChunk value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimSnapshotAck value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimInterestUpdate value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimPlayerCommandBatch value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimPeerRoomTransition value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimTakeDropRequest value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimDropItemRequest value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimGrantItem value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimLandExpansion value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimLandTransition value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimPeerLeft value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimPeerLoadout value) => Write(w => value.WriteTo(w));

        public static byte[] Serialize(SimScriptPresentation value) => Write(w => value.WriteTo(w));

        public static byte[] Serialize(SimCampaignState value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimCampaignTrigger value) => Write(w => value.WriteTo(w));
        public static byte[] Serialize(SimCampaignQuest value) => Write(w => value.WriteTo(w));

        public static SimScriptPresentation ReadScriptPresentation(byte[] bytes) =>
            Read(SimScriptPresentation.ReadFrom, bytes);

        public static SimCampaignState ReadCampaignState(byte[] bytes) =>
            Read(SimCampaignState.ReadFrom, bytes);

        public static SimCampaignTrigger ReadCampaignTrigger(byte[] bytes) =>
            Read(SimCampaignTrigger.ReadFrom, bytes);

        public static SimCampaignQuest ReadCampaignQuest(byte[] bytes) =>
            Read(SimCampaignQuest.ReadFrom, bytes);

        private static byte[] Write(Action<BinaryWriter> body)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                body(writer);
                writer.Flush();
                return stream.ToArray();
            }
        }

        /// <summary>
        /// Reads one command window. <paramref name="maxCommands"/> is supplied by the session layer,
        /// not invented here: the pure endpoint owns no transport constant, and a forged length prefix
        /// must not be able to allocate an unbounded array.
        /// </summary>
        public static SimPlayerCommandBatch ReadPlayerCommandBatch(byte[] bytes, int maxCommands) =>
            Read(reader => SimPlayerCommandBatch.ReadFrom(reader, maxCommands), bytes);

        public static SimJoinRequest ReadJoinRequest(byte[] bytes) => Read(SimJoinRequest.ReadFrom, bytes);
        public static SimJoinAccept ReadJoinAccept(byte[] bytes) => Read(SimJoinAccept.ReadFrom, bytes);
        public static SimJoinReject ReadJoinReject(byte[] bytes) => Read(SimJoinReject.ReadFrom, bytes);
        public static SimBaselineChunk ReadBaselineChunk(byte[] bytes) => Read(SimBaselineChunk.ReadFrom, bytes);
        public static SimSnapshotAck ReadSnapshotAck(byte[] bytes) => Read(SimSnapshotAck.ReadFrom, bytes);
        public static SimInterestUpdate ReadInterestUpdate(byte[] bytes) => Read(SimInterestUpdate.ReadFrom, bytes);
        public static SimPeerRoomTransition ReadPeerRoomTransition(byte[] bytes) =>
            Read(SimPeerRoomTransition.ReadFrom, bytes);
        public static SimTakeDropRequest ReadTakeDropRequest(byte[] bytes) =>
            Read(SimTakeDropRequest.ReadFrom, bytes);
        public static SimDropItemRequest ReadDropItemRequest(byte[] bytes) =>
            Read(SimDropItemRequest.ReadFrom, bytes);
        public static SimGrantItem ReadGrantItem(byte[] bytes) =>
            Read(SimGrantItem.ReadFrom, bytes);
        public static SimLandExpansion ReadLandExpansion(byte[] bytes) =>
            Read(SimLandExpansion.ReadFrom, bytes);
        public static SimLandTransition ReadLandTransition(byte[] bytes) =>
            Read(SimLandTransition.ReadFrom, bytes);
        public static SimPeerLeft ReadPeerLeft(byte[] bytes) =>
            Read(SimPeerLeft.ReadFrom, bytes);
        public static SimPeerLoadout ReadPeerLoadout(byte[] bytes) =>
            Read(SimPeerLoadout.ReadFrom, bytes);

        private static T Read<T>(Func<BinaryReader, T> body, byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                T value = body(reader);
                if (stream.Position != stream.Length)
                {
                    throw new InvalidDataException("Trailing bytes after replication payload.");
                }
                return value;
            }
        }
    }
}
