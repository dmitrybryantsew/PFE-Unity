using System.Collections.Generic;
using PFE.Data.Definitions;
using UnityEngine;

namespace PFE.Entities.Units
{
    /// <summary>
    /// One unit's <b>target-filter</b> state, sampled once per simulation tick.
    ///
    /// <para><b>Why this exists.</b> <c>EnemyBrain.RefreshTargetCandidates</c> tests every live unit
    /// against the same five predicates — alive, not <c>doop</c>, not an invulnerable player, of a
    /// different faction, not itself — once per brain per tick. Every one of those is a walk into
    /// <c>StealthData</c> or <c>SimData</c>: a null check on the sim loop, an ensured slot and a dense
    /// array index. A room of 90 units and 50 brains therefore paid ~4,500 of those walks a tick to
    /// recompute an answer that only changes when somebody dies or gets hacked.</para>
    ///
    /// <para>Sampling it once per tick in <see cref="UnitViewRegistry"/> turns the per-brain cost into
    /// a faction compare over this array. The <i>expensive</i> per-target values — the sight range
    /// product, the stealth record, the centre point — deliberately stay out of it: only the handful of
    /// units that survive this filter are ever handed to <c>EnemySensors.Evaluate</c>, so caching them
    /// here would be work spent on units no brain will look at.</para>
    /// </summary>
    public readonly struct UnitTargetView
    {
        /// <summary>The unit itself — the identity the filter result is about.</summary>
        public readonly UnitController Unit;

        /// <summary>AS3 <c>fraction</c> at sample time (a turret's <c>hack()</c> can change it).</summary>
        public readonly FactionType Faction;

        /// <summary>AS3 <c>sost == 1</c>.</summary>
        public readonly bool Alive;

        /// <summary>AS3 <c>doop</c> — scenery that happens to be a unit.</summary>
        public readonly bool NonLiving;

        /// <summary>Whether this is the player, for the invulnerable-player refusal.</summary>
        public readonly bool IsPlayer;

        /// <summary>AS3 <c>invulner</c>.</summary>
        public readonly bool Invulnerable;

        /// <summary>
        /// AS3 <c>invis</c> — a cloaked zebra (<c>UnitZebra.as:110</c>). Part of this projection
        /// because four of the oracle's target sweeps refuse such a unit by name: <c>Sats.as:464</c>,
        /// <c>UnitPet.as:387</c>, <c>UnitTurret.as:549</c> and <c>UnitNPC.as:449</c>. Nothing else in
        /// the shipped game is ever <c>invis</c>, so a single skip here covers all four without
        /// changing any other unit's candidate list.
        /// </summary>
        public readonly bool Cloaked;

        private UnitTargetView(
            UnitController unit, FactionType faction,
            bool alive, bool nonLiving, bool isPlayer, bool invulnerable, bool cloaked)
        {
            Unit = unit;
            Faction = faction;
            Alive = alive;
            NonLiving = nonLiving;
            IsPlayer = isPlayer;
            Invulnerable = invulnerable;
            Cloaked = cloaked;
        }

        /// <summary>Read the seven filter fields off a live unit, once.</summary>
        public static UnitTargetView Sample(UnitController unit) => new UnitTargetView(
            unit,
            unit.Faction,
            unit.IsAlive,
            unit.IsNonLiving,
            unit.IsPlayer,
            unit.IsInvulnerable,
            unit.IsCloaked);
    }

