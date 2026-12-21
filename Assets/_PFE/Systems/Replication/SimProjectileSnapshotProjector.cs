using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Core.Scripting;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Content;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Sim.Units;
using PFE.Systems.Map;
using PFE.Systems.Map.Streaming;
using UnityEngine;
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Systems.Replication
{
    /// <summary>
    /// Phase 3.3 (F-05 closure): the host-side producer of <see cref="SimSnapshot"/> — the first piece
    /// of shipping code that <b>reads</b> the live entity registry.
    ///
    /// <para><b>Why this class exists at all.</b> Phase 3.2 gave every live entity an id and registered
    /// it; rows 3.3 added the sequence/revision fields and the guards that reject a stale packet. None
    /// of that had a consumer: <c>RuntimeEntityIdContext.Registry</c> had no production reader,
    /// <c>IEntityRegistry.GetAll()</c> had no production caller, and no code built a
    /// <see cref="SimSnapshot"/>. A guard with no producer is a guard that can be wrong for a year
    /// without a symptom — this project's most expensive failure mode. The projector closes the loop:
    /// it enumerates the registry every tick and emits the payload the guards are written against.</para>
    ///
    /// <para><b>It runs last on purpose.</b> <see cref="SimTickOrder.ViewAligned"/> is the final slot,
    /// so the snapshot describes the tick's settled state rather than a half-applied one. A projector in
    /// the <c>Projectiles</c> slot would sample before damage resolution and report a round that has
    /// already hit something as still in flight.</para>
    ///
    /// <para><b>Two sources, because entities come in two shapes.</b> <i>Transient</i> entities — a
    /// fired round, a thrown object, a placed mine — are found through
    /// <c>RuntimeEntityIdContext.Registry.GetAll()</c>: none of them has a room record, so the registry
    /// is the only place they exist, and all three reach this class through
    /// <see cref="ISimTransientStateSource"/> rather than three parallel lists. <i>Units</i> are read
    /// from the <see cref="UnitWorld"/> slot array (thread J, Phase 3): the sync pass
    /// (<see cref="UnitRecordSyncSystem"/>) stamps each live unit's record and room attribution into
    /// the dense slots first — position and the avatar extras are view truth, readable only through
    /// the controller, so the registry walk survives inside that pass and nowhere else. Units are
    /// filtered to slots that actually carry an id, and each room's emitted array is sorted by
    /// <c>EntityHash</c>: slot order is not an order two hosts share, and two hosts projecting the
    /// same state must produce byte-identical payloads or the state hash is a coin flip.</para>
    ///
    /// <para><b>Phase 4 connects it to the loop through one interface, not through a transport.</b>
    /// This projector implements <see cref="ISimReplicationSnapshotSource"/>, so
    /// <c>SimReplicationHost</c> can read the snapshot and the reliable journal without knowing that a
    /// <c>MonoBehaviour</c>-adjacent scene walker produced them. The wire itself is a separate
    /// <see cref="ISimReplicationWire"/>; a FishNet adapter lives in the view assembly and is owed to
    /// the owner. Nothing here names FishNet, a socket or a channel — the offline wall must still be
    /// able to execute the whole loop with an in-process loopback wire.</para>
    /// </summary>
    public sealed class SimProjectileSnapshotProjector : IAutoRegisteredSimTickable, ISimReplicationSnapshotSource
    {
        /// <summary>Deterministic order — <c>Dictionary</c> enumeration order is unspecified.</summary>
        private static readonly Comparison<ISimTransientStateSource> ByTransientHash =
            (a, b) => a.SimEntityHash.CompareTo(b.SimEntityHash);

        private readonly List<ISimTransientStateSource> _projectiles =
            new List<ISimTransientStateSource>(64);
        private readonly List<RoomInstance> _rooms = new List<RoomInstance>(4);

        /// <summary>Deterministic order for a room's emitted units, by the same key the old
        /// controller sort used — slot order is not an order two hosts share.</summary>
        private static readonly Comparison<SimUnitState> ByUnitHash =
            (a, b) => a.EntityHash.CompareTo(b.EntityHash);

        /// <summary>The <see cref="IComparer{T}"/> shape of <see cref="ByUnitHash"/> — the range
        /// overload of <c>Array.Sort</c> takes a comparer, not a comparison delegate.</summary>
        private sealed class UnitHashComparer : IComparer<SimUnitState>
        {
            public static readonly UnitHashComparer Instance = new UnitHashComparer();

            public int Compare(SimUnitState x, SimUnitState y) => ByUnitHash(x, y);
        }

        /// <summary>
        /// One unit the sync pass stamped and this tick may emit: the record copy plus the room
        /// attribution key (0 = in no room). Value type, reused through <see cref="_unitScratch"/>,
        /// so collecting the live slots costs no allocation in steady state.
        /// </summary>
        private readonly struct ProjectedUnit
        {
            public readonly SimUnitState State;
            public readonly ulong RoomKey;

            public ProjectedUnit(SimUnitState state, ulong roomKey)
            {
                State = state;
                RoomKey = roomKey;
            }
        }

        private readonly List<ProjectedUnit> _unitScratch = new List<ProjectedUnit>(64);

        /// <summary>
        /// One transient captured since the last <see cref="ConsumeFrame"/>. Fast rounds (e.g. sniper
        /// shots against a nearby wall) can spawn and impact on an odd sim tick between 15 Hz
        /// snapshots; retaining them until the host actually consumes the frame guarantees every shot
        /// appears on clients and triggers remote weapon fire animations.
        /// </summary>
        private readonly struct RetainedProjectile
        {
            public readonly SimProjectileState State;
            public readonly ulong RoomKey;

            public RetainedProjectile(SimProjectileState state, ulong roomKey)
            {
                State = state;
                RoomKey = roomKey;
            }
        }

        private static readonly Comparison<RetainedProjectile> ByRetainedProjectileHash =
            (a, b) => a.State.EntityHash.CompareTo(b.State.EntityHash);

        private readonly List<RetainedProjectile> _unconsumedProjectiles =
            new List<RetainedProjectile>(32);

        /// <summary>
        /// Deterministic order for loot: <c>List</c> order follows drop time, which differs between two
        /// hosts that dropped the same items in a different order. Keyed on the host-assigned id, which
        /// is the one thing that is the same on both sides.
        /// </summary>
        private static readonly Comparison<DroppedItemInstance> ByDroppedItemHash =
            (a, b) => a.entityHash.CompareTo(b.entityHash);

        /// <summary>
        /// Deterministic order for opened containers: <c>spawnIndex</c> ascending. The index is the
        /// receiver's key and the only ordering two hosts are guaranteed to share — <c>room.objects</c>
        /// order is not stable because <c>RemoveObject</c> closes gaps in it.
        /// </summary>
        private static readonly Comparison<ObjectInstance> ByObjectSpawnIndex =
            (a, b) => a.spawnIndex.CompareTo(b.spawnIndex);

        /// <summary>
        /// The tile journal and its room subscriptions — §10.2 gap 1's producer.
        ///
        /// <para><b>Constructed here rather than injected.</b> It has exactly one consumer, which is this
        /// class, and it owns scene state (subscriptions on live <c>RoomInstance</c> objects) that a
        /// container singleton would outlive. A DI registration would add a lifetime to reason about and
        /// buy nothing.</para>
        /// </summary>
        private readonly SimTileJournalHost _journalHost = new SimTileJournalHost();

        private readonly List<DroppedItemInstance> _droppedScratch = new List<DroppedItemInstance>(16);
        private readonly List<ObjectInstance> _objectScratch = new List<ObjectInstance>(16);

        /// <summary>
        /// The live-view list — kept for the F-12 readback (<see cref="LiveUnitViewCount"/>) only;
        /// unit projection itself reads the world, and the registry enumeration that feeds the sync
        /// pass lives in <see cref="UnitRecordSyncSystem"/>.
        /// </summary>
        private readonly UnitViewRegistry _unitViews;

        /// <summary>
        /// The entity-id service the registry walk reads — thread E's instance-level replacement for
        /// the static <c>RuntimeEntityIdContext.Registry</c>. Optional for the same fixture reason as
        /// <paramref name="unitViews"/>; when null the walk falls back to
        /// <see cref="RuntimeEntityIdContext.Active"/>, which the lifetime scope's Bind points at the
        /// same singleton, so both paths enumerate one registry.
        /// </summary>
        private readonly RuntimeEntityIdService _entityIds;

        /// <summary>
        /// The unit store the sync pass stamps and unit projection reads — thread J, Phase 3's
        /// replacement for this class's own registry walk. Optional so the offline fixtures that
        /// build the projector around a fake loop keep compiling; a null world (or one the sync
        /// never stamped) projects zero units, the same answer a missing registry gave before.
        /// </summary>
        private readonly UnitWorld _unitWorld;

        /// <summary>
        /// The stamping pass the tick drives before reading the slots. Optional for the fixture
        /// reason as everything else here; production registers it beside this projector and
        /// VContainer fills it in.
        /// </summary>
        private readonly UnitRecordSyncSystem _recordSync;

        /// <summary>The service the registry walk enumerates — injected when present, ambient otherwise.</summary>
        private RuntimeEntityIdService EntityIds => _entityIds ?? RuntimeEntityIdContext.Active;

        /// <summary>How many live views the registry currently tracks — the net session's F-12 readback,
        /// replacing the static <c>UnitViewRegistry.Count</c> the overlay used to read.</summary>
        public int LiveUnitViewCount => _unitViews != null ? _unitViews.Count : 0;

        /// <summary>
        /// All parameters are optional so the offline fixtures that build the projector around a
        /// fake loop keep compiling; production registers each as a container singleton and
        /// VContainer fills them in.
        /// </summary>
        public SimProjectileSnapshotProjector(
            UnitViewRegistry unitViews = null,
            RuntimeEntityIdService entityIds = null,
            UnitWorld unitWorld = null,
            UnitRecordSyncSystem recordSync = null)
        {
            _unitViews = unitViews;
            _entityIds = entityIds;
            _unitWorld = unitWorld;
            _recordSync = recordSync;
        }

        private SimTileMutation[] _tileJournal = Array.Empty<SimTileMutation>();
        private int _tileJournalVersion = -1;

        // The projected frame storage: two buffers alternate (see _frameFlip). While one frame is
        // published through <see cref="Current"/>, the other is being overwritten, so a reader that
        // held the previous SimSnapshot keeps valid data for one full extra tick — and the current
        // frame is what <c>SimReplicationHost</c> serializes, within the same tick it is published.
        // A frame's inner arrays are exactly the length of the count they carry (the arrays ARE the
        // wire truth the serializer counts) and are reused only when the next projection needs the
        // same length — steady state, where room/unit/projectile counts are stable tick to tick,
        // allocates nothing.
        private ProjectionFrame _frameEven = new ProjectionFrame();
        private ProjectionFrame _frameOdd = new ProjectionFrame();
        private bool _frameFlip;

        /// <summary>
        /// One tick's projected storage: the room-delta array plus the per-room inner arrays the
        /// deltas reference. Owned by the projector (never handed to a pool) so the frame is valid
        /// until the same buffer comes around again two ticks later; the jagged rows are grown, never
        /// shrunk, because a room-set change is the rare case and stale rows beyond the current room
        /// count are unreachable through <see cref="Current"/>.
        /// </summary>
        private sealed class ProjectionFrame
        {
            public SimRoomDelta[] Deltas = Array.Empty<SimRoomDelta>();
            public SimUnitState[][] Units = Array.Empty<SimUnitState[]>();
            public SimProjectileState[][] Projectiles = Array.Empty<SimProjectileState[]>();
            public SimDroppedItem[][] DroppedItems = Array.Empty<SimDroppedItem[]>();
            public SimObjectState[][] LootedObjects = Array.Empty<SimObjectState[]>();
            public SimDoorState[][] DoorStates = Array.Empty<SimDoorState[]>();
        }

        /// <summary>
        /// The host's <c>enemyAct</c> level as the fail-open wire code (<c>level + 1</c>): 0 means
        /// "not stamped" so a fixture snapshot leaves the receiver's local level alone.
        /// </summary>
        private static byte EncodeEnemyActivity()
        {
            int level = PFE.Systems.Campaign.EnemyActivity.Value;
            if (level < 0) level = 0;
            if (level > 254) level = 254;
            return (byte)(level + 1);
        }

        /// <summary>Reuses <paramref name="current"/> when its length already matches the count;
        /// otherwise allocates an exact-size array. Zero counts use the shared empty array, which is
        /// also what keeps an empty slot allocation-free.</summary>
        private static T[] ReuseOrCreate<T>(T[] current, int count)
        {
            if (count == 0) return Array.Empty<T>();
            return current != null && current.Length == count ? current : new T[count];
        }

        /// <summary>Grows a jagged slot array when the room count exceeded it. Rows beyond the old
        /// length start null and are allocated by <see cref="ReuseOrCreate{T}"/> on demand.</summary>
        private static T[][] GrowRows<T>(T[][] rows, int count)
        {
            if (rows.Length >= count) return rows;
            var grown = new T[count][];
            Array.Copy(rows, grown, rows.Length);
            return grown;
        }

        // NOT paired with a "resolved" flag: see ResolveStreaming(). MapBridge builds this scene
        // object at the END of a multi-second boot coroutine, long after this tickable's first tick.
        private RoomStreamingManager _streaming;

        private SimSnapshot _current;
        private uint _snapshotSequence;
        private long _worldRevision;
        private ulong _roomSetSignature = SimSnapshotProjectionRules.EmptyRoomSetSignature;
        private bool _hasProjected;

        private int _lastProjectileCount;
        private int _lastUnattributedProjectileCount;
        private int _lastSkippedNoIdProjectileCount;
        private int _lastUnitCount;
        private int _lastPlayerUnitCount;
        private int _lastUnattributedUnitCount;
        private ulong _lastUnattributedUnitHash;
        private int _lastUnattributedUnitSlot;
        private int _lastUnattributedUnitRoomKey;
        private int _lastUninternedDefinitionCount;
        private int _lastDroppedItemCount;
        private int _lastUnidentifiedDroppedItemCount;
        private int _lastLootedObjectCount;
        private int _lastUnaddressableLootedObjectCount;
        private int _lastDoorStateCount;
        private int _lastRemovedUnitCount;
        private long _projectionCount;
        private uint _transientSequence;

        /// <summary>
        /// Whether a consumer (a <c>SimReplicationHost</c>) is reading <see cref="Current"/>.
        ///
        /// <para><b>Why this exists.</b> The projector is registered as an
        /// <see cref="IAutoRegisteredSimTickable"/> at container build, so it ticks in every game
        /// mode — including the single-player session that never starts a network session at all.
        /// Measured cost with no consumer attached: <b>0.37 ms per tick</b> (registry walk,
        /// <c>UnitRecordSyncSystem.SyncAll</c>, per-room hash sorts, <c>SimSnapshot</c> assembly) of
        /// a 2.48 ms tick, spent entirely on a payload nothing reads. Everything it stamps is
        /// replication-facing — <c>SimUnitState.Px/Py/IsHidden</c> are written by the sync pass and
        /// read back only by this class, the snapshot serializer and the receiver — so a tick with
        /// no consumer is a tick with no observable effect.</para>
        /// </summary>
        private bool _consumerAttached;

        /// <summary>
        /// How many ticks were skipped because nothing was attached. The readback that makes the
        /// gate visible: a session whose <see cref="ProjectionCount"/> stays put while this climbs
        /// is a session where the host never announced itself, which reads on both screens as
        /// "nothing replicates" — the one failure this class must never be able to cause silently.
        /// </summary>
        private long _idleProjectionCount;

        /// <summary>
        /// Whether <see cref="Current"/> was built since the attached consumer arrived. Cleared by
        /// <see cref="SetConsumerAttached"/>, set at the end of a projection. A frame that predates
        /// the attach can be minutes old (it is the boot frame of a long solo session), and the host
        /// must not publish it as a peer's first baseline.
        /// </summary>
        private bool _hasFrameForConsumer;

        /// <summary>
        /// Per-room record of the unit hashes in the last <b>consumed</b> frame, so the next projection
        /// can name the ones that vanished in <c>SimRoomDelta.RemovedEntityHashes</c>.
        ///
        /// <para><b>"Consumed", not "projected".</b> <see cref="SimTick"/> runs at the sim rate while a
        /// snapshot is published every <c>TicksPerSnapshot</c> ticks. Overwriting this on every
        /// projection made a despawn on a skipped tick invisible — the baseline had already absorbed
        /// it, so no snapshot ever named it. <see cref="ConsumeFrame"/> advances it, and only when a
        /// frame was actually taken.</para>
        ///
        /// <para><b>Why the projector and not the host.</b> The despawn set is a property of the
        /// <i>projection</i>, not of a peer: which units exist is the same answer for every peer, and
        /// only the interest filter differs. Computing it here means one diff per room per tick
        /// instead of one per peer per tick, and it means a peer joining later cannot skew it.</para>
        ///
        /// <para><b>Why per room and not one global set.</b> The removal has to be delivered inside
        /// the room delta the client attributes it to, and the room delta is the unit of interest
        /// filtering: a removal emitted in a room the peer is not interested in would never arrive.
        /// </para>
        /// </summary>
        private readonly Dictionary<ulong, RoomUnitHashes> _previousUnitHashes =
            new Dictionary<ulong, RoomUnitHashes>();

        /// <summary>Every unit hash in this projection, across all rooms. A unit that moved from one
        /// room to another is absent from the first room's current set but present here, which is what
        /// stops a doorway from being reported as a despawn.</summary>
        private readonly HashSet<ulong> _worldUnitHashes = new HashSet<ulong>();

        /// <summary>Set when the room set changed; applied by <see cref="ConsumeFrame"/> so the
        /// invalidation lands on the baseline the consumer actually saw.</summary>
        private bool _baselineInvalidated;

        /// <summary>Reused scratch for one room's removal list. Its contents are copied out only when
        /// non-empty, so a quiet tick allocates nothing.</summary>
        private readonly List<ulong> _removedScratch = new List<ulong>(8);

        /// <summary>A reusable, hash-ascending copy of one room's unit hashes from the previous
        /// projection. The buffer is grown, never shrunk, so steady state never reallocates.</summary>
        private sealed class RoomUnitHashes
        {
            public ulong[] Hashes = Array.Empty<ulong>();
            public int Count;
        }

        /// <summary>After every other system, so the snapshot is the tick's settled state.</summary>
        public int TickOrder => SimTickOrder.ViewAligned;

        /// <summary>The snapshot built by the last tick. Default until <see cref="SimTick"/> has run once.</summary>
        public SimSnapshot Current => _current;

        /// <summary>
        /// Whether the projector has found the scene's streaming manager. FALSE for the whole session
        /// is the failure the fourth play-test showed: <c>projUnits=0</c> on a healthy wire. The
        /// projector is an <see cref="IAutoRegisteredSimTickable"/> that <c>SimTickRegistrar</c>
        /// attaches at container build, so it ticks while the world is still being built.
        /// </summary>
        public bool HasStreaming => _streaming != null;

        /// <summary>How many rooms the last projection emitted deltas for. 0 means no unit can be sent.</summary>
        public int ActiveRoomCount => _rooms.Count;

        /// <summary>
        /// How many live slots carried an id (<c>EntityHash != 0</c>) on the last projection. A
        /// non-zero value here with <see cref="ProjectedUnitCount"/> == 0 means every unit's room
        /// key matched no active room, not that the wire is broken.
        /// </summary>
        public int IdentifiedUnitCount => _unitScratch.Count;

        /// <summary>
        /// How many sim records the shared world held on the last projection. <b>Not a unit count:</b>
        /// a motored unit holds a controller slot and a motor slot, so this runs at roughly twice the
        /// number of units and comparing it to <see cref="IdentifiedUnitCount"/> is meaningless —
        /// <c>worldSlots=16 id=8</c> is the normal state, not "half the units unstamped", and reading
        /// it as a fault has already sent one review after a stamping bug that did not exist.
        ///
        /// <para>The question it can still answer is "is the shared world holding my units at all",
        /// i.e. <c>worldSlots=0</c> beside <c>live=7</c> — the units' records live in a private
        /// fallback, so no counter ever saw them (play-test #9: five NPCs absent from the array, not
        /// skipped by it). The stamping question belongs to
        /// <see cref="SyncedUnitCount"/>/<see cref="SkippedUnitCount"/>, where <c>live = sync +
        /// noId</c>.</para>
        /// </summary>
        public int WorldSlotCount => _unitWorld != null ? _unitWorld.LiveCount : 0;

        /// <summary>
        /// The producer's reliable tile stream, exposed so Phase 4's ack can reach
        /// <c>SimTileJournal.Acknowledge</c>. A host that only held the snapshot could acknowledge its
        /// own bytes but could never trim this journal, which would then grow for the whole session.
        /// </summary>
        public SimTileJournal Journal => _journalHost.Journal;

        /// <summary>Wrap-safe ordering of <see cref="Current"/> on the unreliable channel.</summary>
        public uint SnapshotSequence => _snapshotSequence;

        /// <summary>Reliable-event lifetime of <see cref="Current"/>; advances only on a room-set change.</summary>
        public long WorldRevision => _worldRevision;

        /// <summary>How many transient entities (rounds, throws, mines) the last projection emitted.</summary>
        public int ProjectedProjectileCount => _lastProjectileCount;

        /// <summary>
        /// How many registered projectiles had nowhere to go because no room was active. Non-zero in a
        /// test scene with no streaming manager; a non-zero value in a live session means a projectile
        /// outlived its room.
        /// </summary>
        public int UnattributedProjectileCount => _lastUnattributedProjectileCount;

        /// <summary>
        /// How many registry entries the projectile walk dropped because the source carried no valid
        /// id or a zero entity hash. The receiver refuses hash-0 records as malformed
        /// (<c>PfeRemoteProjectileRules.IsDisplayableRecord</c>), so a round counted here is a round
        /// NO client can ever see — play-test #7's "the host confirms the shot, nothing displays".
        /// Counted every tick rather than dropped silently.
        /// </summary>
        public int SkippedNoIdProjectileCount => _lastSkippedNoIdProjectileCount;

        /// <summary>How many units the last projection emitted.</summary>
        public int ProjectedUnitCount => _lastUnitCount;

        /// <summary>
        /// How many live views the last sync pass could stamp, and how many it had to skip because
        /// they carry no entity id. <c>live=7 id=2</c> on the panel is the projection half of this;
        /// <c>sync=2 noId=5</c> is the half that names the cause — five units that exist in the scene
        /// and can never appear on any peer.
        /// </summary>
        public int SyncedUnitCount => _recordSync != null ? _recordSync.LastSyncedCount : 0;

        /// <summary>See <see cref="SyncedUnitCount"/>.</summary>
        public int SkippedUnitCount => _recordSync != null ? _recordSync.LastSkippedCount : 0;

        /// <summary>
        /// How many of the projected units are player-driven (<c>ControllerSlot &gt;= 0</c>). The
        /// readback for the one projection path that is <b>not</b> verified offline: the player's
        /// transform is not parented to a room root, so its projected position space is the first thing
        /// a play-test must check. 0 in a session where the player exists means nothing was projected.
        /// </summary>
        public int ProjectedPlayerUnitCount => _lastPlayerUnitCount;

        /// <summary>
        /// How many live units carried an id but could not be attributed to an active room, because
        /// their <c>Room</c> was null or was not in the active set. Reported rather than dropped
        /// silently: a unit that leaves the snapshot disappears on the client with no error.
        /// </summary>
        public int UnattributedUnitCount => _lastUnattributedUnitCount;

        /// <summary>The identity of the first unit the last projection could not attribute, or 0 when
        /// every unit found a room. A count alone cannot answer "is the missing one the peer body?",
        /// and that question is the whole of "the host never syncs my player back to me": a unit with
        /// an id but no room key is dropped from the snapshot, so the peer never receives its own
        /// record, so its reconciliation has nothing to sample and the two copies drift with no
        /// correction anywhere. The hash and slot name which unit it is.</summary>
        public ulong UnattributedUnitHash => _lastUnattributedUnitHash;

        /// <summary>The <c>ControllerSlot</c> of that unit — <b>-1 for a non-player</b>, so this field
        /// alone says whether the missing unit is a player body.</summary>
        public int UnattributedUnitSlot => _lastUnattributedUnitSlot;

        /// <summary>The room key that unit carried (0 = it had no room at all).</summary>
        public int UnattributedUnitRoomKey => _lastUnattributedUnitRoomKey;

        /// <summary>
        /// Finds the first scratch unit whose room key matched no active room this tick and records
        /// its identity. Runs only when the count is non-zero, so a healthy projection pays one
        /// integer test.
        /// </summary>
        private void DescribeFirstUnattributedUnit()
        {
            _lastUnattributedUnitHash = 0UL;
            _lastUnattributedUnitSlot = 0;
            _lastUnattributedUnitRoomKey = 0;

            if (_lastUnattributedUnitCount <= 0) return;

            for (int u = 0; u < _unitScratch.Count; u++)
            {
                ProjectedUnit candidate = _unitScratch[u];
                bool matched = false;

                for (int i = 0; i < _rooms.Count; i++)
                {
                    if (_rooms[i] == null) continue;
                    if (candidate.RoomKey != SimSnapshotProjectionRules.RoomKey(_rooms[i].id)) continue;
                    matched = true;
                    break;
                }

                if (matched) continue;

                _lastUnattributedUnitHash = candidate.State.EntityHash;
                _lastUnattributedUnitSlot = candidate.State.ControllerSlot;
                _lastUnattributedUnitRoomKey = candidate.RoomKey == 0UL
                    ? 0
                    : candidate.RoomKey.GetHashCode();
                return;
            }
        }

        /// <summary>
        /// How many unit hashes the last projection named in
        /// <c>SimRoomDelta.RemovedEntityHashes</c> across all rooms. Non-zero means a unit left the
        /// world this tick and every interested peer was told to drop it now rather than waiting out
        /// <c>SimUnitMirrorRules.AbsentSnapshotsBeforeHide</c>. A despawn that shows here but not in
        /// the client's <c>units removed=</c> readback names the interest filter as the broken link.
        /// </summary>
        public int RemovedUnitCount => _lastRemovedUnitCount;

        /// <summary>
        /// How many projected entities carried <see cref="ContentInternTable.Uninterned"/> as their
        /// definition id. Non-zero means the intern table was built from a different content set than
        /// the one that spawned the entity — the failure that would otherwise render a plasma round as
        /// a pistol.
        /// </summary>
        public int UninternedDefinitionCount => _lastUninternedDefinitionCount;

        /// <summary>How many loot stacks the last projection emitted.</summary>
        public int ProjectedDroppedItemCount => _lastDroppedItemCount;

        /// <summary>
        /// How many live loot records were skipped because they carried no host-assigned id or no
        /// content id. Non-zero means a record reached a room without passing
        /// <c>AddDroppedItem</c> — a stack the client cannot see, which is otherwise completely silent.
        /// </summary>
        public int UnidentifiedDroppedItemCount => _lastUnidentifiedDroppedItemCount;

        /// <summary>How many opened-container records the last projection emitted, across every room.
        /// Zero on a fresh world is correct; zero after somebody opened a chest is the readback that
        /// says the host never wrote the flag.</summary>
        public int ProjectedLootedObjectCount => _lastLootedObjectCount;

        /// <summary>
        /// How many opened containers were skipped because their <c>spawnIndex</c> was negative — i.e.
        /// the object never went through <c>RoomInstance.AddObject</c>. Such a container cannot be
        /// addressed on the wire at all: the client would have no index to key it on, and the same
        /// chest would be opened twice. Counted rather than dropped silently.
        /// </summary>
        public int UnaddressableLootedObjectCount => _lastUnaddressableLootedObjectCount;

        /// <summary>How many door-state records the last projection emitted, across every room. The
        /// readback for the door half of the object-state replication: a toggled door that never
        /// moves this counter never left the host.</summary>
        public int ProjectedDoorStateCount => _lastDoorStateCount;

        /// <summary>How many reliable tile events the last snapshot carried.</summary>
        public int TileJournalCount => _tileJournal.Length;

        /// <summary>
        /// The journal's lifetime. Equal to <see cref="WorldRevision"/> after every tick; exposed
        /// separately because a mismatch is the failure that matters — a journal from an older lifetime
        /// is geometry the receiver will refuse.
        /// </summary>
        public long JournalWorldRevision => _journalHost.Journal.WorldRevision;

        /// <summary>
        /// How many tile events the producer has recorded in this lifetime, whether or not the last
        /// snapshot carried them. The readback for "the subscription is reaching the journal": a session
        /// where walls were destroyed and this stays 0 means the wiring is dead.
        /// </summary>
        public long RecordedTileEventCount => _journalHost.RecordedEventCount;

        /// <summary>How many projections have run. The readback for "this system is actually ticking".</summary>
        public long ProjectionCount => _projectionCount;

        /// <summary>
        /// How many ticks were skipped because no consumer was attached. Paired with
        /// <see cref="ProjectionCount"/> and <see cref="ConsumerAttached"/>: a host session must show
        /// <c>attached=True</c> and a climbing projection count. <c>attached=False</c> with a climbing
        /// idle count is a healthy single-player session — the same two numbers inside a running
        /// network session are the wiring defect, not an optimisation.
        /// </summary>
        public long IdleProjectionCount => _idleProjectionCount;

        /// <summary>Whether a consumer has announced itself. See <see cref="SetConsumerAttached"/>.</summary>
        public bool ConsumerAttached => _consumerAttached;

        /// <summary>
        /// Whether <see cref="Current"/> describes a frame built since the consumer attached. False
        /// for the tick between the attach and the next projection — the host skips publishing
        /// rather than sending a frame that predates the session.
        /// </summary>
        public bool HasFrameForConsumer => _hasFrameForConsumer;

        /// <summary>
        /// Announce or withdraw a consumer. Idempotent, and safe to call from a constructor.
        ///
        /// <para><b>Attaching re-baselines.</b> A consumer that has never received a frame from this
        /// producer has no previous unit set, so the next projection must open a fresh lifetime
        /// (exactly what the first projection of the process does). Without that, the first frame
        /// would be a delta against hashes the receiver never saw and the despawn set would name
        /// units it never knew about.</para>
        ///
        /// <para><b>Detaching stops the work, not the state.</b> <see cref="Current"/> keeps the last
        /// frame it built; the next attach rebuilds it before anything may read it.</para>
        /// </summary>
        public void SetConsumerAttached(bool attached)
        {
            if (attached == _consumerAttached) return;
            _consumerAttached = attached;

            // Whatever sits in Current was built for nobody. It is not this consumer's frame until
            // the next tick rebuilds it — see HasFrameForConsumer.
            _hasFrameForConsumer = false;

            if (!attached) return;

            // A new consumer means a new receiver, which means a new lifetime: the world revision
            // advances and the journal re-emits its divergence as the new baseline.
            _hasProjected = false;
            _baselineInvalidated = false;
            _previousUnitHashes.Clear();
            _unconsumedProjectiles.Clear();
        }

        /// <summary>
        /// Build one snapshot for this tick, or skip the tick when no consumer is attached.
        /// Never throws: a missing streaming manager or an empty registry produces a valid, empty
        /// snapshot rather than a partial one, so <see cref="SnapshotSequence"/> stays a contiguous
        /// count of the snapshots that were actually built. An idle tick does not advance it — there
        /// is nobody to hold a stale sequence, and the first frame after an attach starts a fresh
        /// lifetime anyway.
        /// </summary>
        public void SimTick(int tickIndex)
        {
            // ── The consumer gate ────────────────────────────────────────────────────────────────
            // Nothing below this line is observable without a consumer. This class is an
            // IAutoRegisteredSimTickable, so it ticks in single-player too, where no host exists and
            // nobody ever reads Current: 0.37 ms of a 2.48 ms tick spent building a payload that is
            // discarded. The gate is not a cache and not a cadence — an unbound producer is ABSENT,
            // not throttled, which is why there is no interval to tune and no partial work to get
            // wrong. It is also why the two counters exist: ConsumerAttached=False inside a running
            // network session is a wiring defect (the host never called SetConsumerAttached) and the
            // only symptom would otherwise be a world where nothing replicates.
            if (!_consumerAttached)
            {
                _idleProjectionCount++;
                return;
            }

            _snapshotSequence = SimSnapshotProjectionRules.NextSnapshotSequence(_snapshotSequence);

            RoomStreamingManager streaming = ResolveStreaming();

            _rooms.Clear();
            ulong signature = SimSnapshotProjectionRules.EmptyRoomSetSignature;

            if (streaming != null)
            {
                foreach (RoomInstance room in streaming.ActiveRooms)
                {
                    if (room == null) continue;
                    _rooms.Add(room);
                    signature = SimSnapshotProjectionRules.FoldRoomSetSignature(
                        signature, SimSnapshotProjectionRules.RoomKey(room.id));
                }
            }

            // First projection counts as a change: the revision names a lifetime, and "lifetime 0 with
            // state" is not a state a receiver can reason about.
            bool roomSetChanged = !_hasProjected || signature != _roomSetSignature;

            _worldRevision = SimSnapshotProjectionRules.NextWorldRevision(_worldRevision, roomSetChanged);
            _roomSetSignature = signature;
            _hasProjected = true;

            // The journal follows the projector's own active-room list, so the two cannot disagree
            // about which rooms are live. Seeding happens on activation; a new lifetime then re-emits
            // the divergence as its baseline — which is why the order here matters and the sync comes
            // first: the baseline must include the cells of the room that just arrived.
            _journalHost.Sync(_rooms);
            if (roomSetChanged)
            {
                _journalHost.BeginLifetime(_worldRevision);
            }

            RefreshTileJournalCache();

            // Stamp view truth into the world BEFORE reading it (thread J, Phase 3). The pass runs
            // inside this tick rather than as a second ViewAligned tickable, so the sync-then-read
            // order is structural; at this point in the bucket every unit-moving system has run
            // and the transforms are settled.
            _recordSync?.SyncAll();

            CollectProjectiles();
            CollectUnits(_unitWorld);

            // The despawn diff needs one fact the room loop cannot see: whether a hash that left room
            // A turned up in room B. Collecting the world's hashes once per projection makes a
            // doorway walk a move rather than a despawn-plus-spawn, which would blink the avatar.
            _worldUnitHashes.Clear();
            for (int u = 0; u < _unitScratch.Count; u++)
            {
                ulong hash = _unitScratch[u].State.EntityHash;
                if (hash == 0UL) continue;
                _worldUnitHashes.Add(hash);

                // The host's half of the forensics comparison: these are the ids it puts on the
                // wire. NoteProjectedUnit ignores a non-host, so a client that ran a projector
                // cannot poison its own `local` set and make the identity diff look healthy.
                NetForensics.NoteProjectedUnit(hash);
            }

            // A room-set change bumps the world revision and re-baselines every peer, so the previous
            // hashes describe a lifetime the client is about to discard. Dropping them can only
            // suppress a removal, never invent one — the absence rule remains the backstop.
            //
            // Applied in ConsumeFrame, not here: the baseline this flag invalidates is the one the
            // CONSUMER has seen, and clearing it on a tick nobody consumed would drop the very
            // removal that tick produced.
            if (roomSetChanged) _baselineInvalidated = true;

            int projectedProjectiles = 0;
            int projectedUnits = 0;
            int projectedPlayers = 0;
            int uninterned = 0;
            int projectedDroppedItems = 0;
            int projectedLootedObjects = 0;
            int projectedDoorStates = 0;
            _lastUnidentifiedDroppedItemCount = 0;
            _lastUnaddressableLootedObjectCount = 0;
            _lastSkippedNoIdProjectileCount = 0;
            _lastRemovedUnitCount = 0;

            // Write the projection into the idle frame buffer; the previously published frame stays
            // intact for any reader one tick behind (double buffering), and the current one is
            // serialized by the host within this same tick.
            ProjectionFrame frame = _frameFlip ? _frameOdd : _frameEven;
            _frameFlip = !_frameFlip;
            frame.Deltas = ReuseOrCreate(frame.Deltas, _rooms.Count);
            frame.Units = GrowRows(frame.Units, _rooms.Count);
            frame.Projectiles = GrowRows(frame.Projectiles, _rooms.Count);
            frame.DroppedItems = GrowRows(frame.DroppedItems, _rooms.Count);
            frame.LootedObjects = GrowRows(frame.LootedObjects, _rooms.Count);
            frame.DoorStates = GrowRows(frame.DoorStates, _rooms.Count);

            // Capture transient states once and attribute each projectile to the active room whose
            // world-pixel bounds contain it (falling back to PresentationRoom or room 0 when a round
            // straddles a doorway or only one room is active). This ensures a peer fighting in a
            // non-presentation room receives its room's projectiles on the wire.
            int defaultProjectileRoomIndex = 0;
            for (int i = 0; i < _rooms.Count; i++)
            {
                if (streaming != null && ReferenceEquals(_rooms[i], streaming.PresentationRoom))
                {
                    defaultProjectileRoomIndex = i;
                    break;
                }
            }

            if (_projectiles.Count > 0 && _rooms.Count > 0)
            {
                for (int p = 0; p < _projectiles.Count; p++)
                {
                    ISimTransientStateSource transient = _projectiles[p];
                    _transientSequence = SimSnapshotProjectionRules.NextSnapshotSequence(_transientSequence);
                    SimProjectileState state = transient.CaptureSimState(_transientSequence);
                    if (state.DefinitionId == ContentInternTable.Uninterned) uninterned++;

                    int assignedRoom = defaultProjectileRoomIndex;
                    if (_rooms.Count > 1)
                    {
                        for (int r = 0; r < _rooms.Count; r++)
                        {
                            RoomInstance candidate = _rooms[r];
                            if (candidate == null) continue;
                            Vector2 minPx = WorldCoordinates.RoomOriginPixel(candidate);
                            float maxX = minPx.x + candidate.width * WorldConstants.TILE_SIZE;
                            float maxY = minPx.y + candidate.height * WorldConstants.TILE_SIZE;
                            if (state.Px >= minPx.x && state.Px <= maxX
                                && state.Py >= minPx.y && state.Py <= maxY)
                            {
                                assignedRoom = r;
                                break;
                            }
                        }
                    }

                    ulong assignedRoomKey = SimSnapshotProjectionRules.RoomKey(_rooms[assignedRoom].id);
                    bool updatedExisting = false;
                    for (int k = 0; k < _unconsumedProjectiles.Count; k++)
                    {
                        if (_unconsumedProjectiles[k].State.EntityHash == state.EntityHash)
                        {
                            _unconsumedProjectiles[k] = new RetainedProjectile(state, assignedRoomKey);
                            updatedExisting = true;
                            break;
                        }
                    }
                    if (!updatedExisting)
                    {
                        _unconsumedProjectiles.Add(new RetainedProjectile(state, assignedRoomKey));
                    }
                }

                if (_unconsumedProjectiles.Count > 1)
                {
                    _unconsumedProjectiles.Sort(ByRetainedProjectileHash);
                }
            }

            for (int i = 0; i < _rooms.Count; i++)
            {
                RoomInstance room = _rooms[i];
                ulong roomKey = SimSnapshotProjectionRules.RoomKey(room.id);

                int roomProjCount = 0;
                for (int p = 0; p < _unconsumedProjectiles.Count; p++)
                {
                    if (_unconsumedProjectiles[p].RoomKey == roomKey) roomProjCount++;
                }

                SimProjectileState[] projectiles =
                    ReuseOrCreate(frame.Projectiles[i], roomProjCount);
                frame.Projectiles[i] = projectiles;

                if (roomProjCount > 0)
                {
                    int writtenProj = 0;
                    for (int p = 0; p < _unconsumedProjectiles.Count; p++)
                    {
                        if (_unconsumedProjectiles[p].RoomKey == roomKey)
                        {
                            projectiles[writtenProj++] = _unconsumedProjectiles[p].State;
                        }
                    }
                    projectedProjectiles += writtenProj;
                }

                // Units carry their room as the key the sync pass stamped (RoomKey(room.id), 0 for
                // no room) — the same attribution the old controller walk resolved through the
                // tile query, but computed once per unit per tick instead of once per unit per
                // room, and read from a dense array instead of a MonoBehaviour chain. A room-local
                // pixel coordinate cannot say which room it is local to, which is why the key, not
                // the position, attributes.
                int unitCount = 0;
                for (int u = 0; u < _unitScratch.Count; u++)
                {
                    if (_unitScratch[u].RoomKey == roomKey) unitCount++;
                }

                SimUnitState[] units = ReuseOrCreate(frame.Units[i], unitCount);
                frame.Units[i] = units;

                if (unitCount > 0)
                {
                    int written = 0;

                    for (int u = 0; u < _unitScratch.Count; u++)
                    {
                        ProjectedUnit projected = _unitScratch[u];
                        if (projected.RoomKey != roomKey) continue;

                        SimUnitState state = projected.State;
                        units[written++] = state;

                        if (state.ControllerSlot >= 0) projectedPlayers++;
                        if (state.DefinitionId == ContentInternTable.Uninterned) uninterned++;
                    }

                    // The wire order is hash-ascending: the old walk sorted the controller list
                    // globally and filtered, which left every room's slice in hash order; the slot
                    // scan must reproduce that byte-for-byte, so the slice is sorted here.
                    if (written > 1)
                    {
                        Array.Sort(units, 0, written, UnitHashComparer.Instance);
                    }

                    projectedUnits += written;
                }

                // ── The despawn set ───────────────────────────────────────────────────────────
                // A hash this room carried in the previous projection that the world no longer
                // carries AT ALL. "At all" is the load-bearing part: a unit that walked through a
                // door is absent from this room's current set but present in another room's, and
                // naming it here would hide it on the client for the snapshot that also re-places
                // it — a one-frame blink on every doorway. The world set answers that question in
                // one lookup per previous hash, which is O(room population) and allocates nothing.
                _removedScratch.Clear();
                if (_previousUnitHashes.TryGetValue(roomKey, out RoomUnitHashes previous)
                    && previous.Count > 0)
                {
                    for (int p = 0; p < previous.Count; p++)
                    {
                        ulong removedHash = previous.Hashes[p];
                        if (removedHash == 0UL || _worldUnitHashes.Contains(removedHash)) continue;
                        _removedScratch.Add(removedHash);
                    }
                }

                // Copied out only when non-empty. A despawn is rare by construction — it needs a unit
                // to leave the world — so the steady-state cost of this field is the two-byte length
                // prefix the serializer already writes for an empty array.
                ulong[] removedHashes = _removedScratch.Count == 0
                    ? Array.Empty<ulong>()
                    : _removedScratch.ToArray();
                _lastRemovedUnitCount += removedHashes.Length;

                // The baseline is advanced by ConsumeFrame, NOT here. See that method for why.

                SimDroppedItem[] droppedItems = ProjectDroppedItems(room, frame.DroppedItems[i]);
                frame.DroppedItems[i] = droppedItems;
                SimObjectState[] lootedObjects = ProjectLootedObjects(room, frame.LootedObjects[i]);
                frame.LootedObjects[i] = lootedObjects;
                SimDoorState[] doorStates = ProjectDoorStates(room, frame.DoorStates[i]);
                frame.DoorStates[i] = doorStates;

                frame.Deltas[i] = new SimRoomDelta
                {
                    RoomHash = roomKey,
                    LifecycleSequence = streaming != null ? streaming.GetRoomLifecycleSequence(room) : 0,
                    Units = units,
                    Motors = Array.Empty<SimMotorState>(),
                    Projectiles = projectiles,
                    DroppedItems = droppedItems,
                    RemovedEntityHashes = removedHashes,
                    LootedObjects = lootedObjects,
                    DoorStates = doorStates,
                };

                projectedDroppedItems += droppedItems.Length;
                projectedLootedObjects += lootedObjects.Length;
                projectedDoorStates += doorStates.Length;
            }

            _lastProjectileCount = projectedProjectiles;
            _lastUnattributedProjectileCount = _projectiles.Count - projectedProjectiles;
            _lastUnitCount = projectedUnits;
            _lastPlayerUnitCount = projectedPlayers;
            _lastUnattributedUnitCount = _unitScratch.Count - projectedUnits;
            DescribeFirstUnattributedUnit();
            _lastUninternedDefinitionCount = uninterned;
            _lastDroppedItemCount = projectedDroppedItems;
            _lastLootedObjectCount = projectedLootedObjects;
            _lastDoorStateCount = projectedDoorStates;

            _current = new SimSnapshot
            {
                ProtocolVersion = SimSnapshotSerializer.CurrentProtocolVersion,
                TickIndex = tickIndex,
                SnapshotSequence = _snapshotSequence,
                WorldRevision = _worldRevision,
                // A full baseline, not a delta against an acked one: delta compression is Phase 3.6 and
                // the field's contract is 0 for "no baseline".
                BaselineHash = 0UL,
                EnemyActivityCode = EncodeEnemyActivity(),
                Rooms = frame.Deltas,
                // The whole reliable journal for this lifetime. Repeated in every snapshot until an ack
                // exists (Phase 4 owns the ack), which is why it is cached by journal version rather than
                // copied per tick: an unchanged journal must not cost an allocation per frame.
                TileMutations = _tileJournal,
            };

            _projectionCount++;

            // The consumer may read this frame from the tick that follows (the host reports the same
            // ViewAligned order and runs after this class), so the frame is publishable from here on.
            _hasFrameForConsumer = true;
        }

        /// <summary>
        /// Advance the despawn baseline to the frame that was just consumed, so the NEXT projection
        /// diffs against what the consumer has actually seen.
        ///
        /// <para><b>The bug this closes.</b> <see cref="SimTick"/> runs at the 30 Hz sim rate, but the
        /// host publishes a snapshot every <c>TicksPerSnapshot</c> ticks (15 Hz by default). The
        /// baseline used to be overwritten on every <i>projection</i>, so a unit that despawned on an
        /// odd tick vanished from the baseline before any snapshot carried its removal: the
        /// <c>RemovedEntityHashes</c> set was computed against a baseline that had already absorbed
        /// the change, and half of all despawns were reported by nothing. The client then kept a
        /// ghost avatar until the two-second absence timer fired.</para>
        ///
        /// <para><b>Why "consumed" is the right trigger and not "projected".</b> The baseline is the
        /// consumer's model of the world. Advancing it on a tick nobody sent makes the producer claim
        /// the consumer is up to date when it is not. Advancing it only when a frame was actually
        /// taken makes the removal set <i>sticky</i>: if the host skips a tick, the next projection
        /// recomputes the same removal against the same stale baseline and still names it. No
        /// accumulator, no unbounded growth, and a single-player projector that is never consumed
        /// simply recomputes the same (unread) diff every tick.</para>
        ///
        /// <para><b>Call contract.</b> The caller must invoke this immediately after taking
        /// <see cref="Current"/> for transmission — before the next <see cref="SimTick"/>, because the
        /// frame's arrays are reused in place.</para>
        /// </summary>
        public void ConsumeFrame()
        {
            // "Consumed" means the host actually sent this frame. It does not send one on the tick
            // it attaches (HasFrameForConsumer is false — the frame in Current predates the
            // session), and advancing the baseline from a frame no peer received would make the
            // first real projection diff against unit hashes the receiver never had.
            if (!_hasFrameForConsumer) return;

            _unconsumedProjectiles.Clear();

            if (_baselineInvalidated)
            {
                _baselineInvalidated = false;
                _previousUnitHashes.Clear();
            }

            SimSnapshot frame = _current;
            if (frame.Rooms == null) return;

            for (int r = 0; r < frame.Rooms.Length; r++)
            {
                SimUnitState[] units = frame.Rooms[r].Units;
                int count = units?.Length ?? 0;
                RememberUnitHashes(frame.Rooms[r].RoomHash, units, count);
            }
        }

        /// <summary>
        /// Record one room's unit hashes so the next projection can name the ones that vanished.
        /// The buffer is grown and reused: a room's population is stable tick to tick, so this is a
        /// write loop over an array that already exists, not an allocation.
        /// </summary>
        private void RememberUnitHashes(ulong roomKey, SimUnitState[] units, int count)
        {
            if (!_previousUnitHashes.TryGetValue(roomKey, out RoomUnitHashes slot))
            {
                slot = new RoomUnitHashes();
                _previousUnitHashes.Add(roomKey, slot);
            }

            if (slot.Hashes.Length < count)
            {
                // Exact size on the first overflow, then double, so a room that grows by one unit
                // does not reallocate on the next tick.
                slot.Hashes = new ulong[Math.Max(count, slot.Hashes.Length * 2)];
            }

            for (int i = 0; i < count; i++) slot.Hashes[i] = units[i].EntityHash;
            slot.Count = count;
        }

        /// <summary>
        /// Rebuild the journal array only when the journal actually changed. The journal repeats in every
        /// snapshot until an ack exists, so an unchanged journal would otherwise be copied once per tick —
        /// and a quiet tick is the common case by a wide margin.
        /// </summary>
        private void RefreshTileJournalCache()
        {
            SimTileJournal journal = _journalHost.Journal;
            if (_tileJournalVersion == journal.Version)
            {
                return;
            }

            _tileJournal = journal.ToArray();
            _tileJournalVersion = journal.Version;
        }

        /// <summary>
        /// One room's floor loot, keyed by the host-assigned id — §10.2 gap 2's producing side.
        ///
        /// <para><b>Sorted by id, not by list order.</b> <c>droppedItems</c> is in drop order, which two
        /// hosts can legitimately differ on; the id is the only thing both sides agree on, and the state
        /// hash is a coin flip if the order is not pinned.</para>
        ///
        /// <para><b>A record with no id is skipped and counted.</b> It cannot be expressed on the wire —
        /// the receiver rejects a zero <c>EntityHash</c> — and dropping it silently would make a stack
        /// vanish from the client with no error anywhere. The counter is the only signal that a record
        /// bypassed <c>AddDroppedItem</c>.</para>
        ///
        /// <para><b>The destination array is caller-owned frame storage.</b> It is reused when its
        /// length matches this room's emitted count and replaced with an exact-size array when the
        /// count changed — the projector's double-buffered frames keep the steady-state tick free of
        /// loot-array allocations.</para>
        /// </summary>
        private SimDroppedItem[] ProjectDroppedItems(RoomInstance room, SimDroppedItem[] reuse)
        {
            List<DroppedItemInstance> records = room.droppedItems;
            if (records == null || records.Count == 0)
            {
                return Array.Empty<SimDroppedItem>();
            }

            _droppedScratch.Clear();

            for (int i = 0; i < records.Count; i++)
            {
                DroppedItemInstance record = records[i];
                if (record == null || string.IsNullOrEmpty(record.itemId))
                {
                    continue;
                }

                if (record.entityHash == 0UL)
                {
                    _lastUnidentifiedDroppedItemCount++;
                    continue;
                }

                _droppedScratch.Add(record);
            }

            if (_droppedScratch.Count == 0)
            {
                return Array.Empty<SimDroppedItem>();
            }

            if (_droppedScratch.Count > 1)
            {
                _droppedScratch.Sort(ByDroppedItemHash);
            }

            SimDroppedItem[] projected = ReuseOrCreate(reuse, _droppedScratch.Count);

            for (int i = 0; i < _droppedScratch.Count; i++)
            {
                DroppedItemInstance record = _droppedScratch[i];
                projected[i] = new SimDroppedItem
                {
                    EntityHash = record.entityHash,
                    ItemIdHash = SimSnapshotProjectionRules.LootItemKey(record.itemId, record.isWeapon),
                    IsWeapon = record.isWeapon,
                    Quantity = record.quantity,
                    Variant = record.variant,
                    Condition = record.condition,
                    Px = record.position.x,
                    Py = record.position.y,
                };
            }

            return projected;
        }

        /// <summary>
        /// One room's opened containers — the authoritative half of
        /// <c>ObjectInstance.runtimeState.lootState</c>, and the field that stops two peers from each
        /// emptying the same chest.
        ///
        /// <para><b>Why the host has to be the one that reports it.</b> Container <i>contents</i> are
        /// derived from <c>(roomKey, spawnIndex)</c> on both machines, so nothing needs sending for
        /// them. "Somebody already took it" is the one fact no derivation can produce, and without it
        /// each peer rolls and spawns its own copy of the same chest. Reading the live
        /// <see cref="ObjectInstance"/> means the flag is authoritative exactly when the loot path
        /// wrote it — no separate bookkeeping to fall out of sync.</para>
        ///
        /// <para><b>Sorted by <c>spawnIndex</c>, not by list order.</b> <c>room.objects</c> is in
        /// population order today, but <c>RemoveObject</c> closes gaps in it, so the list order is not
        /// stable within a session. The index is what the receiver keys on, and it is the only order
        /// two hosts are guaranteed to agree on — an unpinned order makes the state hash a coin
        /// flip.</para>
        ///
        /// <para><b>Only opened containers are emitted.</b> The set is a full replace per room, so
        /// listing every container with its flag would send the closed ones for no information: closed
        /// is the default on both sides. Only a positive <c>lootState</c> is a member.</para>
        ///
        /// <para><b>The destination array is caller-owned frame storage</b> — reused when its length
        /// matches the emitted count, replaced when the count changed (see
        /// <see cref="ProjectionFrame"/>).</para>
        /// </summary>
        private SimObjectState[] ProjectLootedObjects(RoomInstance room, SimObjectState[] reuse)
        {
            List<ObjectInstance> objects = room.objects;
            if (objects == null || objects.Count == 0)
            {
                return Array.Empty<SimObjectState>();
            }

            _objectScratch.Clear();

            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance obj = objects[i];
                if (obj?.runtimeState == null) continue;

                // Opened containers carry lootState; stateful boxes that are not door boxes (the
                // robocell network spends a cell by opening it) carry isOpen instead. Door boxes are
                // excluded here because SimRoomDelta.DoorStates already carries their open state.
                bool isLooted = obj.runtimeState.lootState > 0;
                bool isNonDoorOpen = obj.runtimeState.isOpen && !obj.IsDoorBox();
                if (!isLooted && !isNonDoorOpen)
                {
                    continue;
                }

                if (obj.spawnIndex < 0)
                {
                    // No addressable identity: the receiver keys the set on spawnIndex, so emitting it
                    // would address whichever object happens to be at a defaulted index. Counted, so a
                    // container built outside AddObject is visible in the overlay instead of being a
                    // chest that mysteriously never stays open.
                    _lastUnaddressableLootedObjectCount++;
                    continue;
                }

                _objectScratch.Add(obj);
            }

            if (_objectScratch.Count == 0)
            {
                return Array.Empty<SimObjectState>();
            }

            if (_objectScratch.Count > 1)
            {
                _objectScratch.Sort(ByObjectSpawnIndex);
            }

            SimObjectState[] projected = ReuseOrCreate(reuse, _objectScratch.Count);

            for (int i = 0; i < _objectScratch.Count; i++)
            {
                ObjectInstance obj = _objectScratch[i];
                projected[i] = new SimObjectState
                {
                    ObjectIndex = obj.spawnIndex,
                    LootState = obj.runtimeState.lootState,
                    IsOpen = obj.runtimeState.isOpen && !obj.IsDoorBox(),
                };
            }

            return projected;
        }

        /// <summary>
        /// One room's door boxes and their current open state — the producing half of the door-state
        /// replication, the same full-replace shape as <see cref="ProjectLootedObjects"/> but
        /// bidirectional (a closed door is state, not the absence of state).
        ///
        /// <para><b>Every door box is a member, sorted by <c>spawnIndex</c>.</b> The receiver full-replaces,
        /// so the set must say "closed" as explicitly as "open" — a player-closed door must read closed
        /// on a peer that generated it open. The sort pins the only order two hosts agree on.</para>
        ///
        /// <para><b>Why the projector reads <c>ObjectInstance</c> directly and not the presenters.</b>
        /// The state being replicated IS the record (<c>runtimeState.isOpen</c>); a presenter is a
        /// view that may not be built for a streamed-out room, while the record lives as long as the
        /// room. <see cref="ObjectInstance.IsDoorBox"/> is the same definition test the presenter
        /// gates on, so the two cannot disagree about what a door is.</para>
        ///
        /// <para><b>The tiles are not here.</b> A toggle rewrites the covered cells'
        /// <c>TilePhysicsType</c> and <c>SetOpen</c> notifies, so the reliable journal already carries
        /// the geometry to the peer. This set exists for the half the journal cannot reach: the
        /// presenter's sprite and its solid projectile collider.</para>
        ///
        /// <para><b>The destination array is caller-owned frame storage</b> — reused when its length
        /// matches the emitted count, replaced when the count changed (see
        /// <see cref="ProjectionFrame"/>).</para>
        /// </summary>
        private SimDoorState[] ProjectDoorStates(RoomInstance room, SimDoorState[] reuse)
        {
            List<ObjectInstance> objects = room.objects;
            if (objects == null || objects.Count == 0)
            {
                return Array.Empty<SimDoorState>();
            }

            _objectScratch.Clear();

            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance obj = objects[i];
                if (obj?.runtimeState == null || obj.spawnIndex < 0 || !obj.IsDoorBox())
                {
                    continue;
                }

                _objectScratch.Add(obj);
            }

            if (_objectScratch.Count == 0)
            {
                return Array.Empty<SimDoorState>();
            }

            if (_objectScratch.Count > 1)
            {
                _objectScratch.Sort(ByObjectSpawnIndex);
            }

            SimDoorState[] projected = ReuseOrCreate(reuse, _objectScratch.Count);

            for (int i = 0; i < _objectScratch.Count; i++)
            {
                ObjectInstance obj = _objectScratch[i];
                projected[i] = new SimDoorState
                {
                    ObjectIndex = obj.spawnIndex,
                    IsOpen = obj.runtimeState.isOpen,
                };
            }

            return projected;
        }

        /// <summary>
        /// The registry walk — the production read that F-05 was missing. Sorted by id so the emitted
        /// order does not depend on <c>Dictionary</c> internals.
        /// </summary>
        private void CollectProjectiles()
        {
            _projectiles.Clear();

            foreach (KeyValuePair<EntityId, object> entry in EntityIds.Registry.GetAll())
            {
                // Every kind is collected, not just fired rounds. A thrown object and a mine have no
                // room record either, so the registry is the only place they exist — before this they
                // held an id that nothing ever read, which is a spawn a client cannot see.
                if (!(entry.Value is ISimTransientStateSource transient)) continue;

                // Counted, never dropped silently: the receiver refuses a hash-0 record as malformed,
                // so a transient without a valid id can never draw on any client. Play-test #7's
                // missing client rounds were invisible because this walk used to skip them with no
                // readback (the host overlay said shots=3 while projCaptured stayed 0).
                if (!entry.Key.IsValid || transient.SimEntityHash == 0UL)
                {
                    _lastSkippedNoIdProjectileCount++;
                    continue;
                }

                _projectiles.Add(transient);
            }

            if (_projectiles.Count > 1) _projectiles.Sort(ByTransientHash);
        }

        /// <summary>
        /// The world-slot sweep (thread J, Phase 3) — the replacement for the live-view walk. The
        /// sync pass has already stamped every live unit's record and room attribution, so this is
        /// a dense-array read: one pass that copies each id-carrying slot into the scratch list.
        /// A slot acquired before the spawner stamps the id legitimately carries hash 0 for its
        /// first ticks and is skipped here rather than emitted malformed — the same filter the
        /// old walk's <c>HasEntityId</c> check applied, keyed by the stamped hash instead of the
        /// controller mirror.
        /// </summary>
        private void CollectUnits(UnitWorld world)
        {
            _unitScratch.Clear();

            if (world == null)
            {
                return;
            }

            for (int i = 0; i < world.LiveCount; i++)
            {
                int slot = world.LiveSlotAt(i);
                SimUnitState state = world.UnitRecordAt(slot);
                if (state.EntityHash == 0UL)
                {
                    continue;
                }

                _unitScratch.Add(new ProjectedUnit(state, world.RoomKeyAt(slot)));
            }
        }

        /// <summary>
        /// Resolve the scene's streaming manager, retrying until it exists, then caching it.
        ///
        /// <para><b>Why a "resolved" flag is wrong here.</b> This class is an
        /// <c>IAutoRegisteredSimTickable</c>: <c>SimTickRegistrar.Start()</c> attaches it to
        /// <c>SimLoop</c> at container build, so its first tick runs while
        /// <c>MapBridge.WaitForInitialization</c> is still building the visual world. MapBridge
        /// creates the <c>RoomStreamingManager</c> only at the END of that multi-second coroutine
        /// (<c>MapBridge.cs:466-472</c>). Caching the first <c>FindFirstObjectByType</c> result
        /// therefore caches <b>null for the entire session</b>: <c>_rooms</c> stays empty, every
        /// snapshot carries zero room deltas, and <c>ProjectedUnitCount</c> is permanently 0 while
        /// transport, snapshots, commands and the world contract all look perfectly healthy.</para>
        ///
        /// <para>That is the fourth play-test readback: <c>bootAct=1</c> (the session's own retrying
        /// resolver DID find the manager and activated the boot room) next to <c>projUnits=0
        /// projPlayers=0 localProj=0</c> (the projector was still looking at its cached null).
        /// Unity's overloaded <c>== null</c> also re-arms the lookup after a scene unload destroys
        /// the cached object, which a plain "resolved" flag could never do.</para>
        ///
        /// <para>The scene walk happens only on the boot ticks before the manager exists; once found
        /// it is cached, so the steady-state cost is unchanged.</para>
        /// </summary>
        private RoomStreamingManager ResolveStreaming()
        {
            if (_streaming == null)
                _streaming = UnityEngine.Object.FindFirstObjectByType<RoomStreamingManager>();
            return _streaming;
        }
    }
}
