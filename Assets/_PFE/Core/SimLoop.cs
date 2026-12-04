using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;
using PFE.Entities.Units;
using PFE.Sim.Units;
// Alias, not `using System.Diagnostics;` — that namespace also declares Debug, which would make
// `Debug.Log` ambiguous with UnityEngine.Debug in every file that copies this header.
using Stopwatch = System.Diagnostics.Stopwatch;

namespace PFE.Core
{
    /// <summary>
    /// Snapshot of simulation timing, for the debug overlay and for tests. Read-only.
    /// </summary>
    public readonly struct SimMetrics
    {
        public SimMetrics(
            int tickIndex,
            float accumulator,
            float alpha,
            int ticksThisFrame,
            float averageTicksPerSecond,
            int droppedTicks,
            int tickableCount,
            int ticksPerSecond)
        {
            TickIndex = tickIndex;
            Accumulator = accumulator;
            Alpha = alpha;
            TicksThisFrame = ticksThisFrame;
            AverageTicksPerSecond = averageTicksPerSecond;
            DroppedTicks = droppedTicks;
            TickableCount = tickableCount;
            TicksPerSecond = ticksPerSecond;
        }

        /// <summary>Monotonic index of the most recently completed tick.</summary>
        public int TickIndex { get; }

        /// <summary>Unconsumed wall time carried into the next frame, in seconds.</summary>
        public float Accumulator { get; }

        /// <summary>Interpolation factor in [0,1) between the last two tick states.</summary>
        public float Alpha { get; }

        /// <summary>How many ticks ran during the frame that just ended.</summary>
        public int TicksThisFrame { get; }

        /// <summary>Measured tick rate over a rolling window. Should sit at the configured rate.</summary>
        public float AverageTicksPerSecond { get; }

        /// <summary>Cumulative ticks discarded by the spiral-of-death guard. Should stay 0.</summary>
        public int DroppedTicks { get; }

        /// <summary>Registered <see cref="ISimTickable"/> count.</summary>
        public int TickableCount { get; }

        /// <summary>Configured tick rate.</summary>
        public int TicksPerSecond { get; }
    }

    /// <summary>
    /// The fixed-step simulation driver. Owns the accumulator and the tick index; dispatches
    /// <see cref="ISimTickable.SimTick"/> in a stable, total order.
    ///
    /// <para>Runs off VContainer's <see cref="ITickable"/>, i.e. the render/player loop, which is a
    /// variable rate (60/120/144/240 Hz depending on the display). The accumulator converts that
    /// variable frame cadence into a fixed tick cadence, so simulation speed stops being a function
    /// of the player's monitor. See <c>docs/Roadmap/02_P1_FIXED_SIMULATION_TICK.md</c>.</para>
    ///
    /// <para>Stage A of the migration: this driver exists and is registered, but <b>no consumers are
    /// attached</b>. With an empty registry the loop is inert — it only advances its own counters, so
    /// gameplay is unchanged. Consumers move across in Stage C.</para>
    /// </summary>
    public sealed class SimLoop : IStartable, ITickable
    {
        private const int RateWindowFrames = 60;

        private readonly SimClock _clock;
        private readonly PfeDebugSettings _debugSettings;
        private readonly List<ISimTickable> _tickables = new();

        /// <summary>
        /// Per-tickable cost breakdown. Off by default; a measurement driver switches it on. See
        /// <see cref="TickableCostTable"/> for why this is a table and not 50 profiler regions.
        /// </summary>
        private readonly PFE.Core.Profiling.TickableCostTable _tickableCosts = new();

        /// <summary>Type name per registered tickable, index-aligned with dispatch order.</summary>
        private string[] _tickableNames = System.Array.Empty<string>();

        private double _frameTickMs;
        private double _lastTickMs;

        private bool _orderDirty;

        // Accumulator state
        private float _accumulator;
        private int _tickIndex = -1;
        private int _ticksThisFrame;
        private int _droppedTicks;

        // Rolling tick-rate measurement: ticks observed per RateWindowFrames frames.
        private int _rateWindowTicks;
        private int _rateWindowFrames;

        /// <summary>Wall time actually covered by the current window, accumulated per frame.</summary>
        private float _rateWindowSeconds;
        private float _averageTicksPerSecond;