    /// <summary>
    /// Every live <see cref="UnitController"/> in the session — the list the snapshot projector
    /// enumerates to project units, the brains sweep for targets, and S.A.T.S. scans for candidates.
    ///
    /// <para><b>Why this exists at all.</b> The identity registry is keyed on the <i>record</i>
    /// (<c>UnitInstance</c>), by row 3.2's decision, because <c>RefreshAll</c> destroys and rebuilds the
    /// view on every room entry. That decision is right, and it means the registry cannot answer "which
    /// controller is this record's view" — <c>RoomUnitSpawner._spawned</c> can, but it is private and
    /// there is one spawner per room. So the projection needs a flat list of live views, which is what
    /// this is. It is the mirror of <see cref="EliteEnemyRegistry"/>'s shape, for a different audience:
    /// that one holds promoted units for the nameplate, this one holds every unit for replication.</para>
    ///
    /// <para><b>An instance, not a static — thread E.</b> The class used to be a process-wide static that
    /// every controller reached from <c>OnEnable</c>; that made tests share one mutable list (a spawn in
    /// fixture A was visible to fixture B's brains) and needed a manual <c>Reset()</c> in teardown. The
    /// container owns ONE instance (<c>GameLifetimeScope</c>, singleton) and hands it down the spawn
    /// chain: <c>RoomUnitSpawner</c> attaches it to every unit it builds, the player attaches it from
    /// its injection, and consumers read it through their unit or their constructor. A fixture builds
    /// <c>new UnitViewRegistry()</c> and owns it outright — no reset, no leakage.</para>
    ///
    /// <para><b>Populated from the lifecycle, not from the spawner.</b> <c>UnitController.OnEnable</c>
    /// registers and <c>OnDisable</c> unregisters against the attached instance, so a pooled or
    /// re-enabled unit is tracked correctly without a second hand-over point — the same reason
    /// <c>OnEnable</c> already re-registers with <c>SimLoop</c>. A controller is in this list <i>before</i>
    /// it has an entity id (Unity runs <c>OnEnable</c> inside <c>AddComponent</c>, before the spawner
    /// stamps it), so every consumer must filter on <see cref="UnitController.HasEntityId"/> rather than
    /// assume. Because the instance arrives just AFTER <c>AddComponent</c> returns, <c>OnEnable</c> skips
    /// registration when no instance is attached yet and <c>UnitController.AttachViewRegistries</c>
    /// registers retroactively for an already-active unit.</para>
    ///
    /// <para><b>Unity-side only.</b> <see cref="Live"/> prunes Unity fake-nulls with the engine's
    /// <c>==</c> overload, which is an ECall outside the editor. No offline fixture may touch this type;
    /// the projector's arithmetic is pinned separately in <c>SimSnapshotProjectionRules</c> and its
    /// wiring by <c>SimReplicationWiringLintTests</c>.</para>
    /// </summary>
    public sealed class UnitViewRegistry
    {
        private readonly List<UnitController> _live = new List<UnitController>();

        /// <summary>The tick <see cref="LiveForTick"/> last pruned on, so a tick prunes once.</summary>
        private int _pruneTick = int.MinValue;

        /// <summary>The per-tick target-filter projection, and the tick it was sampled on.</summary>
        private readonly List<UnitTargetView> _targetViews = new List<UnitTargetView>();
        private int _targetViewTick = int.MinValue;

        /// <summary>How many live views are tracked. No pruning; for diagnostics and lints.</summary>
        public int Count => _live.Count;

        /// <summary>The live views. Prunes destroyed entries first; never null, may be empty.</summary>
        public IReadOnlyList<UnitController> Live
        {
            get
            {
                Prune();
                return _live;
            }
        }

        /// <summary>
        /// The live views, pruned <b>at most once per simulation tick</b>.
        ///
        /// <para><b>Why this exists.</b> <see cref="Live"/> prunes on <i>every read</i>, and
        /// <see cref="Prune"/> compares every entry against <c>null</c> through the engine's overload —
        /// an ECall per unit. Every enemy brain reads the pool once per tick from
        /// <c>EnemyBrain.RefreshTargetCandidates</c>, so a room of 90 units and 50 brains paid
        /// 4,500 ECalls a tick to answer "did anything die since the last brain asked", which is the
        /// same answer 49 times out of 50. The first brain of a tick prunes; the rest read the list
        /// straight through.</para>
        ///
        /// <para><b>A unit destroyed mid-tick is still safe.</b> It stays in the list for the remainder
        /// of that tick, and every consumer already tests the entry itself —
        /// <c>RefreshTargetCandidates</c> on <c>candidate == null</c>, <c>EnemySensors.Evaluate</c> on
        /// <c>candidate == null || !candidate.IsAlive</c>. The next tick drops it.</para>
        /// </summary>
        public IReadOnlyList<UnitController> LiveForTick(int tickIndex)
        {
            if (_pruneTick != tickIndex)
            {
                Prune();
                _pruneTick = tickIndex;
            }

            return _live;
        }

