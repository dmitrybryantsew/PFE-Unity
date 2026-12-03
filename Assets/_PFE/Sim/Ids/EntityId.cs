using System;

namespace PFE.Core.Ids
{
    /// <summary>
    /// Deterministic, stable runtime entity identifier.
    /// Wraps a 64-bit FNV-1a hash for fast O(1) equality and lookups on hot paths,
    /// while preserving the structured debug string for serialization and inspection.
    ///
    /// Schemes:
    ///   - Room spawns: roomId:spawnType:spawnIndex (e.g. "r_03_07:enemy_grunt:002")
    ///   - Players: player:slotIndex (e.g. "player:0")
    ///   - Runtime ephemerals: runtime:tickIndex:counter (e.g. "runtime:1420:001")
    /// </summary>
    [Serializable]
    public readonly struct EntityId : IEquatable<EntityId>, IComparable<EntityId>
    {
        public readonly ulong Hash;
        public readonly string DebugString;

        public bool IsValid => Hash != 0;

        public static readonly EntityId Empty = new EntityId(0, string.Empty);

        public EntityId(ulong hash, string debugString)
        {
            Hash = hash;
            DebugString = debugString ?? string.Empty;
        }

        /// <summary>Creates an ID for a static or procedural room spawn.</summary>
        public static EntityId CreateForRoomSpawn(string roomId, string spawnType, int spawnIndex)
        {
            string idString = $"{roomId}:{spawnType}:{spawnIndex:D3}";
            return new EntityId(ComputeFnv1a64(idString), idString);
        }

        /// <summary>Creates a cross-room player entity ID.</summary>
        public static EntityId CreateForPlayer(int slotIndex = 0)
        {
            string idString = $"player:{slotIndex}";
            return new EntityId(ComputeFnv1a64(idString), idString);
        }

        /// <summary>
        /// How many player slots <see cref="PlayerSlotOf"/> recognizes. A bound on an identity test,
        /// not a gameplay limit: the port's peer slots are few and fixed, and a session with more
        /// players than this simply loses the classification for the extras.
        /// </summary>
        public const int MaxPlayerSlots = 8;

        /// <summary>
        /// <c>player:0…player:7</c> as hashes, built once. <see cref="PlayerSlotOf"/> runs once per unit
        /// record per snapshot, so it must not format a string: the naive
        /// <c>ComputeFnv1a64("player:" + slot)</c> allocates eight strings per call and would put a
        /// per-record GC allocation on the client's snapshot path.
        /// </summary>
        private static ulong[] _playerKeyCache;

        /// <summary>
        /// The player slot this hash belongs to, or <b>-1</b> when it is not a player id.
        ///
        /// <para><b>Why this is a number test and not a string test.</b> The receiving side of a
        /// snapshot has never seen the host's id strings — a unit record arrives as a hash and a room
        /// key. <c>player:N</c> is the one id scheme both processes can reproduce from nothing, so it
        /// is the only one that can be recognized from the number alone. That matters because a player
        /// record is <b>not</b> an NPC: it is consumed by the per-peer body channel
        /// (<c>PfeRemoteBody.ApplyState</c>), and a consumer that treats it as a mirrorable unit reports
        /// it as an unmatched unit forever. The play-test's client logged 1872 of those in 65 seconds
        /// for exactly this reason — one host player record per snapshot.</para>
        ///
        /// <para>Zero is never a player: it is the anonymous hash, and classifying it as a player would
        /// hide the anonymous case behind a healthy-looking skip.</para>
        /// </summary>
        public static int PlayerSlotOf(ulong hash)
        {
            if (hash == 0UL) return -1;

            ulong[] keys = _playerKeyCache;
            if (keys == null)
            {
                keys = new ulong[MaxPlayerSlots];
                for (int slot = 0; slot < MaxPlayerSlots; slot++)
                {
                    keys[slot] = ComputeFnv1a64("player:" + slot);
                }

                _playerKeyCache = keys;
            }

            for (int slot = 0; slot < keys.Length; slot++)
            {
                if (keys[slot] == hash) return slot;
            }

            return -1;
        }

        /// <summary>Creates an ephemeral runtime entity ID tied to simulation tick.</summary>
        public static EntityId CreateRuntime(long tickIndex, int counter)
        {
            string idString = $"runtime:{tickIndex}:{counter:D3}";
            return new EntityId(ComputeFnv1a64(idString), idString);
        }

        /// <summary>Parses or reconstructs an EntityId from a serialized string.</summary>
        public static EntityId FromString(string text)
        {
            if (string.IsNullOrEmpty(text)) return Empty;
            return new EntityId(ComputeFnv1a64(text), text);
        }

        /// <summary>
        /// 64-bit FNV-1a hash algorithm. Fast, deterministic, non-cryptographic.
        /// </summary>
        public static ulong ComputeFnv1a64(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= (byte)text[i];
                hash = unchecked(hash * 1099511628211UL);
            }
            return hash != 0 ? hash : 1;
        }

        public bool Equals(EntityId other) => Hash == other.Hash;

        public override bool Equals(object obj) => obj is EntityId other && Equals(other);

        public override int GetHashCode() => Hash.GetHashCode();

        public int CompareTo(EntityId other) => Hash.CompareTo(other.Hash);

        public override string ToString() => string.IsNullOrEmpty(DebugString) ? Hash.ToString("X16") : DebugString;

        public static bool operator ==(EntityId left, EntityId right) => left.Hash == right.Hash;

        public static bool operator !=(EntityId left, EntityId right) => left.Hash != right.Hash;
    }
}