        private GameObject _overlayObject;
        private SimDebugOverlay _overlay;

        // The five collaborators every tick reads, in dependency order. All are nullable on purpose:
        // a bare `new SimLoop(clock, settings)` — every fixture and offline harness — runs with all
        // of them null, and each consumer documents the fallback for that case. The container supplies
        // the singletons through the [Inject] constructor below; nothing pushes into a built loop.
        private readonly InterfacePauseGate _worldGate;
        private readonly RuntimeEntityIdService _entityIds;
        private readonly UnitDriveLanes _unitDrives;
        private readonly UnitWorld _unitWorld;
        private readonly MotorWorld _motorWorld;

        /// <summary>
        /// The container's constructor: every collaborator is resolved at construction time, so a
        /// built loop is complete before its first tick and no build callback has to reach back into
        /// it. <b>Marked explicitly</b> — with a second, 2-argument constructor present, leaving the
        /// choice to VContainer's constructor ordering would make a behaviour switch rest on
        /// resolution order.
        /// </summary>
        [VContainer.Inject]
        public SimLoop(
            SimClock clock,
            PfeDebugSettings debugSettings,
            InterfacePauseGate worldGate,
            RuntimeEntityIdService entityIds,
            UnitDriveLanes unitDrives,
            UnitWorld unitWorld,
            MotorWorld motorWorld)
        {
            _clock = clock;
            _debugSettings = debugSettings;
            _worldGate = worldGate;
            _entityIds = entityIds;
            _unitDrives = unitDrives;
            _unitWorld = unitWorld;
            _motorWorld = motorWorld;
        }

        /// <summary>
        /// The fixture constructor: no gate, no id service, no lanes, no worlds. Each of those is a
        /// hard <c>null</c> with a documented fallback — nothing is ever paused, ids come from the
        /// ambient <see cref="RuntimeEntityIdContext"/>, and units and motors keep their records in
        /// local fields instead of slots. This is what keeps the offline call sites unchanged.
        /// </summary>
        public SimLoop(SimClock clock, PfeDebugSettings debugSettings)
            : this(clock, debugSettings, null, null, null, null, null)
        {
        }

        /// <summary>Configured simulation clock. Canonical constants live on <see cref="SimClock"/>.</summary>
        public SimClock Clock => _clock;

        /// <summary>
        /// The host entity-id service whose tick stamp precedes every tickable — thread E's
        /// instance-level replacement for the ambient <see cref="RuntimeEntityIdContext"/> call.
        /// <b>Null in fixtures</b>, which keep stamping through the ambient facade; the container
        /// injects its singleton at construction time, and its Bind of the facade means both paths
        /// address the same allocator anyway.
        /// </summary>
        public RuntimeEntityIdService EntityIds => _entityIds;

        /// <summary>
        /// The per-population batch drive lanes (thread J, Phase 2), or null off-container. When set,
        /// lifecycle-bound tickables — <see cref="PFE.Entities.Units.UnitController"/>,
        /// <see cref="PFE.Entities.Enemies.EnemyBrain"/>, unit-owned
        /// <see cref="PFE.Systems.Physics.TilePhysicsController"/> — register with their lane instead of
        /// directly with this loop, so spawning and despawning no longer churn the dispatch order or the
        /// cost table; when null, those same entities fall back to direct
        /// <see cref="Register"/>/<see cref="Unregister"/>, which is what every fixture and offline
        /// harness (a bare <c>new SimLoop</c>) keeps doing.
        ///
        /// <para>The entities that consume the lanes reach the loop only through
        /// <c>AttachSimulation(clock, loop)</c>, so the lanes travel with the loop; the container
        /// injects its instance at construction time. The hard <c>null</c> default keeps every
        /// fixture on the direct-registration path with zero changes to their behaviour.</para>
        /// </summary>
        public UnitDriveLanes UnitDrives => _unitDrives;