        /// <summary>
        /// The per-tick target-filter projection: one <see cref="UnitTargetView"/> per live unit,
        /// sampled at most once per simulation tick.
        ///
        /// <para><b>This is the hot-path replacement for reading five world slots per candidate per
        /// brain.</b> <c>EnemyBrain.RefreshTargetCandidates</c> is its only caller, and it runs for
        /// every brain on its perception tick — so with a 90-unit room the difference is 90 slot walks
        /// a tick versus 90 × brains.</para>
        ///
        /// <para>A negative <paramref name="tickIndex"/> means "no tick to key on" (a fixture): the
        /// projection is rebuilt on every call and never cached, so a test that spawns a unit between
        /// two reads still sees it.</para>
        /// </summary>
        public IReadOnlyList<UnitTargetView> TargetViewsForTick(int tickIndex)
        {
            if (tickIndex >= 0)
            {
                if (_targetViewTick == tickIndex)
                {
                    return _targetViews;
                }

                // Also does the once-per-tick prune.
                LiveForTick(tickIndex);
            }
            else
            {
                Prune();
            }

            _targetViews.Clear();
            for (int i = 0; i < _live.Count; i++)
            {
                UnitController unit = _live[i];
                if (unit == null)
                {
                    continue;
                }

                _targetViews.Add(UnitTargetView.Sample(unit));
            }

            if (tickIndex >= 0)
            {
                _targetViewTick = tickIndex;
            }

            return _targetViews;
        }

        /// <summary>Track a view. Idempotent.</summary>
        public void Register(UnitController unit)
        {
            if (unit == null || _live.Contains(unit)) return;
            _live.Add(unit);

            // A unit that joins mid-tick must be visible to the projection immediately, or a brain
            // sampling later in the SAME tick would not see it until the next one. Dropping the stamp
            // is the whole invalidation; the rebuild happens on the next read.
            _targetViewTick = int.MinValue;
        }

        /// <summary>Stop tracking a view. Safe for one that was never registered.</summary>
        public void Unregister(UnitController unit)
        {
            if (unit == null) return;
            if (!_live.Remove(unit)) return;

            _targetViewTick = int.MinValue;
        }

        /// <summary>Drop every entry — for a new session or a scene unload.</summary>
        public void Reset()
        {
            _live.Clear();
            _pruneTick = int.MinValue;
            _targetViews.Clear();
            _targetViewTick = int.MinValue;
        }

        /// <summary>
        /// Locate a live controller by its <see cref="PFE.Core.Ids.EntityId"/>, or null if absent.
        /// Used by attacker lookups (AS3 <c>param1.owner</c> / <c>param3.weap</c>) on hit resolution.
        /// </summary>
        public UnitController FindByEntityId(PFE.Core.Ids.EntityId entityId)
        {
            if (!entityId.IsValid) return null;
            for (int i = 0; i < _live.Count; i++)
            {
                UnitController unit = _live[i];
                if (unit != null && unit.HasEntityId && unit.EntityId == entityId)
                {
                    return unit;
                }
            }

            return null;
        }

        /// <summary>
        /// Drop entries Unity destroyed without reaching <see cref="Unregister"/>. A destroyed
        /// <c>MonoBehaviour</c> compares equal to null through the engine's overload, which is why this
        /// cannot be a plain reference check.
        /// </summary>
        private void Prune()
        {
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                if (_live[i] == null) _live.RemoveAt(i);
            }
        }
    }
}
