using System.Collections.Generic;
using PFE.Entities.Enemies;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The client's mirror of every host-authoritative NPC: the piece that turns the
    /// <c>SimRoomDelta.Units</c> records the wire has always carried into visible, correct enemy
    /// state.
    ///
    /// <para><b>Why this class had to exist.</b> Both machines generate the same world and spawn the
    /// same NPCs with the same deterministic ids (<c>EntityId.CreateForRoomSpawn</c>), and each of
    /// those NPCs carries an <c>EnemyBrain</c>. Until now the client decoded every NPC record and
    /// then threw it away — the only consumer was <c>PfeRemoteBody.ApplyState</c>, which filters on
    /// player-slot hashes. So both machines ran a full, independent AI from one shared starting
    /// point: enemy positions, health, deaths and the loot that follows from them all diverged
    /// within seconds. "Two people walking around the same map" is exactly that bug; "co-op" is this
    /// class.</para>
    ///
    /// <para><b>Why the client can match a record to a unit at all.</b> Room spawn ids are a hash of
    /// <c>roomId:spawnType:index</c>, so they are identical on both machines without any handshake.
    /// That is the whole reason enemy replication needs no new wire field: the identity was already
    /// deterministic, and the host already projects it.</para>
    ///
    /// <para><b>Why an index and not a search per record.</b> A snapshot carries one record per live
    /// unit per room, at 15–30 Hz, and a scene can hold well over a hundred units. A
    /// <c>FindObjectsByType</c> per record would be O(units²) per snapshot — the classic reason a
    /// network layer that "works in a test room" collapses in a real one. The index is rebuilt only
    /// when a record names a hash the index does not know, which is the moment a room streamed in or
    /// a unit spawned; the steady state is one dictionary probe per record.</para>
    ///
    /// <para><b>What this does NOT do.</b> It does not create or destroy units: the client's own
    /// <c>RoomUnitSpawner</c> owns that, driven by the same deterministic room data. It does not
    /// replicate a unit the client never generated — that is a world mismatch, which the contract
    /// reports. And it does not remove a unit the host despawned; it hides it, because destroying a
    /// unit would fight the spawner's own bookkeeping, and a hidden unit is exactly what the
    /// streaming layer already does for a room that is out of view.</para>
    /// </summary>
    public sealed class PfeUnitMirror : ISimUnitStateSink
    {
        /// <summary>One mirrored unit. A class, not a struct, so the dictionary hands out a stable
        /// reference and the absence counter survives an index rebuild.</summary>
        private sealed class Entry
        {
            public UnitController Unit;
            public EnemyBrain Brain;
            public int AbsentSnapshots;
            public bool Hidden;
            public bool Mirroring;

            /// <summary>The rebuild pass that last saw this unit. Used to prune units that were
            /// destroyed with their room without also pruning the ones this mirror hid itself.</summary>
            public int Stamp;

            /// <summary>The room this entry was last attributed to, and its hash. Cached because
            /// <c>RoomKey</c> hashes a string: re-deriving it per unit per snapshot is 450 string
            /// hashes a second at 30 units and 15 Hz, for a value that changes when the unit changes
            /// room and at no other time.</summary>
            public RoomInstance CachedRoom;
            public ulong CachedRoomHash;
        }

        private readonly UnitViewRegistry _views;
        private readonly Dictionary<ulong, Entry> _byHash = new Dictionary<ulong, Entry>(64);
        private readonly HashSet<ulong> _seen = new HashSet<ulong>(128);
        private readonly HashSet<ulong> _presentRooms = new HashSet<ulong>(8);

        /// <summary>Marks entries seen by the current rebuild so the prune can tell a unit that left
        /// the world from one that is merely hidden.</summary>
        private int _rebuildStamp;

        public PfeUnitMirror(UnitViewRegistry views)
        {
            _views = views;
        }

        /// <summary>Records written into a live unit.</summary>
        public int Applied { get; private set; }

        /// <summary>Records whose hash matched no unit on this machine. Non-zero with a healthy
        /// world means the client's room did not spawn what the host is reporting — a content or
        /// generation divergence, not a network loss.</summary>
        public int SkippedNoUnit { get; private set; }

        /// <summary>Records from a previous generation of the same id.</summary>
        public int SkippedStale { get; private set; }

        /// <summary>Records claiming a unit is alive after this machine saw it die.</summary>
        public int SkippedDeadRegression { get; private set; }

        /// <summary>Records with a zero entity hash — malformed on arrival.</summary>
        public int SkippedMalformed { get; private set; }

        /// <summary>Records naming this machine's own player. Expected to be non-zero on a client:
        /// the host projects its copy of the local player, and that copy must not be mirrored.</summary>
        public int SkippedLocalPlayer { get; private set; }

        /// <summary>Units hidden because the host stopped reporting them.</summary>
        public int Hidden { get; private set; }

        /// <summary>Units hidden because the host named them in <c>RemovedEntityHashes</c> — the
        /// immediate despawn path, as opposed to the absence threshold.</summary>
        public int Removed { get; private set; }

        /// <summary>Removal hashes naming a unit this machine never indexed. Expected on a fresh
        /// join (the client had no baseline) and on a world divergence (the client never spawned
        /// it); a number that keeps climbing in a settled session names the world mismatch.</summary>
        public int RemovedUnknown { get; private set; }

        /// <summary>Units shown again after a hide.</summary>
        public int Shown { get; private set; }

        /// <summary>Units currently in mirror mode.</summary>
        public int MirroringCount { get; private set; }

        /// <summary>How many times the hash index was rebuilt. A number that keeps climbing in a
        /// quiet room means units are churning (a room streaming in and out), not that the mirror is
        /// broken.</summary>
        public int IndexRebuilds { get; private set; }

        /// <summary>Number of units in the index.</summary>
        public int KnownUnitCount => _byHash.Count;

        /// <summary>
        /// The hash of THIS machine's own player. The host simulates a copy of it and projects that
        /// copy, so the client's own hash appears in the snapshot exactly like an NPC's — and without
        /// this exclusion the mirror would freeze the player's own body and write host truth straight
        /// into its transform, destroying local prediction. Set by the session once the join accept
        /// names the peer's slot; zero until then, which excludes nothing.
        /// </summary>
        public ulong LocalPlayerHash { get; set; }

        /// <summary>Mirror one room's authoritative unit set. See <see cref="ISimUnitStateSink"/>.</summary>
        public void ApplyRoomUnits(in SimRoomDelta room)
        {
            // Marked present BEFORE the empty-set return: "this room is on the wire with no units"
            // is exactly the claim that lets EndSnapshot retire the units it still shows there. An
            // early return above this line would leave every unit that walked out of a room standing
            // in it forever.
            _presentRooms.Add(room.RoomHash);

            // The despawn half, and it must run BEFORE the record pass: a unit named as removed and
            // also carried as a record in the same delta is a producer bug, and letting the record
            // win is the safer of the two answers — the unit exists, so showing it beats hiding it.
            ApplyRemovals(room);

            SimUnitState[] units = room.Units;
            if (units == null || units.Length == 0) return;

            ulong localPlayer = LocalPlayerHash;

            bool rebuilt = false;
            for (int i = 0; i < units.Length; i++)
            {
                SimUnitState state = units[i];
                ulong hash = state.EntityHash;
                if (hash == 0UL)
                {
                    SkippedMalformed++;
                    continue;
                }

                // The local player is predicted and corrected, never mirrored — see
                // ReconcileLocalPlayer. Counted separately so "the mirror is doing nothing for me"
                // is distinguishable from "the mirror never saw my record".
                if (hash == localPlayer)
                {
                    SkippedLocalPlayer++;
                    continue;
                }

                _seen.Add(hash);

                Entry entry;
                if (!_byHash.TryGetValue(hash, out entry))
                {
                    // One rebuild per room set, not one per miss: a room streaming in produces a
                    // burst of misses and they are all answered by the same walk.
                    if (!rebuilt)
                    {
                        RebuildIndex();
                        rebuilt = true;
                    }

                    if (!_byHash.TryGetValue(hash, out entry))
                    {
                        SkippedNoUnit++;
                        continue;
                    }
                }

                Apply(entry, state);
            }
        }

        /// <summary>
        /// Hide the units the host named in <c>SimRoomDelta.RemovedEntityHashes</c>.
        ///
        /// <para><b>Why this path exists when absence already works.</b> The absence rule is
        /// deliberately slow — 30 snapshots, about two seconds — because a single dropped snapshot
        /// must not make a room of enemies blink. That slowness is the wrong answer for a genuine
        /// despawn: a unit the host destroyed stays on screen for two seconds, shooting nothing, and
        /// the player reads it as a hit that did not register. The explicit set lets the client drop
        /// it on the snapshot that says so, and the absence rule stays as the backstop for the case
        /// where that snapshot was lost.</para>
        ///
        /// <para><b>Why hiding is reversible and that is enough.</b> A removal that arrives out of
        /// order (a lost snapshot, a unit that respawned) is undone by the very next record for the
        /// same hash: <see cref="Apply"/> un-hides before it writes. So a wrong removal costs at most
        /// one snapshot of a missing enemy, never a permanently vanished one.</para>
        /// </summary>
        private void ApplyRemovals(in SimRoomDelta room)
        {
            ulong[] removed = room.RemovedEntityHashes;
            if (removed == null || removed.Length == 0) return;

            for (int i = 0; i < removed.Length; i++)
            {
                ulong hash = removed[i];
                if (hash == 0UL) continue;

                // The host never despawns a peer's own body — that is a death, which arrives as a
                // record. A removal naming it would be a malformed producer, and hiding the local
                // player on the strength of it would delete the one body the player controls.
                if (hash == LocalPlayerHash) continue;

                Entry entry;
                if (!_byHash.TryGetValue(hash, out entry))
                {
                    RemovedUnknown++;
                    continue;
                }

                if (entry.Unit == null)
                {
                    // Destroyed with its room. Dropping the entry keeps the index honest; the
                    // rebuild would have pruned it anyway.
                    _byHash.Remove(hash);
                    Removed++;
                    continue;
                }

                // `_seen` is deliberately NOT touched: this unit is gone, so EndSnapshot's absence
                // pass must still be able to see it as absent. Marking it seen here would reset the
                // counter that the backstop depends on.
                if (!entry.Hidden)
                {
                    entry.Unit.gameObject.SetActive(false);
                    entry.Hidden = true;
                    Hidden++;
                }

                Removed++;
            }
        }

        /// <summary>Reconcile what the snapshot did not report. See <see cref="ISimUnitStateSink"/>.</summary>
        public void EndSnapshot()
        {
            // A snapshot with no rooms says nothing about any room's contents — it is the shape a
            // world that has not finished building produces. Treating it as "every room is empty"
            // would hide the entire scene on the first frames after a join.
            if (_presentRooms.Count > 0)
            {
                foreach (KeyValuePair<ulong, Entry> pair in _byHash)
                {
                    Entry entry = pair.Value;
                    if (entry.Unit == null) continue;

                    // The local player's record arrives in every snapshot and is deliberately never
                    // added to `_seen` (see ApplyRoomUnits), so without this line it would read as a
                    // unit the host stopped reporting and be hidden after the absence threshold.
                    if (pair.Key == LocalPlayerHash) continue;

                    if (_seen.Contains(pair.Key))
                    {
                        entry.AbsentSnapshots = 0;
                        continue;
                    }

                    // Only a room the host actually reported can say its unit set is complete.
                    ulong roomHash = RoomHashOf(entry);
                    if (roomHash == 0UL || !_presentRooms.Contains(roomHash)) continue;

                    entry.AbsentSnapshots++;
                    if (!entry.Hidden && SimUnitMirrorRules.ShouldHide(entry.AbsentSnapshots))
                    {
                        // SetActive rather than Destroy: the streaming layer already uses this exact
                        // round trip for rooms out of view, and OnEnable re-registers the unit with
                        // the view registry and the drive lanes. A destroy here would leave the
                        // spawner holding a record for an object that no longer exists.
                        entry.Unit.gameObject.SetActive(false);
                        entry.Hidden = true;
                        Hidden++;
                    }
                }
            }

            _seen.Clear();
            _presentRooms.Clear();
        }

        /// <summary>Drop every mirror-mode unit back to simulation. Called when the session ends, so
        /// a process that later becomes a host of its own game does not inherit frozen NPCs.</summary>
        public void Reset()
        {
            foreach (KeyValuePair<ulong, Entry> pair in _byHash)
            {
                Entry entry = pair.Value;
                if (entry.Unit == null) continue;
                if (entry.Hidden)
                {
                    entry.Unit.gameObject.SetActive(true);
                    entry.Hidden = false;
                }
                if (entry.Brain != null) entry.Brain.SetReplicatedMirror(false);
            }

            _byHash.Clear();
            _seen.Clear();
            _presentRooms.Clear();
            MirroringCount = 0;
        }

        private void Apply(Entry entry, in SimUnitState state)
        {
            UnitController unit = entry.Unit;
            if (unit == null)
            {
                SkippedNoUnit++;
                return;
            }

            SimUnitState current = unit.UnitState;
            SimUnitMirrorVerdict verdict = SimUnitMirrorRules.Classify(
                state, current.Generation, current.IsDead);

            switch (verdict)
            {
                case SimUnitMirrorVerdict.SkipMalformed:
                    SkippedMalformed++;
                    return;
                case SimUnitMirrorVerdict.SkipStaleGeneration:
                    SkippedStale++;
                    return;
                case SimUnitMirrorVerdict.SkipDeadRegression:
                    SkippedDeadRegression++;
                    return;
            }

            // Mirror mode is entered on the first accepted record, not at spawn: until a record
            // arrives there is nothing to mirror, and a unit frozen on a guess is worse than a unit
            // running its own AI for a few frames.
            if (!entry.Mirroring)
            {
                entry.Mirroring = true;
                unit.EnableReplicatedMirror();
                if (entry.Brain != null) entry.Brain.SetReplicatedMirror(true);
                MirroringCount++;
            }

            if (entry.Hidden)
            {
                unit.gameObject.SetActive(true);
                entry.Hidden = false;
                Shown++;
            }

            unit.ApplyMirroredState(state);
            entry.AbsentSnapshots = 0;
            Applied++;
        }

        /// <summary>
        /// Rebuild the hash index from the live view registry. Entries are reused so an absence
        /// counter and a mirror flag survive; entries that are neither hidden nor present any more
        /// are dropped (the unit was destroyed with its room).
        /// </summary>
        private void RebuildIndex()
        {
            _rebuildStamp++;
            IndexRebuilds++;

            if (_views != null)
            {
                IReadOnlyList<UnitController> live = _views.Live;
                for (int i = 0; i < live.Count; i++)
                {
                    UnitController unit = live[i];
                    if (unit == null || !unit.HasEntityId) continue;

                    // Never indexed: the local player is predicted and corrected, not mirrored. The
                    // hash check is repeated in ApplyRoomUnits because this index may have been built
                    // before the join accept named the peer's slot.
                    if (unit.EntityId.Hash == LocalPlayerHash) continue;

                    ulong hash = unit.EntityId.Hash;
                    Entry entry;
                    if (!_byHash.TryGetValue(hash, out entry))
                    {
                        entry = new Entry();
                        _byHash[hash] = entry;
                    }

                    entry.Unit = unit;
                    if (entry.Brain == null) entry.Brain = unit.GetComponent<EnemyBrain>();
                    entry.Stamp = _rebuildStamp;
                }
            }

            // Prune in a second pass: a dictionary cannot be mutated while it is enumerated.
            List<ulong> dead = null;
            foreach (KeyValuePair<ulong, Entry> pair in _byHash)
            {
                Entry entry = pair.Value;
                bool destroyed = entry.Unit == null;
                bool leftTheWorld = !entry.Hidden && entry.Stamp != _rebuildStamp;
                if (!destroyed && !leftTheWorld) continue;

                (dead ??= new List<ulong>(8)).Add(pair.Key);
            }

            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _byHash.Remove(dead[i]);
        }

        private ulong RoomHashOf(Entry entry)
        {
            RoomInstance room = entry.Unit != null ? entry.Unit.Room : null;
            if (ReferenceEquals(room, entry.CachedRoom)) return entry.CachedRoomHash;

            entry.CachedRoom = room;
            entry.CachedRoomHash = room != null && !string.IsNullOrEmpty(room.id)
                ? SimSnapshotProjectionRules.RoomKey(room.id)
                : 0UL;
            return entry.CachedRoomHash;
        }
    }
}