        /// <summary>
        /// The unit sim-state store (thread J, Phase 2), or null off-container. When set, units
        /// keep their migrated domain blocks — today the stealth/noise/suspicion record
        /// (<see cref="PFE.Sim.Units.UnitStealthData"/>), the corpse lifecycle
        /// (<see cref="PFE.Sim.Units.UnitCorpseData"/>) and the replicated unit record
        /// (<see cref="PFE.Sim.State.SimUnitState"/>) on the slot a unit's controller acquires, more
        /// as their systems are extracted — in dense slot arrays here instead of in fields on the
        /// components, keyed by the <see cref="PFE.Sim.Units.UnitHandle"/> each registers its drive
        /// under. When null, the same units keep a local copy of the record and behave exactly as
        /// they did before the migration; that fallback is what keeps every bare
        /// <c>new SimLoop</c> fixture working unchanged.
        /// </summary>
        public UnitWorld UnitWorld => _unitWorld;

        /// <summary>
        /// The motor sim-state store (thread J, Phase 2), or null off-container. The movement record
        /// (<see cref="PFE.Sim.State.SimMotorState"/>) lives here rather than in
        /// <see cref="UnitWorld"/> because its tenants are a different population — a
        /// <c>TilePhysicsController</c> acquires from this store, a <c>UnitController</c> from that
        /// one — so keeping them apart makes each store's slots 1:1 with their owners. When null, a
        /// motor keeps its record in a local field, which is what every offline fixture does.
        /// </summary>
        public MotorWorld MotorWorld => _motorWorld;

        /// <summary>
        /// The interface pause gate — the port of <c>World.allStat</c> (<c>World.as:1385</c>). While a
        /// holder is present only the <see cref="SimTickOrder.ViewAligned"/> bucket dispatches; see
        /// <see cref="StepOnce"/> for the Oracle's own split.
        ///
        /// <para><b>Null in fixtures, and that is the contract rather than an oversight.</b> With no
        /// gate nothing is ever paused, which is exactly what every offline test and the pre-I7 game
        /// did; the container injects its instance at construction time.</para>
        /// </summary>
        public InterfacePauseGate WorldGate => _worldGate;

        /// <summary>
        /// Phase 2.4: which kind of simulation this loop drives. <b>Settable, not injected</b> — the
        /// default is <see cref="SimLoopRole.Host"/>, which keeps every fixture and the whole
        /// single-player game on the permissive context, and a Phase 4 prediction driver flips
        /// <see cref="SimLoopRole.ClientPrediction"/> on <i>its own</i> loop instance after
        /// construction. The tick dispatch then scopes <see cref="SimAuthorityContext"/> and every
        /// reviewed mutator fails loud instead of silently desyncing.
        /// </summary>
        public SimLoopRole Role { get; set; } = SimLoopRole.Host;

        /// <summary>Index of the most recently completed tick, or -1 before the first tick.</summary>
        public int TickIndex => _tickIndex;

        /// <summary>
        /// Interpolation factor in [0,1) between the last two tick states. A view pass lerps with this
        /// so rendering is smooth at any display rate while the sim stays on its fixed cadence.
        /// </summary>
        public float Alpha => _clock.SimDt > 0f ? Mathf.Clamp01(_accumulator / _clock.SimDt) : 0f;

        /// <summary>Number of registered simulation consumers.</summary>
        public int TickableCount => _tickables.Count;

        /// <summary>
        /// The per-tickable cost breakdown. Disabled unless a measurement driver sets
        /// <see cref="PFE.Core.Profiling.TickableCostTable.Enabled"/>; a disabled table costs one
        /// branch at the dispatch call site and never reaches the recorder.
        /// </summary>
        public PFE.Core.Profiling.TickableCostTable TickableCosts => _tickableCosts;

        /// <summary>
        /// Wall time this frame's dispatch loop spent inside tickables, in milliseconds. Zero unless
        /// <see cref="TickableCosts"/> is enabled — it is measured by the same timestamps, so it can
        /// never disagree with the table.
        /// </summary>
        public double LastFrameTickMs => _frameTickMs;

        /// <summary>Wall time the most recent single tick spent in its dispatch loop, in milliseconds.</summary>
        public double LastTickMs => _lastTickMs;

        public SimMetrics Metrics => new SimMetrics(
            _tickIndex,
            _accumulator,
            Alpha,
            _ticksThisFrame,
            _averageTicksPerSecond,
            _droppedTicks,
            _tickables.Count,
            _clock.TicksPerSecond);

        public void Start()
        {
            if (_debugSettings != null && _debugSettings.SimTickOverlayEnabled)
            {
                CreateOverlay();
            }
        }

