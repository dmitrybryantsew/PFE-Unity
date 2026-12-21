using System;
using System.IO;

namespace PFE.Sim.State
{
    /// <summary>
    /// The versioned wire codec for <see cref="SimSnapshot"/> вЂ” Phase 1.4 of the multiplayer readiness
    /// plan (F-01/F-02/F-06). Turns a snapshot into a self-describing byte payload and back, with the
    /// staleness guards the readiness doc's round-trip acceptance (В§8 row 1.4, В§11 item 1) requires.
    ///
    /// <para><b>Wire layout.</b> A fixed-size magic, then the protocol version, then the body:
    /// <code>
    ///   [0..3]  magic "PFES"                  вЂ” not a snapshot at all if absent
    ///   [4..7]  uint   ProtocolVersion        вЂ” reject if != CurrentProtocolVersion
    ///   [8..]   SimSnapshot body              вЂ” header scalars, per-room deltas (each ending with its
    ///                                          opened-container set, v7), then the reliable
    ///                                          tile-mutation journal (v4)
    /// </code>
    ///
    /// The version is read <i>before</i> any body field, so an incompatible peer is rejected before a
    /// single record is interpreted (Remains <c>ProtocolAdmission</c>). The body is written by the
    /// records' own <c>WriteTo</c>/<c>ReadFrom</c> in declaration order вЂ” both ends must agree, which
    /// is exactly what the version number exists to flag when the layout changes.</para>
    ///
    /// <para><b>Determinism and endianness.</b> <see cref="BinaryWriter"/>/<see cref="BinaryReader"/>
    /// are little-endian on every platform PFE targets, and the field order is fixed by the records, so
    /// the same snapshot always serializes to the same bytes on host and client. This is what makes the
    /// В§8 acceptance вЂ” <c>serialize в†’ deserialize в†’ state hash</c> вЂ” meaningful.</para>
    ///
    /// <para><b>Strict reads.</b> Every read is bounds-checked: a truncated payload throws
    /// <see cref="EndOfStreamException"/> rather than silently fabricating state, and a payload with
    /// trailing bytes after the last record is rejected as corrupt. A negative or absurd length prefix
    /// is rejected as corrupt rather than trusted to allocate. These are the corruption cases В§11 item
    /// 1 names (truncated delta, plus the wrong-version case the header handles); each gets its own
    /// failing assertion in the round-trip tests.</para>
    ///
    /// <para><b>Pure C#.</b> No <c>UnityEngine</c> вЂ” the codec lives in <c>PFE.Sim</c> beside the
    /// records so it can be exercised headless and so the snapshot never depends on the view layer.</para>
    /// </summary>
    public static class SimSnapshotSerializer
    {
        /// <summary>The only wire version this build can read. Bump when the record layout changes in
        /// an incompatible way; a peer at any other version is rejected.</summary>
        /// <remarks>v2 (2026-11-05, Phase 1.5 / F-02): <c>SimUnitState</c> gained the motor-less
        /// unit's live motion/gait half (Vx/Vy, IsGrounded, DropThroughPlatforms, OverhangLeft/Right,
        /// SupportCarryX/Y), written between <c>FacingDirection</c> and <c>Health</c>. A v1 reader
        /// would misalign every subsequent field, so the version guard must reject it before any
        /// body field is interpreted.
        ///
        /// <para>v3 (2026-11-08, Phase 3.3): <c>SimProjectileState</c> gained <c>Kind</c>, written
        /// immediately after <c>DefinitionId</c>. The array is now the <i>transient entity</i> list вЂ”
        /// fired rounds, thrown objects and placed mines вЂ” so a v2 reader would take a grenade's
        /// position bytes as its velocity, and the record would be garbage rather than merely
        /// incomplete.
        ///
        /// <para>v4 (2026-11-09, В§10.2): both gaps landed as incompatible layout changes.
        /// <c>SimDroppedItem</c> gained a host-assigned <c>EntityHash</c> written <b>before</b>
        /// <c>ItemIdHash</c>, and <c>SimSnapshot</c> gained a trailing reliable
        /// <c>SimTileMutation[] TileMutations</c> journal written after <c>Rooms</c>. A v3 reader
        /// would read the first loot id as the content id and then interpret the journal's count as
        /// trailing bytes вЂ” so the version guard must reject before a single record is read.</para>
        ///
        /// <para>v5 (2026-11-10, Phase 5): no snapshot field changed. The version is bumped because
        /// the <b>handshake shares this number</b> (<c>SimReplicationProtocolRules</c>), and the
        /// replication protocol gained a mandatory client в†’ host message kind,
        /// <c>PlayerCommandBatch</c>, plus peerв†’slot admission. A v4 peer would join, receive state,
        /// and never send intent; worse, the host would have no way to tell "old build" from "idle
        /// player". Refusing the peer at the handshake is the only honest answer. The snapshot byte
        /// layout is deliberately unchanged, so no record codec was touched.</para>
        ///
        /// <para>v6 (2026-11-15): no snapshot field changed. The replication protocol gained the
        /// client в†’ host <c>PeerRoomTransition</c> kind: a peer's room change is a discontinuous
        /// teleport that intent-carrying command batches cannot express, and without it the host
        /// simulates the peer's body against the room it already left. A v5 host would count the
        /// envelope as refused forever, so the handshake must reject before either side believes
        /// it is in one session. The snapshot byte layout is deliberately unchanged.</para>
        ///
        /// <para>v7 (2026-11-15, containers): <c>SimRoomDelta</c> gained a trailing
        /// <c>SimObjectState[] LootedObjects</c> вЂ” the authoritative opened-container set. A v6 reader
        /// would finish <c>RemovedEntityHashes</c> and then read this set's length prefix as the
        /// <b>next room's <c>RoomHash</c></b>, silently misaligning every following room and the tile
        /// journal, so the version guard must reject before a single room is read. The command batch
        /// payload also grew (an interact edge plus a <c>(roomHash, spawnIndex)</c> target), which is
        /// another reason the handshake cannot admit a v6 peer.</para>
        /// <para>v8 (2026-11-15, avatar): <c>SimUnitState</c> gained two trailing fields вЂ”
        /// <c>WeaponIdHash</c> and <c>AimAngle</c> вЂ” so a v7 reader would finish
        /// <c>PoseSequence</c> and read the <b>next unit's <c>EntityHash</c></b> (or the room
        /// trailer) as avatar bytes, silently misaligning every following record. The command batch
        /// payload grew the same commit (<c>PlayerCommand.WeaponIdHash</c>), which a v7 host would
        /// re-frame as a second <c>TargetRoomHash</c>, so the handshake must reject before either
        /// side believes it is in one session.</para>
        ///
        /// <para>v9 (2026-11-16, doors): <c>SimRoomDelta</c> gained a trailing
        /// <c>SimDoorState[] DoorStates</c> вЂ” the authoritative open/closed set for every door box
        /// in the room. A v8 reader would finish <c>LootedObjects</c> and read this set's length
        /// prefix as the <b>next room's <c>RoomHash</c></b>, silently misaligning every following
        /// room and the tile journal, so the version guard must reject before a single room is
        /// read. Door state has no command-payload half вЂ” the interact edge that toggles a door
        /// rides the v7 target fields verbatim вЂ” but the delta layout change alone forces the
        /// bump.</para>
        ///
        /// <para>v10 (2026-11-21, wire-format pass): the record codecs changed shape in place.
        /// <c>SimUnitState</c> folds its seven bools into one flags byte and writes
        /// <c>ControllerSlot</c> as a biased ushort, <c>FacingDirection</c>/<c>Faction</c> as
        /// sbytes, <c>DissolveProgress</c>/<c>Digger</c> as bytes and <c>AimAngle</c> as 1/64-degree
        /// fixed point; <c>SimMotorState</c> folds its nine contact/gait bools into one flags
        /// ushort and writes <c>FacingDirection</c>/<c>ActiveLadderDirection</c> as sbytes;
        /// <c>PlayerCommand</c> replaces the 8-byte <c>WeaponIdHash</c> with a 2-byte interned
        /// weapon key and writes the interact target and the teleport cursor only when the
        /// corresponding button bit is set. Every one of those changes re-frames the byte stream,
        /// so a v9 peer would misread the very first record it touched вЂ” the version guard must
        /// reject before a single field is interpreted. The public struct fields are unchanged;
        /// only the encoding did.</para>
        /// <para>v11 (2026-12-03, MP sync + loot + world coordination): <c>SimSnapshot</c> gained
        /// <c>AckedCommandTick</c> in its header for tick-aligned prediction reconciliation, and the
        /// replication envelope gained reliable messages for authoritative loot pickup/drop/grant,
        /// procedural land expansion, coordinated land transitions, peer departure, and heartbeats.</para>
        /// <para>v12 (2026-12-06, peer loadout): the envelope gained <c>PeerLoadout</c> (kind 17), the
        /// client's character as the host must simulate it. It is admitted on the reliable uplink, so a
        /// v11 host would refuse it as an unknown kind while still believing the session is healthy вЂ”
        /// exactly the "silently ignores the kind" case the version guard exists for. The snapshot
        /// record itself is unchanged; the bump is the kind's, and the two numbers must move together
        /// or a v12 peer would pass the handshake and then have its loadout dropped.</para>
        /// <para>v13 (2026-12-06, host-owned land difficulty): <c>SimLandTransition</c> gained
        /// <c>RunDifficulty</c>, the host's resolved <c>param3</c>. It is an <c>int</c> in the middle of
        /// the record, so a v12 reader would take the following field's bytes as part of it вЂ” not a
        /// dropped message but a silently different world. The client now builds at the host's
        /// difficulty instead of deriving one from its own level.</para>
        /// <para>v14 (2026-12-06, peer appearance): <c>SimPeerLoadout</c> gained <c>DisplayName</c> and
        /// <c>Appearance</c>, appended after the equipped ids. A remote body was assembled from the
        /// local rig, so both machines drew two copies of the host's pony and the character picker was
        /// invisible to the other side. The fields are appended rather than inserted, so the bump is
        /// about the guard and not about reframing: a v13 host would have read a complete v13 record
        /// and then found trailing bytes, which the strict decoder refuses вЂ” a counted malformed
        /// loadout rather than a silently default-coloured peer.</para>
        /// <para>v15 (2026-12-08, procedural launch): <c>SimLandTransition</c> gained
        /// <c>HasProceduralLaunch</c>, <c>ProceduralSeed</c>, <c>ProceduralBiome</c> and
        /// <c>ProceduralSettings</c>. A mod procedural land is a pure function of (seed, biome,
        /// settings) and only the land id used to travel, so every machine rolled its own seed and
        /// read its own Mods tab: host and client both stood in "Random Rooms" and in two unrelated
        /// dungeons. The fields are appended, so the bump is again about the guard вЂ” a v14 peer would
        /// read a complete v14 record and be refused for trailing bytes rather than build a
        /// plausible world that is not the host's.</para>
        /// <para>v16 (2026-12-11, zebra cloak): <c>SimUnitState</c> gained <c>CloakAlpha</c>, one byte
        /// appended after <c>AimAngle</c>. The zebra's invisibility is the enemy's whole mechanic, and
        /// it is a per-tick <i>fade</i> the client cannot derive: a mirrored zebra's brain is stopped,
        /// so nothing on that machine advances it. Left local, the host drew a vanishing assassin and
        /// every client drew a solid one. Appended, so a v15 peer reads a complete v15 record and is
        /// then refused for trailing bytes вЂ” the strict decoder turns a missing field into a counted
        /// malformed snapshot instead of an enemy that is always visible.</para>
        /// <para>v17 (2026-12-12, script presentation): a new message kind,
        /// <c>SimReplicationMessageKind.ScriptPresentation</c> (18). Scripts became host-only so that
        /// two peers could not author the same quest flag, which also took the cutscene's dialogue, its
        /// control lock and its blackout away from the client. The kind carries them back as
        /// presentation only. A v16 peer would refuse kind 18 at the admission ceiling and count it as
        /// an unknown envelope, so the handshake must refuse the pairing outright вЂ” hence the bump.
        /// The snapshot record itself is unchanged, which is exactly why the guard, not the layout, is
        /// the reason.</para>
        /// <para>v18 (2026-12-12, co-op Debt): <c>SimUnitState</c> gained <c>DebtProgress</c>, one byte
        /// appended after <c>CloakAlpha</c>. A permadeath revive leaves a Debt on the player, and while
        /// it is there the host refuses to let a teammate revive them again вЂ” so a client that could not
        /// see it would draw a live "hold E" prompt over a body the host will not accept. Appended, so a
        /// v17 peer reads a complete v17 record and is then refused for trailing bytes, which turns a
        /// missing field into a counted malformed snapshot rather than a revive prompt that never
        /// works.</para>
        /// <para>v19 (2026-12-15, client intents): <c>PlayerCommand</c> gained the quick-grenade key
        /// (<c>G</c>), the two supportive-spell cast bits with their conditional
        /// <c>(SpellIdHash, SpellTargetX/Y)</c> block, and a unit-target interact edge with its
        /// conditional <c>TargetEntityHash</c> block. A v18 host would read the caste/throw bits as
        /// part of the fixed head and then mis-frame every following command in the batch, so the
        /// handshake must reject before interpreting a payload. The snapshot record itself is
        /// unchanged.</para>
        /// <para>v20 (2026-12-15, campaign sync): the envelope gained three reliable host в†’ client
        /// kinds вЂ” <c>CampaignState</c> (19), <c>CampaignFlag</c> (20) and <c>CampaignQuest</c> (21).
        /// They carry the host's trigger table, quest progress and land/mission/checkpoint state to a
        /// joining or live client so it stops sitting on its own new-game defaults and reporting
        /// <c>CampaignDivergence</c>. A v19 host would drop the kinds as unknown envelopes, so the
        /// handshake must reject before either side believes it is in one session. The snapshot record
        /// itself is unchanged.</para>
        /// <para>v21 (2026-12-20, mirrored dissolve): <c>SimUnitState</c> gained <c>DissolveTip</c>, one
        /// byte appended after <c>DebtProgress</c>. <c>IsDissolving</c> and <c>DissolveProgress</c>
        /// already carried the countdown, but a client that could not name the preset drew every
        /// enemy's dissolve with the wrong colour ramp and glow. Appended, so a v20 peer reads a
        /// complete v20 record and is then refused for trailing bytes вЂ” the strict decoder turns a
        /// missing field into a counted malformed snapshot rather than a wrong-coloured corpse.</para>
        /// <para>v22 (robot faction replication): <c>SimUnitState</c> gained the appended robot block
        /// (flags, aux, state, angle, lamp, events, transmitter, shield HP), <c>SimObjectState</c>
        /// gained <c>IsOpen</c> (spent robocells), and the snapshot header gained
        /// <c>EnemyActivityCode</c>. All are appended after the v20 prefix; a v20 peer would read the
        /// new bytes as trailing record garbage, so the handshake must refuse it before any byte is
        /// interpreted.</para>
        /// </remarks>
        public const uint CurrentProtocolVersion = 22;

