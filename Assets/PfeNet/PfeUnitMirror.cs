using System.Collections.Generic;
using PFE.Core.Scripting;
using PFE.Entities.Enemies;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Map;
using PFE.Systems.Replication;
using UnityEngine;

// An alias, not `using PFE.Core.Ids;`. UnityEngine ships its own `EntityId`, so importing the
// namespace makes every bare `EntityId` in this file an ambiguous reference (CS0104). Nothing
// offline catches that: this file belongs to Assembly-CSharp, which the verify wall neither
// compiles nor references — `dotnet build Assembly-CSharp.csproj` is the only type-check that sees
// it. Naming the one type this file needs keeps the ambiguity impossible rather than unlikely.
using EntityId = PFE.Core.Ids.EntityId;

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

            /// <summary>The id's own debug string (<c>player:0</c>, <c>room:type:003</c>), so a
            /// forensics sample says what the hash means instead of only what it is.</summary>
            public string Label;
            public EnemyBrain Brain;

            /// <summary>
            /// The unit's motor, cached for the same reason as <see cref="Brain"/>: it is the third
            /// writer of this unit's transform, and it has to be told to stand down.
            /// </summary>
            public PFE.Systems.Physics.TilePhysicsController Motor;

            /// <summary>
            /// The facing sign this mirror wrote on the previous accepted record, or 0 before the
            /// first one. Compared against the sign found at the next apply: a difference means
            /// something else wrote the root scale in between. See
            /// <see cref="FacingContested"/>.
            /// </summary>
            public int LastFacing;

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

            // ── Display-position buffer ─────────────────────────────────────────────────────────
            //
            // A record arrives at snapshot rate (15–30 Hz) and the unit is drawn at display rate.
            // Writing the sample straight into the transform made every mirrored enemy step at
            // network rate — the same artefact the remote-player ghost had before it got a buffer.
            // The buffer lives on the entry, not on the unit, because the rules and the render clock
            // both live in this assembly (PFE.View cannot reference Assembly-CSharp).

            /// <summary>Where the viewer saw the unit when the current window opened.</summary>
            public float PrevPx;
            public float PrevPy;

            /// <summary>The newest host sample the buffer is easing toward.</summary>
            public float TargetPx;
            public float TargetPy;

            /// <summary>Seconds into the current easing window.</summary>
            public float Elapsed;

            /// <summary>Whether any host sample has been buffered. False snaps on the first one:
            /// there is no origin to ease from.</summary>
            public bool HasTarget;

            /// <summary>The previous accepted record's robot event toggle byte, used to detect a
            /// replicated teleport pulse and snap instead of easing across the room.</summary>
            public byte LastRobotEvents;
            public bool HasRobotEvents;
        }

        private readonly UnitViewRegistry _views;
        private readonly Dictionary<ulong, Entry> _byHash = new Dictionary<ulong, Entry>(64);
        private readonly HashSet<ulong> _seen = new HashSet<ulong>(128);
        private readonly HashSet<ulong> _presentRooms = new HashSet<ulong>(8);

        /// <summary>Resolves a room hash to the live room so a host-only dynamic spawn (robocell
        /// robot, Boss Dron child, Thunder turret swarm) can be built locally from its record.
        /// Optional: a fixture or host mirror with no resolver keeps the skip-only behaviour.</summary>
        public System.Func<ulong, RoomInstance> RoomLookup { get; set; }

        /// <summary>Host-spawned units created locally from a record this machine had never seen.</summary>
        public int SpawnedReplicatedUnits { get; private set; }

        /// <summary>Records naming a unit this machine could neither match nor spawn. Expected on a
        /// fresh join for units in rooms the client has not built; a persistent count is a world
        /// divergence or a missing definition.</summary>
        public int SpawnRefused { get; private set; }

        /// <summary>Marks entries seen by the current rebuild so the prune can tell a unit that left
        /// the world from one that is merely hidden.</summary>
        private int _rebuildStamp;

        /// <summary>The <c>NetForensics.Generation</c> whose key set this mirror has already handed
        /// over, or -1. The local key set only changes at a rebuild, so it is noted in bulk once per
        /// generation instead of per unit per snapshot — and re-noted when the recorder is cleared,
        /// which is what stops a dump taken after "start recording" from claiming <c>local=0</c>.</summary>
        private int _notedGeneration = -1;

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

        /// <summary>
        /// Records naming a <b>peer's</b> player. Expected to be non-zero on every client: the host
        /// projects its own player, and that record belongs to the per-peer body channel
        /// (<c>PfeRemoteBody.ApplyState</c>, which filters on the body's own hash), not to the unit
        /// mirror.
        ///
        /// <para><b>Why this is its own counter and not a <c>noUnit</c>.</b> The play-test dump read
        /// <c>noUnit=1872</c> in 65 seconds — one host player record per snapshot, counted as a unit this
        /// machine had never built. That number is the single loudest thing on the panel and it says
        /// "the two machines have separate instances", which was false: the record was being consumed
        /// correctly by the body channel the whole time. A healthy session must not print it.</para>
        /// </summary>
        public int SkippedRemotePlayer { get; private set; }

        /// <summary>
        /// How many times a unit was hidden — <b>cumulative</b>, one per unit per hide, so it never
        /// goes down. Beside <see cref="MirroringCount"/> it means "units that came and went", which is
        /// what room churn looks like; it does NOT mean "units invisible right now".
        /// </summary>
        public int Hidden { get; private set; }

        /// <summary>
        /// How many mirrored units are hidden <b>at this instant</b>.
        ///
        /// <para><b>Why this is not <see cref="Hidden"/>, and why the distinction is load-bearing.</b>
        /// `hides` only ever climbs, so a client that streamed through three rooms ends the session
        /// with a large number while showing everything it should. A report reading that as a current
        /// count concludes "the client has hidden the enemies" and goes hunting a stuck visibility
        /// flag — which is exactly the wrong diagnosis that a play-test already produced. The count
        /// that answers "why can I not see the enemies" is the live one, and it has to be a separate
        /// number because the two answer different questions.</para>
        ///
        /// <para>Walked rather than maintained: two sites set <c>entry.Hidden</c> and two clear it,
        /// and a maintained counter that misses one clear is a number that drifts from the truth with
        /// nothing to notice it. The index holds one entry per unit in view (tens, not thousands) and
        /// the walk allocates nothing, so the cost is invisible next to the IMGUI pass that reads
        /// it.</para>
        /// </summary>
        public int HiddenNow
        {
            get
            {
                int hidden = 0;
                foreach (KeyValuePair<ulong, Entry> pair in _byHash)
                {
                    if (pair.Value.Hidden) hidden++;
                }

                return hidden;
            }
        }

        /// <summary>Units hidden because the host named them in <c>RemovedEntityHashes</c> — the
        /// immediate despawn path, as opposed to the absence threshold.</summary>
        public int Removed { get; private set; }

        /// <summary>
        /// Advance every mirrored unit's position buffer one render frame and write the transform.
        ///
        /// <para><b>Why the session drives this and not the unit.</b> The units carry no per-frame
        /// <c>Update</c> of their own: the record arrives on the network's clock and the transform is
        /// written on the display's clock, and this is the single place that owns the second one —
        /// the same split <c>PfeRemoteBody.TickVisual</c> uses. One call per frame walks the index
        /// (tens of units, struct enumerator, no allocation).</para>
        /// </summary>
        public void TickVisual(float dt)
        {
            if (_byHash.Count == 0) return;

            foreach (KeyValuePair<ulong, Entry> pair in _byHash)
            {
                Entry entry = pair.Value;
                if (entry?.Unit == null || !entry.HasTarget) continue;

                entry.Elapsed += dt;
                PfeRemoteInterpolationRules.Sample(
                    entry.PrevPx, entry.PrevPy, entry.TargetPx, entry.TargetPy,
                    entry.Elapsed, PfeRemoteInterpolationRules.WindowSeconds,
                    out float px, out float py);

                entry.Unit.transform.localPosition = WorldCoordinates.PixelToUnity(new Vector2(px, py));
            }
        }

        /// <summary>
        /// Feed one host sample into the entry's buffer, writing the transform when it snaps.
        ///
        /// <para><b>Snap on the first sample, ease on every other.</b> A freshly mirrored unit has no
        /// origin to ease from, so both anchors land on the sample and the write happens now — a
        /// teleport-sized jump (room hand-off, respawn) does the same, which is what stops the avatar
        /// smearing across the screen. Everything shorter opens a window that starts from the
        /// position the viewer actually sees, not from the target it never reached. The snap test is
        /// measured between consecutive SAMPLES for the same reason the player ghost's is: an anchor
        /// that only moves when a window opens makes sustained running accumulate into a false
        /// teleport.</para>
        /// </summary>
        private static void PushSample(Entry entry, float px, float py)
        {
            if (entry.HasTarget &&
                !PfeRemoteInterpolationRules.ShouldSnap(true, entry.TargetPx, entry.TargetPy, px, py))
            {
                PfeRemoteInterpolationRules.Sample(
                    entry.PrevPx, entry.PrevPy, entry.TargetPx, entry.TargetPy,
                    entry.Elapsed, PfeRemoteInterpolationRules.WindowSeconds,
                    out entry.PrevPx, out entry.PrevPy);
            }
            else
            {
                entry.PrevPx = px;
                entry.PrevPy = py;
                if (entry.Unit != null)
                {
                    entry.Unit.transform.localPosition =
                        WorldCoordinates.PixelToUnity(new Vector2(px, py));
                }
            }

            entry.TargetPx = px;
            entry.TargetPy = py;
            entry.Elapsed = 0f;
            entry.HasTarget = true;
        }

        /// <summary>Removal hashes naming a unit this machine never indexed. Expected on a fresh
        /// join (the client had no baseline) and on a world divergence (the client never spawned
        /// it); a number that keeps climbing in a settled session names the world mismatch.</summary>
        public int RemovedUnknown { get; private set; }

        /// <summary>Units shown again after a hide.</summary>
        public int Shown { get; private set; }

        /// <summary>Units currently in mirror mode.</summary>
        public int MirroringCount { get; private set; }

        /// <summary>
        /// Motors this mirror has stopped. A mirrored unit's motor is a third driver beside the
        /// unit's own step and its brain, and it was the only one still running on a client: step 8
        /// rewrites <c>localScale.x</c> on every step with no gate, so it undid the facing the
        /// snapshot had just set and the sprite flipped twice per snapshot interval. Zero here with
        /// <see cref="MirroringCount"/> above zero means the motor never stood down.
        /// </summary>
        public int MotorStopped { get; private set; }

        /// <summary>
        /// Applies where the facing found on arrival was not the facing this mirror wrote last time.
        /// <b>This is the counter that separates the two diagnoses the symptom cannot.</b> A non-zero
        /// value means something on THIS machine rewrote the root scale between two snapshots — a
        /// local writer, not the wire — and the host's records are the innocent party. A zero value
        /// with a visibly flipping sprite means the host itself is oscillating the facing, which is a
        /// producer fault instead. Both look identical on screen, which is why the number exists.
        /// </summary>
        public int FacingContested { get; private set; }

        /// <summary>How many times the hash index was rebuilt. A number that keeps climbing in a
        /// quiet room means units are churning (a room streaming in and out), not that the mirror is
        /// broken.</summary>
        public int IndexRebuilds { get; private set; }

        /// <summary>Number of units in the index.</summary>
        public int KnownUnitCount => _byHash.Count;

        /// <summary>
        /// Whether this mirror was handed the live-view registry. FALSE is a hard fault, not a quiet
        /// one: <see cref="RebuildIndex"/> has nothing to walk, so every host record is unresolvable
        /// and no NPC can ever be mirrored. The overlay prints <c>views=-1</c> for it, which is a
        /// different diagnosis from <c>noUnit</c> climbing with a healthy registry (that one is an
        /// identity or world mismatch).
        /// </summary>
        public bool HasViewRegistry => _views != null;

        /// <summary>How many live units the registry holds, or -1 when there is no registry at all.</summary>
        public int ViewCount => _views != null ? _views.Count : -1;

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
            // One scope for the whole room delta: the pass walks every unit in the room, and a scope
            // per unit would make the marker table the dominant cost of a crowded room.
            using (PFE.Core.Profiling.PfeNetMarkers.UnitMirror.Auto())
            {
                ApplyRoomUnitsCore(in room);
            }
        }

        private void ApplyRoomUnitsCore(in SimRoomDelta room)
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

                // A peer's player is not a unit to mirror. `PfeRemoteBody.ApplyState` owns every
                // `player:N` record and filters on its own body hash, so this machine has no unit view
                // for one by design — and counting that absence as `noUnit` printed 1872 "unmatched
                // units" in 65 seconds for a session whose body channel was working perfectly.
                if (EntityId.PlayerSlotOf(hash) >= 0)
                {
                    SkippedRemotePlayer++;
                    continue;
                }

                _seen.Add(hash);

                // First sighting of this host hash on this machine, for the forensics dump. Cheap
                // (one dictionary probe) and a no-op unless recording is on; the point is that the
                // dump can print the host's key space and this machine's side by side, which is the
                // only way "the two machines have separate instances" becomes a measurable claim.
                bool firstSighting = NetForensics.NoteHostUnit(hash, room.RoomHash);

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
                        // The client may never have built this unit: the host spawned it dynamically
                        // (robocell robot, Boss Dron child, Thunder turret swarm, transmitter). Build
                        // a local replica keyed on the host's own hash so the mirror resolves it.
                        UnitController spawned;
                        if (TrySpawnFromRecord(room.RoomHash, in state, out spawned))
                        {
                            entry = new Entry
                            {
                                Unit = spawned,
                                Label = ReplicatedUnitSpawner.ReplicatedIdPrefix + hash.ToString("X16"),
                                Brain = spawned.GetComponent<EnemyBrain>(),
                                Stamp = _rebuildStamp,
                            };
                            _byHash[hash] = entry;
                            SpawnedReplicatedUnits++;
                            NetForensics.NoteLocalUnit(hash, entry.Label);
                        }
                        else
                        {
                            SkippedNoUnit++;

                            // Once per distinct hash, never once per record: a hundred NPCs at 15 Hz
                            // would otherwise fill the event ring in three seconds and evict the very
                            // events the dump is for.
                            if (firstSighting)
                            {
                                NetForensics.Mark(NetForensicsLink.UnmatchedUnit, Time.unscaledTime,
                                    hash, room.RoomHash);
                            }
                            continue;
                        }
                    }
                }

                // The other half of the same pair: a host hash that DID resolve. `shared` in the
                // dump is the intersection of the two sets; this counter is how many host hashes
                // ever got past the lookup, which differs from it once a key set is truncated.
                if (firstSighting)
                {
                    NetForensics.Mark(NetForensicsLink.HostUnitSeen, Time.unscaledTime,
                        hash, room.RoomHash);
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
            NoteLocalKeys();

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

                    // Only a unit this mirror has ACTUALLY mirrored can be retired by absence.
                    //
                    // A unit the host has never named is not "gone" — it is "not mine to retire".
                    // Two very different faults look like that: an identity mismatch (a unit whose
                    // id was minted per-machine, so the host's hash names a body this client never
                    // built) and a world divergence (the client generated something the host did
                    // not). Hiding on absence turns either into an NPC that silently vanished —
                    // the "the client has no NPCs" report — while every counter still looks like a
                    // quiet room. Leaving it running its own AI is visibly wrong and countable
                    // (`noUnit` climbing with `hidden` flat), which is the failure a play-test can
                    // actually act on.
                    if (!entry.Mirroring) continue;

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
                if (entry.Motor != null) entry.Motor.SetReplicatedMirror(false);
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

                // The motor too, and it is not optional. `UnitController` stands its own step down
                // for a mirror, but both of its drivers return before reading that flag when the
                // unit has a motor — a motored unit is owned by the motor. Without this the client
                // kept integrating the body it was being told the position of, and step 8 kept
                // rewriting the facing. See TilePhysicsController.SetReplicatedMirror.
                if (entry.Motor == null) entry.Motor = unit.GetComponent<PFE.Systems.Physics.TilePhysicsController>();
                if (entry.Motor != null)
                {
                    entry.Motor.SetReplicatedMirror(true);
                    MotorStopped++;
                }

                MirroringCount++;

                // The link that says the mirror actually took over this unit. `mirroring` on the
                // panel counts the same thing; recording it here puts it on the timeline beside the
                // unmatched events, which is what distinguishes "never resolved" from "resolved,
                // then reverted".
                NetForensics.Mark(NetForensicsLink.UnitMirrored, Time.unscaledTime, state.EntityHash);
            }

            if (entry.Hidden)
            {
                unit.gameObject.SetActive(true);
                entry.Hidden = false;
                Shown++;
            }

            // Who else is writing the facing? Asked BEFORE the write, because the answer is what the
            // previous snapshot left behind. `ApplyMirroredState` writes the root scale's sign, which
            // is the facing every body shape maintains, so a sign that is not the one this mirror
            // wrote last time was written by somebody else on this machine. Counted rather than
            // logged: a log line per unit per snapshot would be the loudest thing in the session.
            if (state.FacingDirection != 0)
            {
                int observed = unit.transform.localScale.x < 0f ? -1 : 1;
                if (entry.LastFacing != 0 && observed != entry.LastFacing) FacingContested++;
                entry.LastFacing = state.FacingDirection < 0 ? -1 : 1;
            }

            unit.ApplyMirroredState(state);

            // A replicated teleport pulse means the next sample is a discontinuity, not motion:
            // clear the buffer anchor so PushSample snaps instead of smearing the robot across
            // the room over the interpolation window.
            bool teleported = entry.HasRobotEvents
                && ((state.RobotEvents ^ entry.LastRobotEvents) & SimUnitState.RobotEventTeleport) != 0;
            entry.LastRobotEvents = state.RobotEvents;
            entry.HasRobotEvents = true;
            if (teleported) entry.HasTarget = false;

            // The record's position reaches the transform HERE, not inside ApplyMirroredState: the
            // buffer has to ease between samples, and the rules that decide snap-vs-ease live in this
            // assembly (PFE.View cannot reference it). Snaps write immediately, so a freshly mirrored
            // unit is never drawn at its spawn position.
            PushSample(entry, state.Px, state.Py);

            entry.AbsentSnapshots = 0;
            Applied++;
        }

        /// <summary>
        /// Rebuild the hash index from the live view registry. Entries are reused so an absence
        /// counter and a mirror flag survive; entries that are neither hidden nor present any more
        /// are dropped (the unit was destroyed with its room).
        /// </summary>
        private bool TrySpawnFromRecord(
            ulong roomHash, in SimUnitState state, out UnitController spawned)
        {
            spawned = null;
            System.Func<ulong, RoomInstance> lookup = RoomLookup;
            if (lookup == null)
            {
                SpawnRefused++;
                return false;
            }

            RoomInstance room = lookup(roomHash);
            if (!PFE.Systems.Replication.ReplicatedUnitSpawner.TrySpawn(room, in state, out spawned, out _))
            {
                SpawnRefused++;
                return false;
            }

            return spawned != null;
        }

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

                    // The local key space, straight from the index's own source. Recorded here
                    // rather than at spawn because this is the only place that sees exactly the
                    // units a host record could resolve against — a unit without an id is not in
                    // this index, and "local=0" in the dump then says so outright.
                    NetForensics.NoteLocalUnit(hash, unit.EntityId.ToString());

                    // Kept so the once-per-generation bulk note can carry the same readable id
                    // without re-deriving it from the controller on a path that runs once per
                    // snapshot. One string reference per indexed unit.
                    entry.Label = unit.EntityId.ToString();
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

        /// <summary>
        /// Hand the whole local key set to the forensics recorder once per recorder generation.
        ///
        /// <para>Not per unit per snapshot: the set only changes at a rebuild, and a rebuild already
        /// notes the units it indexes. This exists for the other direction — recording switched on
        /// <i>after</i> the index was built, where the per-rebuild note has already happened and will
        /// not happen again until a miss forces one. Without it the dump prints <c>local=0</c> for a
        /// machine that holds every id, which is the exact opposite of the truth.</para>
        /// </summary>
        private void NoteLocalKeys()
        {
            if (!NetForensics.Enabled) return;
            if (_notedGeneration == NetForensics.Generation) return;

            _notedGeneration = NetForensics.Generation;
            foreach (KeyValuePair<ulong, Entry> pair in _byHash)
            {
                NetForensics.NoteLocalUnit(pair.Key, pair.Value.Label);
            }
        }

        private ulong RoomHashOf(Entry entry)        {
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