        /// <summary>
        /// Adds a simulation consumer. Safe to call during startup; order is resolved lazily on the
        /// next tick, so registration order does not matter.
        /// </summary>
        public void Register(ISimTickable tickable)
        {
            if (tickable == null || _tickables.Contains(tickable))
            {
                return;
            }

            _tickables.Add(tickable);
            _orderDirty = true;
        }

        /// <summary>Removes a simulation consumer.</summary>
        public bool Unregister(ISimTickable tickable)
        {
            bool removed = _tickables.Remove(tickable);
            if (removed)
            {
                _orderDirty = true;
            }

            return removed;
        }

        /// <summary>
        /// Advances the simulation by exactly one tick and returns the index of the tick that ran.
        ///
        /// <para>Public so a future lockstep network driver can step ticks on receipt of a remote
        /// input batch instead of on wall time. Wall-clock accumulation is just one caller.</para>
        /// </summary>
        public int StepOnce()
        {
            // Phase 3.2 (F-05): stamp the tick BEFORE anything can spawn. A runtime spawn inside a
            // tickable must see this tick, and a spawn outside any tick (Awake, console, load) must see
            // the last host tick rather than a made-up zero. AdvanceTick takes a maximum, so a second
            // SimLoop in the process cannot rewind the allocator. The increment used to live just below
            // `EnsureOrder()`; it moved here so the stamp and the index can never disagree.
            _tickIndex++;
            if (_entityIds != null)
            {
                _entityIds.AdvanceTick(_tickIndex);
            }
            else
            {
                RuntimeEntityIdContext.AdvanceTick(_tickIndex);
            }

            // Phase 2.4: scope the whole dispatch so guarded mutators can tell a host tick from a
            // client prediction tick. The #if is the release half of the contract: with
            // UNITY_ASSERTIONS undefined there is no scope, no allocation and no static write in the
            // tick path at all. In that configuration the next statement is just the profiler using.
#if UNITY_ASSERTIONS
            using (SimAuthorityContext.EnterSimulation(Role))
#endif
            // The single most important number for "the room is at 2 FPS": how many ticks a FRAME
            // runs. `Advance` caps that at SimClock.MaxCatchupTicks (5), so a frame whose cost
            // exceeds 5 * SimDt saturates the cap and then the frame time IS 5 x (cost of one tick).
            // Read `calls(sim.tick) / calls(sim.frame)` to get ticks-per-frame, and
            // `total(sim.tick) / calls(sim.frame)` to get the milliseconds each frame spends in the
            // sim. If that second number is most of the frame, the fix is inside a tick, not in
            // rendering — and `sim.tick.*` below says which part.
            using (PFE.Core.Profiling.PfeProfiler.Region("sim.tick",
                "sim: one fixed tick across every ISimTickable. calls / calls(sim.frame) == ticks per frame."))
            {
                EnsureOrder();

                // The interface pause gate — the port of `allStat`.
                //
                // World.as:1385 sets `allStat = pip.active || sats.active || stand.active || guiPause
                // ? 2 : 1`, World.as:1257 gates the ROOM on `allStat == 1`, and World.as:1315-1320
                // steps gui/pip/sats under the looser `allStat >= 1`. So an open interface freezes the
                // world and keeps animating itself, and the port expresses that structurally rather
                // than as a special case: only the ViewAligned bucket dispatches while a holder is
                // present.
                //
                // Read once, outside the loop. IsWorldPaused is a HashSet count, and a tickable that
                // acquires or releases mid-tick must not change which bucket is gated part-way through
                // a tick — the Oracle reads allStat once per World.step, not once per subsystem.
                bool worldPaused = _worldGate != null && _worldGate.IsWorldPaused;

                // One bool read per tick, not per tickable: the breakdown is either on for the whole
                // dispatch or off for the whole dispatch, so the branch inside the loop is predictable
                // and a disabled table never touches Stopwatch at all.
                bool timing = _tickableCosts.Enabled;
                long tickStart = timing ? Stopwatch.GetTimestamp() : 0L;

                for (int i = 0; i < _tickables.Count; i++)
                {
                    ISimTickable tickable = _tickables[i];

                    // `_tickIndex++` above is deliberately NOT gated. The interface's own page
                    // animation and its live status panel run on this clock, so the index has to keep
                    // advancing while the world is frozen — that is the whole point of the mode.
                    if (worldPaused && tickable.TickOrder != SimTickOrder.ViewAligned)
                    {
                        continue;
                    }

                    if (timing)
                    {
                        long callStart = Stopwatch.GetTimestamp();
                        tickable.SimTick(_tickIndex);
                        _tickableCosts.Note(i, Stopwatch.GetTimestamp() - callStart);
                    }
                    else
                    {
                        tickable.SimTick(_tickIndex);
                    }
                }

                if (timing)
                {
                    _lastTickMs = ToMs(Stopwatch.GetTimestamp() - tickStart);
                    _frameTickMs += _lastTickMs;
                }

                return _tickIndex;
            }
        }

