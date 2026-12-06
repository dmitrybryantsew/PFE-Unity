using System.Collections.Generic;
using PFE.Core;
using PFE.Entities.Enemies;

namespace PFE.Entities.Units
{
    /// <summary>
    /// One <see cref="IAutoRegisteredSimTickable"/> that ticks every live <see cref="EnemyBrain"/> in
    /// a single loop — the brain lane of <see cref="UnitDriveLanes"/>.
    ///
    /// <para><b>Replaces per-brain <c>SimLoop</c> registration.</b> Brains register here (via
    /// <c>loop.UnitDrives</c>, see <see cref="UnitDriveLanes"/>) instead of on the loop itself, so
    /// spawning or destroying an enemy stops invalidating the loop's dispatch order and cost rows.
    /// The lane sits at the same bucket the brains occupied —
    /// <see cref="SimTickOrder.UnitMotor"/> − 1 — because a brain's decision must be applied by the
    /// unit's motor in the same tick.</para>
    ///
        /// <para><b>Iteration discipline.</b> Forward index walk; a brain that unregisters mid-tick (its
        /// <c>OnDestroy</c> runs at a frame boundary in practice, the guard is defence) is skipped by the
        /// Unity fake-null check rather than throwing <c>MissingReferenceException</c>. The per-brain
        /// <see cref="EnemyBrain.SimTick"/> body is called unchanged, so the freeze gate, the dead-corpse
        /// animation branch and every state tick keep their exact behaviour.</para>
        ///
        /// <para><b>Why this lane was a black box, and is not one now.</b> It measured 1,417.9 ms of
        /// exclusive time over 525 ticks on 2026-12-06 — 28 % of the whole simulation — with no child
        /// region at all, because <c>EnemyBrain</c> opened none: the lane's docstring claimed the
        /// per-brain bodies were its children, and they were not. Every phase of
        /// <see cref="EnemyBrain.SimTick"/> now opens its own region
        /// (<c>brain.corpse</c>, <c>brain.mirror</c>, <c>brain.frozen</c>, <c>brain.perception</c>,
        /// <c>brain.state</c>, <c>brain.postState</c>, <c>brain.animate</c>, <c>brain.weapons</c>), so
        /// this row's self time is the loop and nothing else.</para>
        ///
        /// <para><b>Overhead.</b> Eight regions per brain per tick: 92 brains at 30 Hz is 22,080
        /// Begin/End pairs a second, which at the documented 20-30 ns per hit is ~0.6 ms per SECOND.
        /// Measurable in the report, not in the frame.</para>
    /// </summary>
    public sealed class UnitBrainDriveSystem : IAutoRegisteredSimTickable
    {
        private readonly List<EnemyBrain> _brains = new List<EnemyBrain>();

        /// <summary>The brain bucket — one below <see cref="SimTickOrder.UnitMotor"/>, matching
        /// <see cref="EnemyBrain"/>'s own former order: decide, then the motors apply.</summary>
        public int TickOrder => SimTickOrder.UnitMotor - 1;

        /// <summary>How many brains are on the lane. The population readback for the overlay/tests.</summary>
        public int Count => _brains.Count;

        /// <summary>
        /// The brains on the lane, in registration (spawn) order — the list a brain-to-brain query
        /// should walk instead of scanning the scene.
        ///
        /// <para><b>This is the population <c>FindObjectsByType&lt;EnemyBrain&gt;</c> used to answer.</b>
        /// A brain registers here from <c>OnEnable</c> and leaves from <c>OnDisable</c>, which is the
        /// same active-and-enabled set the scene scan returns, at a list walk instead of a native
        /// object sweep. The alarm paths (<c>EnemyBrain.Budilo</c>, an alicorn's <c>alarma</c> /
        /// <c>telepat</c>) fire on every aggro and every death, so a twenty-unit fight used to run
        /// twenty full scene scans inside one or two ticks.</para>
        ///
        /// <para>Never null. May hold a brain Unity destroyed earlier in the same tick, so a caller
        /// must still test each entry — which every one of them already did.</para>
        /// </summary>
        public IReadOnlyList<EnemyBrain> All => _brains;

        /// <summary>Adds a brain. Idempotent, mirroring <see cref="SimLoop.Register"/>.</summary>
        public void Register(EnemyBrain brain)
        {
            if (brain == null || _brains.Contains(brain))
            {
                return;
            }

            // ── Deal this brain a phase in the perception cycle ───────────────────────────────────
            //
            // Registration order is spawn order, which is deterministic (same seed, same ids), so the
            // assignment is reproducible across host and client without a hash of anything.
            //
            // Without it every brain gates on the global tick index and they all sample on the same
            // one: the whole room's candidate sweeps and occlusion rays land in one tick out of ten,
            // which is what `simFrame_ms_p95` 14.53 vs `p50` 6.16 measures. Ten phases spread the
            // same work evenly and drop the peak by roughly the same factor.
            //
            // A MONOTONIC counter, not `_brains.Count`: the count falls as units die, so a replacement
            // would keep landing on the slot its predecessor vacated and a long fight would pile the
            // survivors onto one or two phases — exactly the spike this exists to remove. The counter
            // only ever advances, so each new brain takes the next phase in rotation. It is still
            // deterministic: spawn order decides it, and a respawn advances both machines identically.
            brain.SetPerceptionStagger(_nextStaggerSlot++);

            _brains.Add(brain);
        }

        /// <summary>
        /// The next phase to hand out, advanced on every registration. Deliberately not reset by
        /// <see cref="Unregister"/> — see <see cref="Register"/> for why a shrinking count is the wrong
        /// thing to key on.
        /// </summary>
        private int _nextStaggerSlot;

        /// <summary>Removes a brain; returns whether it was on the lane.</summary>
        public bool Unregister(EnemyBrain brain) => _brains.Remove(brain);

        /// <summary>Ticks every registered brain once, in registration (spawn) order.</summary>
        public void SimTick(int tickIndex)
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("units.brainDrive",
                       "units: one batch tick of every live enemy brain. calls/calls(sim.tick) == 1; the per-brain bodies are the children."))
            {
                for (int i = 0; i < _brains.Count; i++)
                {
                    EnemyBrain brain = _brains[i];
                    if (brain == null)
                    {
                        continue;
                    }

                    brain.SimTick(tickIndex);
                }
            }
        }
    }
}
