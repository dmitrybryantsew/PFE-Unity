using System.Collections.Generic;
using PFE.Core;
using PFE.Core.Scripting;
using PFE.Data.Definitions;
using PFE.Sim.State;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The client-side display spawner for host-replicated transients — slice 3's consumer. The
    /// projector already emits every live round, thrown object and mine as a
    /// <see cref="SimProjectileState"/> set in <c>SimRoomDelta.Projectiles</c>; this class reconciles
    /// that set against the views it owns, keyed by <see cref="SimProjectileState.EntityHash"/>.
    ///
    /// <para><b>Full replace per accepted snapshot, like the looted-container set.</b> The projector
    /// emits the whole live set every tick, so presence in the snapshot IS liveness: a record not
    /// seen this snapshot is gone on the host (impacted, detonated, outlived), and its view must be
    /// destroyed — a round that lingers after the host pooled it is a ghost that no error names. The
    /// sweep is mark-and-sweep: mark on every applied record, destroy every unmarked view.</para>
    ///
    /// <para><b>The room gate is the body's gate.</b> Records arrive inside a room delta and the
    /// positions are pixels the host measured in ITS presentation room; a record from another room's
    /// delta would draw at plausible-looking but wrong coordinates in the room this client follows —
    /// the exact "third play-test" failure <see cref="PfeRemoteBodyRules.CanPlaceBodyInRoom"/> exists
    /// for on the unit side. Skipped records are counted, never guessed.</para>
    ///
    /// <para><b>A record with no resolvable weapon still gets a view.</b> The view tracks position,
    /// facing and lifetime with its renderer disabled (the honest empty state); dropping the record
    /// instead would desync the reconcile, because the host keeps sending it. The count is the
    /// readback for a content-set divergence — the intern table naming something this build lacks.</para>
    /// </summary>
    public sealed class PfeRemoteProjectileDisplay
    {
        private readonly Dictionary<ulong, PfeRemoteProjectileView> _live =
            new Dictionary<ulong, PfeRemoteProjectileView>(64);
        private readonly HashSet<ulong> _seen = new HashSet<ulong>(64);
        private readonly List<ulong> _sweep = new List<ulong>(64);
        private readonly Dictionary<ulong, int> _misses = new Dictionary<ulong, int>(64);

        /// <summary>
        /// How many consecutive snapshots a view may be absent before the sweep destroys it.
        ///
        /// <para><b>Why absence from ONE snapshot is not death.</b> The projector emits the full live
        /// set every tick <i>for the room it attributes projectiles to</i> — one room, chosen by
        /// <c>ownsProjectiles</c>. Every other room's array is length zero, and a length-zero array is
        /// also what "the host has no rounds in flight" looks like, because the wire writes
        /// <c>items?.Length ?? 0</c> and cannot tell null from empty. So a client following a room the
        /// host did not attribute this tick receives an empty array that means "no information", and a
        /// sweep on that reading destroys every live view at once.</para>
        ///
        /// <para>Play-test #11 measured exactly that shape: <c>spawned=797 destroyed=797 live=0</c>
        /// while the host was still firing — the newest forensic events were <c>ProjectileSpawned</c>
        /// at 790-792s. Each view averaged 1.85 updates before dying, which is not a round's flight.
        /// A budget of three misses costs at most ~200 ms of latency at the observed snapshot rate and
        /// removes the whole class of "one ambiguous snapshot kills the fight".</para>
        /// </summary>
        public const int MissesBeforeDestroy = 3;

        /// <summary>How many views the reconciler created.</summary>
        public int Spawned { get; private set; }

        /// <summary>How many motion samples updated an existing view.</summary>
        public int Updated { get; private set; }

        /// <summary>How many samples were refused as not newer — out-of-order unreliable delivery.</summary>
        public int RejectedStale { get; private set; }

        /// <summary>How many views the sweep destroyed, having been absent for the whole budget.</summary>
        public int Destroyed { get; private set; }

        /// <summary>
        /// How many (view, snapshot) pairs survived a miss. The control for <see cref="Destroyed"/>:
        /// if this stays 0 while views die, the sweep is not what kills them and the grace budget is
        /// not the fix — which is exactly the reading the 797/797 dump could not give.
        /// </summary>
        public int GraceHeld { get; private set; }

        /// <summary>How many records were skipped because their delta named another room.</summary>
        public int SkippedForeignRoom { get; private set; }

        /// <summary>How many records failed the receiver-side gate (no hash / unknown kind / NaN).</summary>
        public int SkippedUndisplayable { get; private set; }

        /// <summary>How many views were built with no resolvable weapon — art-less, tracking only.</summary>
        public int UnresolvedDefinitions { get; private set; }

        /// <summary>How many views are alive right now.</summary>
        public int LiveCount => _live.Count;

        /// <summary>
        /// The room this display is currently drawing into, set by the session before each accepted
        /// snapshot. A replicated impact resolves its decal against <see cref="RoomInstance.Decals"/>
        /// of this room; null means the room is not being drawn (or no room is bound), and views
        /// still track motion without stamping a mark.
        /// </summary>
        public RoomInstance LocalRoom { get; set; }

        /// <summary>Reconcile one accepted snapshot against the live view set.</summary>
        public void Apply(in SimSnapshot snapshot, ulong localRoomHash)
        {
            _seen.Clear();

            long snapshotTick = snapshot.TickIndex;
            SimRoomDelta[] rooms = snapshot.Rooms;
            if (rooms != null)
            {
                for (int r = 0; r < rooms.Length; r++)
                {
                    SimProjectileState[] records = rooms[r].Projectiles;
                    if (records == null || records.Length == 0) continue;

                    if (!PfeRemoteBodyRules.CanPlaceBodyInRoom(rooms[r].RoomHash, localRoomHash))
                    {
                        SkippedForeignRoom += records.Length;
                        continue;
                    }

                    for (int p = 0; p < records.Length; p++)
                    {
                        ApplyOne(in records[p], snapshotTick);
                    }
                }
            }

            Sweep();
        }

        /// <summary>
        /// Called with the launcher hash of every round this display sees for the FIRST time. A
        /// client's copy of the host's body has no command channel — snapshots travel host → client
        /// only — so a round appearing is the only evidence on that machine that the gun fired, and
        /// <c>SimProjectileState.LauncherHash</c> is the field that says which gun.
        ///
        /// <para>Deliberately a callback and not a body reference: this class knows nothing about
        /// bodies, and the session is the only place that holds both. A delegate keeps it that way.</para>
        /// </summary>
        public System.Action<ulong> RoundSpawned;

        /// <summary>Rounds this display saw for the first time and reported through
        /// <see cref="RoundSpawned"/>.</summary>
        public int RoundSpawnedNotified { get; private set; }

        /// <summary>New rounds whose launcher hash was zero — a round nobody owns, which cannot be
        /// routed to a gun and is exactly what a missing damage context looks like.</summary>
        public int RoundSpawnedAnonymous { get; private set; }

        /// <summary>Destroy every view. A client whose host vanished keeps no floating rounds, and a
        /// session teardown leaves nothing behind.</summary>
        public void Clear()
        {
            foreach (KeyValuePair<ulong, PfeRemoteProjectileView> entry in _live)
            {
                if (entry.Value != null) entry.Value.DestroyView();
            }
            _live.Clear();
            _seen.Clear();
            _misses.Clear();
        }

        private void ApplyOne(in SimProjectileState state, long snapshotTick)
        {
            if (!PfeRemoteProjectileRules.IsDisplayableRecord(in state))
            {
                SkippedUndisplayable++;
                NetForensics.Bump(NetForensicsLink.ProjectileSkipped);
                return;
            }

            _seen.Add(state.EntityHash);

            PfeRemoteProjectileView view;
            if (_live.TryGetValue(state.EntityHash, out view))
            {
                if (view.ApplyState(in state, snapshotTick))
                {
                    Updated++;
                    NetForensics.Bump(NetForensicsLink.ProjectileAccepted);
                }
                else
                {
                    RejectedStale++;
                }
                return;
            }

            WeaponDefinition weapon = ResolveDefinition(state.DefinitionId);
            if (weapon == null) UnresolvedDefinitions++;

            // Creation carries the first sample: a view that exists but never had a state applied
            // would draw at the origin for a frame, which is exactly the kind of wrong a screenshot
            // catches and a counter never would.
            view = PfeRemoteProjectileView.Create(
                state.EntityHash, state.Kind, weapon, in state, LocalRoom, snapshotTick);
            _live.Add(state.EntityHash, view);
            Spawned++;

            // A round this machine has never seen is the only fire signal a client gets. Reported
            // before the ring event so a session that routes it to a gun does so on the same tick the
            // view exists; a zero launcher is counted rather than silently dropped, because a round
            // with no owner is the signature of a missing damage context on the producer.
            if (state.LauncherHash != 0UL)
            {
                RoundSpawnedNotified++;
                RoundSpawned?.Invoke(state.LauncherHash);
            }
            else
            {
                RoundSpawnedAnonymous++;
            }

            // A ring event per view, not per record: a firefight creates a handful of views and
            // updates them many times a second. `weapon == null` here is the art-less case — the
            // view exists and tracks, and draws nothing.
            NetForensics.Mark(NetForensicsLink.ProjectileSpawned, Time.unscaledTime, state.EntityHash,
                0UL, state.Kind, weapon == null ? "no definition (draws nothing)" : weapon.weaponId);
        }

        private void Sweep()
        {
            if (_live.Count == 0) return;

            _sweep.Clear();
            foreach (KeyValuePair<ulong, PfeRemoteProjectileView> entry in _live)
            {
                if (_seen.Contains(entry.Key))
                {
                    // Seen this snapshot: the record is live, and any earlier miss streak is over.
                    if (_misses.Count > 0) _misses.Remove(entry.Key);
                    continue;
                }

                int misses;
                _misses.TryGetValue(entry.Key, out misses);
                misses++;

                if (misses < MissesBeforeDestroy)
                {
                    // Absent, but not long enough to call it dead. See MissesBeforeDestroy: one
                    // ambiguous snapshot (a room the host did not attribute this tick) must not
                    // destroy a round that is still in flight.
                    _misses[entry.Key] = misses;
                    GraceHeld++;
                    continue;
                }

                _sweep.Add(entry.Key);
            }

            for (int i = 0; i < _sweep.Count; i++)
            {
                PfeRemoteProjectileView view;
                if (!_live.TryGetValue(_sweep[i], out view)) continue;
                _live.Remove(_sweep[i]);
                _misses.Remove(_sweep[i]);
                if (view != null) view.DestroyView();
                Destroyed++;
            }
        }

        /// <summary>The interned id back to a definition: content id through the ambient table, asset
        /// through the same Resources scan the remote weapon view uses — one source of truth for
        /// "which weapons exist" on this machine.</summary>
        private static WeaponDefinition ResolveDefinition(ushort definitionId)
        {
            string weaponId = ContentInternContext.Weapons.GetContentId(definitionId);
            if (string.IsNullOrEmpty(weaponId)) return null;
            return PfeRemoteWeaponCatalog.ResolveById(weaponId);
        }
    }
}