        public void Tick()
        {
            EnsureOverlay();

            // Must be fully qualified. This file is in namespace PFE.Core, and PFE.Core.Time is a
            // NAMESPACE (Assets/_PFE/Core/Time/), so a bare `Time` binds to that namespace rather than
            // to UnityEngine.Time — namespace members win over `using`-imported types. Same reason
            // CameraFollow.cs, SceneLoader.cs and UnityTimeProvider.cs all write UnityEngine.Time.
            Advance(UnityEngine.Time.unscaledDeltaTime);
        }

        /// <summary>
        /// Create the SIM CLOCK readout the first time its overlay channel is switched on.
        ///
        /// <para><b>Why this is not only in <see cref="Start"/>.</b> It used to be: the overlay was
        /// created at startup if the flag happened to be on then, and never otherwise. Now that the
        /// channel is reachable from the console mid-session (<c>col on clock</c>), a
        /// create-only-at-Start lifecycle turns every later toggle into the worst kind of bug — the
        /// reply says the overlay is on and the screen shows nothing, which is indistinguishable from
        /// the overlay being broken. The check is one flag read per tick.</para>
        /// </summary>
        private void EnsureOverlay()
        {
            if (_overlay != null) return;
            if (_debugSettings == null || !_debugSettings.SimTickOverlayEnabled) return;

            CreateOverlay();
        }

        /// <summary>
        /// Advances the accumulator by an explicit amount of wall time.
        ///
        /// <para><see cref="Tick"/> is a thin wrapper that passes <c>UnityEngine.Time.unscaledDeltaTime</c>; this
        /// overload exists so tests can drive the accumulator, the catch-up budget and the spiral
        /// guard directly, without the engine or a running player loop.</para>
        /// </summary>
        /// <param name="deltaSeconds">Wall time elapsed since the previous call, in seconds.</param>
        public void Advance(float deltaSeconds)
        {
            // Frame-level anchor for the whole sim. Every other `sim.*` region is a child of this
            // one, so its SELF time is "the frame cost that is NOT in a tick" — which is the number
            // that separates "the sim is eating the frame" from "something else is".
            using (PFE.Core.Profiling.PfeProfiler.Region("sim.frame",
                "sim: one frame's advance — parent of sim.tick. Its self time is frame cost outside the sim."))
            {
            _ticksThisFrame = 0;

            // Frame-scoped, like _ticksThisFrame: the breakdown reports "how much of THIS frame went
            // into ticks", which is only meaningful if it is cleared every frame.
            _frameTickMs = 0.0;

            // Dispatch is gated; accumulation is not, so the clock stays measurable before any
            // consumer is attached.
            bool dispatch = _debugSettings == null || _debugSettings.SimTickEnabled;

            if (!dispatch)
            {
                // Do NOT accumulate while dispatch is off. The accumulator would grow to the clamp
                // every frame and the drop guard below would then report phantom drops forever.
                _accumulator = 0f;
                UpdateRateMeasurement(deltaSeconds);
                return;
            }

            // Unscaled on purpose: game-time scaling (slow-mo, hit-stop) is a simulation concern and
            // belongs inside a tick, not in the clock that decides how many ticks to run.
            //
            // Clamp before accumulating so a single long hitch (editor pause, breakpoint, asset load)
            // cannot queue up an unbounded burst of ticks.
            float maxAccumulation = _clock.SimDt * SimClock.MaxCatchupTicks;
            _accumulator += Mathf.Min(Mathf.Max(0f, deltaSeconds), maxAccumulation);

            int guard = 0;
            while (_accumulator >= _clock.SimDt && guard < SimClock.MaxCatchupTicks)
            {
                StepOnce();
                _accumulator -= _clock.SimDt;
                guard++;
                _ticksThisFrame++;
            }

            _rateWindowTicks += _ticksThisFrame;

            // Spiral-of-death guard, second half.
            //
            // Reachability note, verified by induction rather than assumed: the input clamp above
            // already makes this branch unreachable through Advance(). Because each call adds at most
            // maxAccumulation and then drains up to MaxCatchupTicks ticks (== maxAccumulation), the
            // accumulator satisfies acc <= maxAccumulation after every call, and a rate change cannot
            // break that either (acc < SimDt_old, and SimDt_old <= MaxCatchupTicks * SimDt_new for
            // every pair of supported rates). It is kept as a cheap invariant net so that a future
            // change to the clamp, or an externally-driven tick source, cannot silently reintroduce
            // an unbounded stall. Do not add a test asserting it fires — it does not.
            if (_accumulator > maxAccumulation)
            {
                _droppedTicks += Mathf.Max(0, Mathf.FloorToInt(_accumulator / _clock.SimDt));
                _accumulator = 0f;
            }

            UpdateRateMeasurement(deltaSeconds);
            }
        }