        /// <summary>"PFES" вЂ” PFE Snapshot. Rejects a payload that is not a snapshot at all before the
        /// version is even read.</summary>
        private static readonly byte[] Magic = { (byte)'P', (byte)'F', (byte)'E', (byte)'S' };

        // Per-thread reusable writer state: the host serializes one snapshot per tick per peer, and
        // a fresh MemoryStream + BinaryWriter per call was a steady source of GC pressure on that
        // path. [ThreadStatic] keeps the pooled instances thread-confined without any lock; the
        // streams are never disposed, only rewound вЂ” the same pattern as
        // SimReplicationEnvelopeSerializer. The one allocation that remains in Serialize is the
        // returned byte[] itself, which the envelope contract owns (a payload array of exactly
        // Length bytes); WriteTo(buffer) avoids even that for callers who pool their own buffers.
        [ThreadStatic]
        private static MemoryStream _serializeStream;

        [ThreadStatic]
        private static BinaryWriter _serializeWriter;

        /// <summary>
        /// Serializes <paramref name="snapshot"/> into <paramref name="buffer"/> and returns the
        /// byte count written. The codec allocates nothing: the intermediate writer state is
        /// thread-pooled and the bytes are copied straight out of it. Rent the buffer from
        /// <c>ArrayPool&lt;byte&gt;</c> (or pass any array at least as long as a previous
        /// serialization of a same-sized snapshot).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is null.</exception>
        /// <exception cref="ArgumentException">The buffer is too small for the payload.</exception>
        public static int WriteTo(in SimSnapshot snapshot, byte[] buffer)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));

            MemoryStream stream = RentPooledStream(out BinaryWriter writer);
            WritePayload(writer, in snapshot);
            if (stream.Length > buffer.Length)
            {
                throw new ArgumentException(
                    $"Buffer of {buffer.Length} bytes is too small for a {stream.Length}-byte " +
                    "snapshot payload.", nameof(buffer));
            }
            Buffer.BlockCopy(stream.GetBuffer(), 0, buffer, 0, (int)stream.Length);
            return (int)stream.Length;
        }

        /// <summary>Serialize <paramref name="snapshot"/> to a self-describing byte payload.</summary>
        public static byte[] Serialize(in SimSnapshot snapshot)
        {
            // The thin wrapper over the pooled path вЂ” the returned array is the one allocation the
            // byte[] contract requires (the envelope hands it to the transport verbatim).
            MemoryStream stream = RentPooledStream(out BinaryWriter writer);
            WritePayload(writer, in snapshot);
            return stream.ToArray();
        }

        private static MemoryStream RentPooledStream(out BinaryWriter writer)
        {
            MemoryStream stream = _serializeStream;
            if (stream == null)
            {
                stream = new MemoryStream();
                _serializeStream = stream;
                _serializeWriter = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            }
            stream.Position = 0;
            stream.SetLength(0);
            writer = _serializeWriter;
            return stream;
        }

        private static void WritePayload(BinaryWriter writer, in SimSnapshot snapshot)
        {
            writer.Write(Magic);
            writer.Write(snapshot.ProtocolVersion);
            WriteBody(writer, in snapshot);
            writer.Flush();
        }

        /// <summary>
        /// Deserialize a payload back into a <see cref="SimSnapshot"/>.
        /// </summary>
        /// <exception cref="InvalidDataException">
        /// The payload is not a snapshot (bad magic), is a different protocol version, is truncated, or
        /// has trailing bytes after the last record.
        /// </exception>
        public static SimSnapshot Deserialize(byte[] payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            byte[] magic = ReadExact(reader, Magic.Length, "magic");
            for (int i = 0; i < Magic.Length; i++)
            {
                if (magic[i] != Magic[i])
                {
                    throw new InvalidDataException(
                        "Not a PFE snapshot: bad magic. The payload is corrupt or not a snapshot at all.");
                }
            }

            uint version = ReadUInt32(reader, "protocol version");
            if (version != CurrentProtocolVersion)
            {
                throw new InvalidDataException(
                    $"Unsupported snapshot protocol version {version}; this build reads " +
                    $"{CurrentProtocolVersion}. Rejecting an incompatible peer before interpreting a byte.");
            }

            SimSnapshot snapshot = ReadBody(reader);

            if (stream.Position != stream.Length)
            {
                throw new InvalidDataException(
                    $"Corrupt snapshot: {stream.Length - stream.Position} trailing byte(s) after the " +
                    "last record. The payload does not match the version it claims.");
            }

            return snapshot;
        }

        /// <summary>Convenience for the round-trip acceptance: serialize, deserialize, and return the
        /// state hash of the result. Equal to <c>snapshot.ComputeStateHash()</c> when the codec is
        /// lossless.</summary>
        public static ulong RoundTripStateHash(in SimSnapshot snapshot)
        {
            return Deserialize(Serialize(in snapshot)).ComputeStateHash();
        }

        // в”Ђв”Ђ Body в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private static void WriteBody(BinaryWriter writer, in SimSnapshot snapshot)
        {
            writer.Write(snapshot.TickIndex);
            writer.Write(snapshot.SnapshotSequence);
            writer.Write(snapshot.WorldRevision);
            writer.Write(snapshot.BaselineHash);
            writer.Write(snapshot.AckedCommandTick);
            writer.Write(snapshot.EnemyActivityCode);

            SimRoomDelta[] rooms = snapshot.Rooms;
            writer.Write(rooms?.Length ?? 0);
            if (rooms != null)
            {
                for (int i = 0; i < rooms.Length; i++)
                {
                    rooms[i].WriteTo(writer);
                }
            }

            // Reliable events are written after the deltas, never inside one. The host repeats the
            // whole journal for the current WorldRevision until an ack exists; a v3 reader would see
            // these bytes as trailing garbage, which is exactly what the version guard prevents.
            SimTileMutation[] tileMutations = snapshot.TileMutations;
            writer.Write(tileMutations?.Length ?? 0);
            if (tileMutations != null)
            {
                for (int i = 0; i < tileMutations.Length; i++)
                {
                    tileMutations[i].WriteTo(writer);
                }
            }
        }

        private static SimSnapshot ReadBody(BinaryReader reader)
        {
            var snapshot = new SimSnapshot
            {
                ProtocolVersion = CurrentProtocolVersion,
                TickIndex = ReadInt64(reader, "tick index"),
                SnapshotSequence = ReadUInt32(reader, "snapshot sequence"),
                WorldRevision = ReadInt64(reader, "world revision"),
                BaselineHash = ReadUInt64(reader, "baseline hash"),
                AckedCommandTick = ReadInt64(reader, "acked command tick"),
                EnemyActivityCode = ReadExact(reader, 1, "enemy activity")[0],
            };

            int roomCount = ReadCount(reader, "room count");
            var rooms = new SimRoomDelta[roomCount];
            for (int i = 0; i < roomCount; i++)
            {
                rooms[i] = SimRoomDelta.ReadFrom(reader);
            }
            snapshot.Rooms = rooms;

            int eventCount = ReadCount(reader, "tile mutation count");
            var tileMutations = new SimTileMutation[eventCount];
            for (int i = 0; i < eventCount; i++)
            {
                tileMutations[i] = SimTileMutation.ReadFrom(reader);
            }
            snapshot.TileMutations = tileMutations;
            return snapshot;
        }

        // в”Ђв”Ђ Strict primitives в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>Reads a length/count prefix and rejects a negative or absurd value, so a corrupt
        /// count cannot drive a huge allocation or a nonsense loop.</summary>
        private static int ReadCount(BinaryReader reader, string what)
        {
            int count = ReadInt32(reader, what);
            // A snapshot never legitimately holds more than this many of any one list; the cap turns a
            // corrupt count into a clear error instead of an out-of-memory. 1M is far past any room.
            const int MaxReasonableCount = 1 << 20;
            if (count < 0 || count > MaxReasonableCount)
            {
                throw new InvalidDataException(
                    $"Corrupt snapshot: {what} of {count} is out of range [0, {MaxReasonableCount}].");
            }
            return count;
        }

        private static byte[] ReadExact(BinaryReader reader, int count, string what)
        {
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count)
            {
                throw new InvalidDataException(
                    $"Truncated snapshot: expected {count} byte(s) for {what}, got {bytes.Length}.");
            }
            return bytes;
        }

        private static uint ReadUInt32(BinaryReader reader, string what)
        {
            return BitConverter.ToUInt32(ReadExact(reader, 4, what), 0);
        }

        private static int ReadInt32(BinaryReader reader, string what)
        {
            return BitConverter.ToInt32(ReadExact(reader, 4, what), 0);
        }

        private static long ReadInt64(BinaryReader reader, string what)
        {
            return BitConverter.ToInt64(ReadExact(reader, 8, what), 0);
        }

        private static ulong ReadUInt64(BinaryReader reader, string what)
        {
            return BitConverter.ToUInt64(ReadExact(reader, 8, what), 0);
        }
    }
}