        private void UpdateRateMeasurement(float deltaSeconds)
        {
            _rateWindowSeconds += Mathf.Max(0f, deltaSeconds);
            _rateWindowFrames++;
            if (_rateWindowFrames < RateWindowFrames)
            {
                return;
            }

            // Ticks over the window, divided by the wall time the window actually covered.
            //
            // Accumulated per frame. This used to be `RateWindowFrames * deltaSeconds` — the last
            // frame's duration applied to all 60 frames — which reports a rate inflated by
            // (window average frame time / last frame time). On an uneven frame time that is not
            // small: the live overlay read "measured 46.6 ticks/s" against a canonical 30 Hz clock
            // whose alpha and accumulator both showed the correct 33.3 ms period. The clock was
            // right; the instrument was wrong, and it was the only timing number on screen.
            float windowSeconds = Mathf.Max(_rateWindowSeconds, 1e-5f);
            _averageTicksPerSecond = _rateWindowTicks / windowSeconds;

            _rateWindowTicks = 0;
            _rateWindowFrames = 0;
            _rateWindowSeconds = 0f;
        }

        /// <summary>
        /// Stable total order: ascending <see cref="ISimTickable.TickOrder"/>, registration order as
        /// the tie-break. List.Sort is not stable, so the original index is compared explicitly.
        /// </summary>
        private void EnsureOrder()
        {
            if (!_orderDirty)
            {
                return;
            }

            var indexed = new List<KeyValuePair<int, ISimTickable>>(_tickables.Count);
            for (int i = 0; i < _tickables.Count; i++)
            {
                indexed.Add(new KeyValuePair<int, ISimTickable>(i, _tickables[i]));
            }

            indexed.Sort((a, b) =>
            {
                int byOrder = a.Value.TickOrder.CompareTo(b.Value.TickOrder);
                return byOrder != 0 ? byOrder : a.Key.CompareTo(b.Key);
            });

            for (int i = 0; i < indexed.Count; i++)
            {
                _tickables[i] = indexed[i].Value;
            }

            // The cost rows are index-aligned with the dispatch order, so they are rebuilt here and
            // nowhere else: this is the only place the order changes, and it runs once per
            // registration change rather than once per tick.
            if (_tickableNames.Length != _tickables.Count)
            {
                _tickableNames = new string[_tickables.Count];
            }

            for (int i = 0; i < _tickables.Count; i++)
            {
                _tickableNames[i] = _tickables[i].GetType().Name;
            }

            _tickableCosts.Rebuild(_tickableNames);

            _orderDirty = false;
        }

        /// <summary>Converts raw <see cref="Stopwatch"/> ticks to milliseconds.</summary>
        private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private void CreateOverlay()
        {
            _overlayObject = new GameObject("__SimDebugOverlay");
            Object.DontDestroyOnLoad(_overlayObject);
            _overlay = _overlayObject.AddComponent<SimDebugOverlay>();
            _overlay.Bind(this);
        }
    }
}
