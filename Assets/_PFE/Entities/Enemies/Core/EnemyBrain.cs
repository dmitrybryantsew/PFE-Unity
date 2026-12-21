using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Core.Profiling;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Actions;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Entities.Enemies
{
    /// <summary>
    /// Base behavioral brain for enemy AI.
    /// Runs on the fixed 30 Hz simulation clock (<see cref="ISimTickable"/>) at <see cref="SimTickOrder.UnitMotor"/> - 1.
    /// Gathers perception via <see cref="EnemySensors"/> and commands movement via <see cref="IMovementMotor"/>.
    /// </summary>
    public abstract class EnemyBrain : MonoBehaviour, ISimTickable, IEnemyBrain
    {
        [Header("Brain Settings")]
        [SerializeField] protected float _patrolSpeed = 2f;
        [SerializeField] protected float _chaseSpeed = 4f;
        /// <summary>
        /// AS3's <c>aiState == 2</c> speed. Every unit that models it scales its own run speed вЂ”
        /// <c>UnitZombie.as:709</c> is <c>maxSpeed = runSpeed * 0.6</c> вЂ” rather than using the walk
        /// speed, because state 2 is "heard something, closing on it", not "wandering".
        /// </summary>
        [SerializeField] protected float _alertSpeed = 2f;
        [SerializeField] protected float _attackRangePixels = 45f;
        [SerializeField] protected int _attackCooldownTicks = 30; // 1 second at 30 fps
        [SerializeField] protected int _patrolDurationTicks = 90; // 3 seconds
        [SerializeField] protected int _idleDurationTicks = 60;   // 2 seconds

        /// <summary>
        /// `isrnd(0.1)` (`UnitRaider.as:1120`, `:1139`) вЂ” the chance a unit at a lip probes for
        /// something to hop onto instead of turning. Nine visits in ten it turns without probing.
        /// </summary>
        protected const float PatrolProbeChance = 0.1f;

        /// <summary>
        /// `isrnd(0.1)` (`UnitRaider.as:1158`) вЂ” the chance the turn also drops the unit to idle. This
        /// is the <i>only</i> way a patrol ends; there is no patrol timer in the oracle.
        /// </summary>
        protected const float PatrolStopChance = 0.1f;

        /// <summary>
        /// How long the unit spends climbing out of the floor вЂ” AS3 <c>UnitZombie</c>'s
        /// <c>aiTCh = 24</c>, set both by <c>alarma()</c> when it promotes a buried unit
        /// (<c>UnitZombie.as:337-341</c>) and by <c>control()</c> when the target walks into the probe
        /// cell (<c>:595-601</c>). At the oracle's 30 Hz that is 0.8 s.
        ///
        /// <para>Named here rather than inlined in <c>ZombieBrain</c> because it is the length of the
        /// <see cref="EnemyAIState.Digging"/> state, and that state is driven by the base
        /// <see cref="SetState"/> timer machinery like every other one.</para>
        /// </summary>
        [SerializeField] protected int _digDurationTicks = 24;

        protected EnemyAIState _currentState = EnemyAIState.Idle;
        protected readonly EnemyBlackboard _blackboard = new EnemyBlackboard();
        protected readonly EnemySensors _sensors = new EnemySensors();

        protected UnitController _controller;
        protected IMovementMotor _motor;
        protected ITileQueryService _tileQuery;
        protected SimLoop _simLoop;

        /// <summary>
        /// The sheet animator on this unit's <c>Visual</c> child, if it has one. Resolved here rather
        /// than fetched per tick, and nullable on purpose: a bare test spawn has no renderer.
        /// </summary>
        protected UnitAnimator _animator;

        // Candidate cache to avoid per-tick allocation
        protected readonly List<UnitController> _targetCandidates = new List<UnitController>(4);

        /// <summary>
        /// AS3 <c>Unit.priorUnit</c> (<c>Unit.as:4092-4095, 4652</c>) вЂ” the unit that most recently
        /// damaged this unit from a non-zero, different faction. Allows standard hostile enemies and
        /// unhacked turrets (which do not proactively scan non-player room units) to retaliate when
        /// attacked by a hacked turret, allied NPC, or pet.
        /// </summary>
        private UnitController _retaliationTarget;

        public EnemyAIState CurrentState => _currentState;
        public EnemyBlackboard Blackboard => _blackboard;
        public EnemySensors Sensors => _sensors;

        /// <summary>
        /// The unit this brain drives, or null before it has resolved one. Read-only: the brain is the
        /// only writer, and a brain-to-brain query (an alicorn's <c>telepat</c>) has to read a
        /// neighbour's faction and liveness through it rather than re-deriving them.
        /// </summary>
        public UnitController Controller => _controller;

        /// <summary>
        /// Assign this brain's slot in the perception cycle, so the room does not sample on one tick
        /// and idle on the next nine.
        ///
        /// <para>Called by <see cref="UnitBrainDriveSystem"/> at registration with the brain's index on
        /// the lane, which is deterministic in spawn order вЂ” the same seed produces the same assignment
        /// on host and client, so a replay or a snapshot comparison stays stable. A brain that never
        /// reaches the lane keeps stagger <c>0</c>, i.e. the pre-existing global phase.</para>
        /// </summary>
        public void SetPerceptionStagger(int index)
        {
            int interval = _sensors.RaycastThrottleInterval;
            if (interval <= 0)
            {
                _sensors.RaycastStagger = 0;
                return;
            }

            int stagger = index % interval;
            _sensors.RaycastStagger = stagger < 0 ? stagger + interval : stagger;
        }

        /// <summary>
        /// Every live enemy brain in the session вЂ” the brain lane's list, not a scene scan.
        ///
        /// <para><b>Why this exists.</b> <c>EnemyBrain.Budilo</c> and an alicorn's <c>alarma</c> /
        /// <c>telepat</c> each walked <c>FindObjectsByType&lt;EnemyBrain&gt;</c>. Those are not per-tick,
        /// but they are not rare either: <c>Budilo</c> fires on every aggro and every death, and an
        /// engaged alicorn's <c>telepat</c> fires every 30 ticks вЂ” so a twenty-unit fight ran twenty
        /// native object sweeps inside one or two ticks, which is exactly the shape of a frame spike
        /// that no per-region profiler row explains.</para>
        ///
        /// <para><see cref="UnitBrainDriveSystem"/> is the same population: a brain registers from
        /// <c>OnEnable</c> and leaves from <c>OnDisable</c>, which is the active-and-enabled set the
        /// scene scan returns. A brain with no sim loop, or a fixture, still gets the scan.</para>
        /// </summary>
        protected IReadOnlyList<EnemyBrain> LiveBrains()
        {
            UnitDriveLanes drives = _simLoop != null ? _simLoop.UnitDrives : null;
            UnitBrainDriveSystem lane = drives != null ? drives.Brains : null;

            return lane != null ? lane.All : FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None);
        }

        /// <summary>
        /// Every live unit in the session вЂ” the view registry's list, not a scene scan. The unit-side
        /// twin of <see cref="LiveBrains"/>, for a query that needs controllers rather than brains
        /// (a zombie's radiation heal, the necromancer's player lookup).
        /// </summary>
        protected IReadOnlyList<UnitController> LiveUnits()
        {
            UnitViewRegistry registry = _controller != null ? _controller.ViewRegistry : null;

            return registry != null
                ? registry.Live
                : FindObjectsByType<UnitController>(FindObjectsSortMode.None);
        }

        /// <summary>
        /// The coarse external alert status, derived from <see cref="CurrentState"/> by the single
        /// mapping in <see cref="EnemyAlertLevelMath"/>. Virtual so a family whose real engagement
        /// signal lives in its own ladder (the turret's <c>TurretAIStateMath</c>) can override with
        /// that instead of the generic state mirror.
        /// </summary>
        public virtual EnemyAlertLevel AlertLevel => EnemyAlertLevelMath.FromState(_currentState);

        /// <summary>
        /// The <b>AS3 <c>aiState</c></b> this brain's unit is in, as a raw integer вЂ” the value a state
        /// lamp indexes its frames with. Defaults to <see cref="CurrentState"/>'s value, which is the
        /// identity for every archetype whose enum <i>is</i> AS3's numbering.
        ///
        /// <para><b>Why this is not just <c>(int)CurrentState</c> everywhere.</b> The port's
        /// <see cref="EnemyAIState"/> is a <i>generic</i> enemy vocabulary, and it diverges from AS3's
        /// turret ladder at 3: the port's <c>Attack = 7</c> is a stop-and-swing construct AS3 does not
        /// have, while a turret's <c>aiState 3</c> means "committed, firing". Reading the enum gave a
        /// turret lamp frame 1 (empty) forever, and frame 8 (clamped to the boss frame) the one time
        /// something wrote <c>Attack</c>. <c>TrapBrain</c> overrides this with its own
        /// <c>TurretAIStateMath</c> state so the lamp and the behaviour read one number.</para>
        /// </summary>
        public virtual int LampStateIndex => (int)_currentState;

        /// <summary>
        /// The live targets this brain evaluated this tick, exposed read-only so the debug overlay can
        /// ask the same question the sensor asked.
        ///
        /// <para><b>Why the overlay needs this and cannot guess.</b> Since the hearing radius is
        /// <c>noise Г— ear Г— earMult</c> rather than a constant, there is no longer a single number to
        /// draw вЂ” the circle's size depends on how loud the thing being listened for is. Drawing a
        /// fixed circle would be drawing the old bug. So the overlay reads the candidates the sensor
        /// actually used and takes the loudest one's noise, which is exactly what decides whether
        /// anything is audible at all.</para>
        /// </summary>
        public IReadOnlyList<UnitController> TargetCandidates => _targetCandidates;

        /// <summary>
        /// The sensor origin, projected from <see cref="GetEyePositionPixels"/>.
        ///
        /// <para><b>One expression, two readers.</b> The brain's own tick casts from this, and so does
        /// the debug overlay. Writing the arithmetic a second time in the overlay would make the drawn
        /// vision cone a claim about the overlay rather than about the sensor вЂ” and the day the two
        /// drifted, the picture would look authoritative and be wrong.</para>
        /// </summary>
        public Vector2 EyePositionPixels => GetEyePositionPixels();

        /// <summary>
        /// Runs at order 24, immediately before <see cref="SimTickOrder.UnitMotor"/> (25).
        /// Ensures motor intent is enacted in the exact same simulation tick.
        /// </summary>
        public virtual int TickOrder => SimTickOrder.UnitMotor - 1;

        protected virtual void Awake()
        {
            ResolveComponents();
        }

        /// <summary>
        /// Resolve the sibling components this brain drives вЂ” the unit controller, the movement motor and
        /// the sheet animator. Idempotent, and safe to call before any of them exists.
        ///
        /// <para><b>Why this is a method called from three places rather than three lines in
        /// <see cref="Awake"/>.</b> <c>Awake</c> is the wrong place to depend on a sibling existing, and
        /// that is documented engine behaviour rather than a style preference: the manual for
        /// <c>MonoBehaviour.Awake</c> states the order Unity calls components' <c>Awake</c> is not
        /// deterministic and warns that you must not assume "a reference set up by one GameObject's
        /// Awake will be usable in another GameObject's Awake", and <c>RequireComponent</c>'s page says a
        /// required component is added "as a dependency" when <c>AddComponent</c> is called.</para>
        ///
        /// <para><b>The bug this fixes, because it cost a play-test.</b> <c>ZombieController</c> is
        /// decorated <c>[RequireComponent(typeof(ZombieBrain))]</c>, so
        /// <c>AddComponent&lt;ZombieController&gt;()</c> creates the <b>brain first</b> and runs its
        /// <c>Awake</c> before the controller exists. The brain's
        /// <c>GetComponent&lt;UnitController&gt;()</c> therefore returned <c>null</c>, and nothing ever
        /// retried it, so <c>_controller</c> stayed null for the unit's entire life. <b>Two visible
        /// symptoms, one cause:</b> <see cref="ZombieBrain.ResolveAnimState"/> early-returns <c>null</c>
        /// when <c>_controller</c> is null, so nothing ever drove the animator and the zombie showed no
        /// walk or run; and <c>ZombieBrain.ExecuteAttackAction</c> dereferenced it, so every attack
        /// attempt threw <c>NullReferenceException</c> out of the sim loop.</para>
        ///
        /// <para><c>_motor</c> was unaffected вЂ” <c>RoomUnitSpawner</c> adds the motor <i>before</i> the
        /// controller вЂ” which is exactly why the zombie could still move around while displaying no
        /// animation at all. The two symptoms looked like two bugs and were one.</para>
        /// </summary>
        protected void ResolveComponents()
        {
            if (_controller == null) _controller = GetComponent<UnitController>();
            if (_motor == null) _motor = GetComponent<IMovementMotor>();

            // Include inactive children: RoomUnitSpawner builds the "Visual" child and adds the animator
            // to it before this controller exists, but a future spawner that deactivates the visual while
            // it warms up would otherwise leave this null and silently kill the animation.
            if (_animator == null) _animator = GetComponentInChildren<UnitAnimator>(true);

            SyncSensorTuning();
        }

        /// <summary>
        /// Push this unit's own sensory numbers from its definition into <see cref="_sensors"/>.
        ///
        /// <para><b>Without this the sensors are a deaf-and-blind default for everyone.</b>
        /// <see cref="EnemySensors.Ear"/> and <see cref="EnemySensors.ObservationPower"/> are per-unit
        /// data вЂ” <c>ear='0'</c> is authored by every small robot in the roster and <c>obs='6'</c> by
        /// <c>zombie9</c> вЂ” and they are the listener's half of both perception formulas. They were
        /// never read from the unit, so every enemy heard with the same ears and noticed at the same
        /// rate; that is the same failure shape as the constant hearing radius, one layer down.</para>
        ///
        /// <para>Called from two places because the two are ordered by Unity rather than by this code:
        /// <see cref="ResolveComponents"/> runs at <c>Awake</c>, when <c>Stats</c> may still be null, and
        /// <see cref="OnDefinitionAssigned"/> runs the moment it is not. Calling it twice is free and
        /// calling it once at the wrong moment is a silent default.</para>
        /// </summary>
        protected void SyncSensorTuning()
        {
            if (_controller == null)
            {
                return;
            }

            _sensors.Ear = _controller.Ear;
            _sensors.ObservationPower = _controller.ObservationPower;

            // AS3 `Unit.vision` вЂ” the sight-RANGE scale, which is a different field from `observ`
            // (the suspicion rate) and used to have no writer here at all. Two `<comb>` rows author it
            // (0.8, 0.3) and every other unit keeps the neutral 1, so the omission made those two see
            // normally instead of badly. See EnemySensors.VisionPower.
            _sensors.VisionPower = _controller.VisionPower;
        }

        /// <summary>
        /// Hand the unit controller over explicitly, then re-resolve everything else.
        ///
        /// <para><b>Called by <see cref="EnemyController.Awake"/>, which is the only place that knows
        /// the controller has just come into existence.</b> <see cref="ResolveComponents"/> would find it
        /// too, but only from its <i>next</i> call onwards вЂ” and by then the brain's own <c>Awake</c> has
        /// already run and returned. Handing it over here means <c>_controller</c> is correct before any
        /// <c>Initialize</c> call, so a brain reading the definition in
        /// <see cref="OnDefinitionAssigned"/> can never observe a half-built unit.</para>
        /// </summary>
        public virtual void AttachController(UnitController controller)
        {
            _controller = controller;
            ResolveComponents();
            _blackboard.FacingDirection = _controller != null ? _controller.FacingDirection : 1;
        }

        protected virtual void OnDestroy()
        {
            if (_simLoop != null)
            {
                UnregisterSimDrive();
                _simLoop = null;
            }
        }

        /// <summary>
        /// Attaches simulation loop and tile query services from room spawner.
        /// </summary>
        public virtual void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            _tileQuery = tileQuery;
            _simLoop = simLoop;

            // The brain is created by `[RequireComponent]` before the controller exists, so its `Awake`
            // could not see it. Re-resolve here: this is the last seam before the brain starts ticking,
            // and it is also the only one that runs in a venue where `Awake` does not (EditMode).
            ResolveComponents();

            if (_simLoop != null)
            {
                // Loud rather than silent. A brain with no controller cannot move, attack or animate, and
                // the previous failure mode was exactly this вЂ” a unit that stood there with no log line,
                // which reads as "the animator is broken" and costs a play-test to re-diagnose. Only
                // warned when the brain is actually about to be registered, so a bare test spawn stays
                // quiet.
                if (_controller == null)
                {
                    Debug.LogWarning(
                        $"[{GetType().Name}] no UnitController on '{name}': this brain will not move, " +
                        "attack or animate. Attach the controller first, or call AttachController.",
                        this);
                }

                RegisterSimDrive();
            }

            _blackboard.FacingDirection = _controller != null ? _controller.FacingDirection : 1;
            SetState(EnemyAIState.Idle);
        }

        /// <summary>
        /// Registers this brain with the batch brain lane when the loop carries one (thread J,
        /// Phase 2), else directly with the loop вЂ” the fixture fallback documented on
        /// <see cref="PFE.Core.SimLoop.UnitDrives"/>. See <see cref="UnitDriveLanes"/> for why the
        /// lane replaces per-brain <c>SimLoop</c> registration.
        /// </summary>
        private void RegisterSimDrive()
        {
            // A mirrored brain is unregistered by design вЂ” see SetReplicatedMirror. Checking the flag
            // here as well is what closes the one real race: the network layer can reach a unit
            // between the spawner's AddComponent and its Initialize, so the flag may already be set
            // by the time this registers.
            if (_replicatedMirror) return;

            UnitDriveLanes drives = _simLoop.UnitDrives;
            if (drives != null)
            {
                drives.Brains.Register(this);
            }
            else
            {
                _simLoop.Register(this);
            }
        }

        /// <summary>The unregister half of <see cref="RegisterSimDrive"/> вЂ” same lane-or-loop choice.</summary>
        private void UnregisterSimDrive()
        {
            UnitDriveLanes drives = _simLoop.UnitDrives;
            if (drives != null)
            {
                drives.Brains.Unregister(this);
            }
            else
            {
                _simLoop.Unregister(this);
            }
        }

        /// <summary>
        /// True when this brain is not the authority for its unit: a client's copy of a host-spawned
        /// NPC. See <see cref="SetReplicatedMirror"/>.
        /// </summary>
        [PFE.Core.LocalOnly(Note = "A client-side execution mode; never replicated")]
        private bool _replicatedMirror;

        /// <summary>
        /// Stop (or resume) being the authority for this unit's behaviour.
        ///
        /// <para><b>Why this unregisters instead of early-returning.</b> Nine brain subclasses
        /// override <see cref="SimTick"/>, and a subclass that overrides without calling
        /// <c>base</c> would sail straight past a flag check inside the base method. The drive lane
        /// is the one seam every brain вЂ” base or override вЂ” must pass through to be called at all, so
        /// leaving it is a gate that cannot be bypassed. The base method still returns early as a
        /// second line of defence and as documentation for anyone reading a subclass.</para>
        ///
        /// <para><b>Why resuming is possible.</b> A peer that leaves a session, or a process that
        /// later becomes the host of its own game, must get its brains back. The flag is the only
        /// state this holds, so the transition is symmetric and idempotent.</para>
        /// </summary>
        public void SetReplicatedMirror(bool mirrored)
        {
            if (_replicatedMirror == mirrored) return;
            _replicatedMirror = mirrored;

            if (_simLoop == null) return;
            if (mirrored) UnregisterSimDrive();
            else RegisterSimDrive();
        }

        /// <summary>Whether this brain is currently mirroring host state. See
        /// <see cref="SetReplicatedMirror"/>.</summary>
        public bool IsReplicatedMirror => _replicatedMirror;

        /// <summary>
        /// Called by <see cref="EnemyController"/> as soon as its <see cref="PFE.Data.Definitions.UnitDefinition"/>
        /// has been assigned вЂ” the moment a brain can read the unit's real numbers.
        ///
        /// <para><b>Why a hook and not just <see cref="Awake"/>.</b> <c>RoomUnitSpawner</c> adds the
        /// controller (which runs <c>Awake</c>) and only then calls
        /// <c>controller.Initialize(definition, stats)</c>, so at <c>Awake</c> time <c>Stats</c> is
        /// <c>null</c> and any data read there silently keeps the serialized placeholder. The
        /// alternative вЂ” reading lazily on every tick вЂ” would hide the same failure and cost a null
        /// check per tick forever.</para>
        /// </summary>
        public virtual void OnDefinitionAssigned()
        {
            // `Stats` is real from here on, so this is the first moment the sensor tuning can be read.
            SyncSensorTuning();
        }

        /// <summary>
        /// Called once with this unit's <see cref="UnitInstance"/> after the controller has applied the
        /// placement's own fields вЂ” AS3's <c>setPos</c>, the step <c>Location.createUnit</c> reaches
        /// through <c>putLoc</c> immediately after the <c>Unit</c> constructor returns.
        ///
        /// <para><b>Why the placement needs its own hook rather than riding on
        /// <see cref="OnDefinitionAssigned"/>.</b> They carry different things. The definition is shared
        /// by every instance of a unit id and arrives through
        /// <c>controller.Initialize(definition, stats)</c>; the placement is per-spawn вЂ” facing, the
        /// authored <c>&lt;obj&gt;</c> attributes, and the ambush tier rolled for this one zombie вЂ” and it
        /// arrives through <c>controller.ApplyPlacement(unit)</c>. The oracle keeps them apart in the same
        /// way: the constructor reads the shared row, <c>setPos</c> reads the placed node.</para>
        ///
        /// <para><b>Ordering is safe without a guard.</b> <c>RoomUnitSpawner.Spawn</c> runs
        /// synchronously and calls <c>ApplyPlacement</c> as its last act, so no sim tick can run between
        /// the brain registering with <see cref="SimLoop"/> and this call вЂ” a brain may enter a
        /// placement-derived state here without the sim observing a tick of the wrong one.</para>
        ///
        /// <para><b>Why the sensor sync is repeated here.</b> <c>ApplyPlacement</c> is also where a
        /// starred enemy is promoted, and tier 4 adds <c>observ += 8</c> (<c>Unit.as:1666</c>). The
        /// <see cref="OnDefinitionAssigned"/> sync ran before that, so without a second read a tier-4
        /// elite would keep an ordinary unit's observation power and its <c>+8</c> would be inert вЂ”
        /// silently, because nothing else reads the field. Re-syncing here is one call and is ordered
        /// <i>before</i> any subclass body (every override calls <c>base</c> first), which is what keeps
        /// <c>ZombieBrain</c>'s buried <c>ear</c> override winning.</para>
        /// </summary>
        public virtual void OnPlacementApplied(UnitInstance placement)
        {
            SyncSensorTuning();

            // The placement's `turn` вЂ” resolved by `UnitController.ApplyPlacement` one line before this
            // hook runs вЂ” is the cone's first real direction. See SyncFacingFromController for why the
            // seed in Initialize could not have seen it.
            SyncFacingFromController();

            // AS3 `Unit.as:1566-1586` вЂ” `scrAlarm` is built here from the placement's `alarm`
            // attribute and its `<scr eve="alarm">` child. The brain only records whether the
            // placement authored one; the room's scripting layer resolves and runs it when the first
            // sighting commits. See TryStartAuthoredAlarmScript.
            _hasAuthoredAlarmScript = PlacementAuthorsAlarmScript(placement);
        }

        /// <summary>
        /// Whether this unit's placement authored an alarm script вЂ” AS3's <c>scrAlarm != null</c>,
        /// resolved from the placement at spawn.
        ///
        /// <para><b>Why this is a field and not a live lookup.</b> The placement arrives once
        /// (<see cref="OnPlacementApplied"/>) and is not reachable from the brain afterwards вЂ” the same
        /// reason <c>_digger</c> is cached. One bool, written once, read every perception tick.</para>
        /// </summary>
        private bool _hasAuthoredAlarmScript;

        /// <summary>
        /// AS3 <c>UnitRaider.scrAlarmOn</c> (<c>UnitRaider.as:59</c>, default <c>true</c>) вЂ” the
        /// one-shot latch on the authored unit alarm script. The first committed sighting clears it
        /// and starts the script once (<c>:802-806</c>); taking damage clears it too
        /// (<c>:1457</c>), so a unit shot before it ever saw the player never plays the scene.
        /// </summary>
        protected bool _scrAlarmOn = true;

        /// <summary>
        /// The oracle's <c>if(scrAlarmOn &amp;&amp; scrAlarm) { scrAlarm.start(); scrAlarmOn = false;
        /// return; }</c> (<c>UnitRaider.as:800-807</c>) вЂ” the alarm-script half of the first committed
        /// sighting.
        ///
        /// <para><b>Why it is separate from the perception pass.</b> The script belongs to the room's
        /// <c>ScriptRunner</c>, which this brain cannot reach; <see cref="RunAuthoredAlarmScript"/>
        /// asks the controller to raise <see cref="UnitController.UnitAlarmScriptRequested"/>, which
        /// <c>RoomUnitSpawner</c> forwards to <c>AreaTriggerSystem.OnUnitAlarm</c> вЂ” the same split
        /// <c>OnUnitDestroyed</c> uses for death scripts.</para>
        ///
        /// <para><b>Not a room alarm.</b> The authored <c>eve="alarm"</c> script is a per-unit story
        /// beat (the slaver <c>overseer</c> freezing itself to talk); a script that wants the room
        /// alarm says <c>&lt;s act="alarm"/&gt;</c>, which the runner routes to
        /// <c>SecurityRuntime.RaiseAlarm</c>. Calling <c>SecurityRuntime.NotifySighting</c> here
        /// substituted "any armed panel in the room" for the authored script вЂ” a different mechanic.</para>
        /// </summary>
        protected bool TryStartAuthoredAlarmScript()
        {
            if (!_hasAuthoredAlarmScript || !_scrAlarmOn || _blackboard.TargetUnit == null)
            {
                return false;
            }

            _scrAlarmOn = false;
            RunAuthoredAlarmScript();
            return true;
        }

        /// <summary>Start this unit's authored alarm script through the controller's room seam.</summary>
        protected virtual void RunAuthoredAlarmScript()
        {
            _controller?.RequestUnitAlarmScript();
        }

        /// <summary>
        /// Read AS3's two sources of <c>scrAlarm</c> off a placement: the <c>alarm="вЂ¦"</c> attribute
        /// (<c>Unit.as:1586</c>, <c>this.scrAlarm = World.w.game.getScript(this.mapxml.@alarm, this)</c>)
        /// and a <c>&lt;scr eve="alarm"&gt;</c> child (<c>:1566-1575</c>).
        ///
        /// <para><b>This gate is what "a large-radius alert when a barricade breaks" turned out to
        /// be.</b> The port raised a room alarm on the <i>first sighting by any hostile in a room with
        /// an armed panel</i>, and a room alarm pulses <c>loc.budilo(x, y, 1500)</c> every 30 ticks for
        /// 240 ticks вЂ” so one guard seeing you through a hole you had just kicked in a barricade woke
        /// everything within 15 units. The oracle never behaves that way: <c>scrAlarm</c> is null for
        /// every unit whose placement does not author one, and only <b>three</b> of the shipped
        /// placements do вЂ” <c>&lt;obj id="ranger" alarm="rangerStory3" вЂ¦&gt;</c> in <c>RoomsMbase</c>,
        /// and a <c>&lt;scr eve="alarm"&gt;</c> child on the raider in <c>Rooms</c>' <c>room_3_1</c>
        /// and on the slaver in <c>RoomsSerial</c>' <c>room_6_0</c>. Everything else's
        /// <c>alarma()</c> is a local state change, which the port already models separately
        /// (<see cref="Alarma"/>).</para>
        /// </summary>
        private static bool PlacementAuthorsAlarmScript(UnitInstance placement)
        {
            if (placement == null) return false;

            if (!string.IsNullOrEmpty(placement.GetAttribute("alarm"))) return true;

            List<MapObjectScriptData> scripts = placement.scripts;
            if (scripts == null) return false;

            for (int i = 0; i < scripts.Count; i++)
            {
                MapObjectScriptData script = scripts[i];
                if (script == null) continue;
                if (string.Equals(script.eventName, "alarm", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Scale the three speeds this brain drives with вЂ” AS3's tier-4 hero block,
        /// <c>walkSpeed *= 1.4</c>, <c>sitSpeed *= 1.4</c>, <c>runSpeed *= 1.25</c>
        /// (<c>Unit.as:1667-1669</c>).
        ///
        /// <para><b>Why the base class owns it.</b> Every archetype computes <c>_patrolSpeed</c> /
        /// <c>_chaseSpeed</c> / <c>_alertSpeed</c> from the definition in its own
        /// <see cref="OnDefinitionAssigned"/> вЂ” <c>ArmedShooterBrain</c> keeps its own
        /// <c>_walkSpeed</c>/<c>_runSpeed</c> pair on top вЂ” but all three fields are declared here, so
        /// one multiply covers every family. A per-brain implementation would be nine copies of the same
        /// three lines and nine chances to miss one.</para>
        ///
        /// <para><b>The mapping is a port choice, not an oracle citation.</b> AS3's three names are
        /// <c>walkSpeed</c>, <c>sitSpeed</c> (the speed while standing and aiming) and <c>runSpeed</c>.
        /// The port's three are patrol, alert and chase. Patrol is the walk/sit pair and chase is the
        /// run, so those two are exact. <b>Alert takes the run factor</b> because three of the five
        /// archetypes derive it from the run speed (<c>ArmedShooterBrain</c>: <c>_runSpeed * 0.6f</c>,
        /// <c>BeastBrain</c>: <c>_chaseSpeed * 0.7f</c>, <c>FlyerBrain</c>: <c>_flySpeed * 1.2f</c>) вЂ”
        /// scaling it by the walk factor instead would make a tier-4 beast move <i>slower</i> when
        /// alert than when patrolling.</para>
        ///
        /// <para><b>Called once.</b> <c>UnitController.ApplyHeroTier</c> guards its whole body, so a
        /// second <c>ApplyPlacement</c> cannot compound these вЂ” the same trap
        /// <c>RobotController.ApplyVariantTuning</c> documents for <c>DamageScale</c>.</para>
        /// </summary>
        public virtual void ScaleMovementSpeeds(float walkScale, float runScale)
        {
            _patrolSpeed *= walkScale;
            _alertSpeed *= runScale;
            _chaseSpeed *= runScale;
        }

        public virtual void SetState(EnemyAIState newState)
        {
            if (_currentState == newState && newState != EnemyAIState.Idle)
            {
                return;
            }

            EnemyAIState previousState = _currentState;
            _currentState = newState;
            (_controller as EnemyController)?.OnAIStateChanged(newState);

            switch (newState)
            {
                case EnemyAIState.Idle:
                    _blackboard.StateTimerTicks = _idleDurationTicks;
                    StopMovement();
                    ClearInvestigation(previousState);
                    break;

                case EnemyAIState.Patrol:
                    _blackboard.StateTimerTicks = _patrolDurationTicks;
                    ClearInvestigation(previousState);
                    break;

                case EnemyAIState.Alert:
                    _blackboard.StateTimerTicks = _patrolDurationTicks;
                    break;

                case EnemyAIState.CombatChase:
                    // `aiState <= 1` вЂ” Idle/Patrol ONLY. Alert is deliberately NOT in this set.
                    //
                    // This is the robot's `shok` gate, and getting it wrong silences the unit.
                    // `UnitAIRobot.alarma()` is:
                    // `if(sost == 1 && aiState <= 1) { вЂ¦ shok = Math.floor(Math.random() * 15 + 5); }`
                    // (`UnitAIRobot.as:134-141`). A robot that is already searching (`aiState == 2`) or
                    // chasing (`aiState == 3`) is NOT startled again, so `alarma()` is a no-op for it.
                    // The port's `Alert` is the oracle's searching state, i.e. `aiState == 2`, so
                    // including it here re-armed `shok` on every Alert в†’ CombatChase transition вЂ” and
                    // the state machine makes that transition repeatedly. `shok` then never reached 0,
                    // and since the oracle's fire gate is `aiAttackOch == 0 && shok <= 0`
                    // (`UnitAIRobot.as:585`, ported in `RobotBrain.ExecuteAttackAction`), the robot
                    // stood there armed and silent forever. Reported as "bot has weapon now but it's
                    // not using it, it's just alert", with `shok11` in the F3 label.
                    if (previousState == EnemyAIState.Idle || previousState == EnemyAIState.Patrol)
                    {
                        // AS3 `alarma()` sets `shok` as it promotes an unaware unit into the chase
                        // (`UnitZombie.as:344-346`), so "entered the chase from an unaware state" is the
                        // port's equivalent moment. 5..19 вЂ” see `StaggerMath.AlarmTicks`. This was 3..7.
                        _blackboard.ShockTimerTicks = StaggerMath.AlarmTicks(
                            UnityEngine.Random.Range(0, StaggerMath.AlarmRollRange));

                        // вЂ¦and this is also the oracle's `budilo()` moment: a unit that has just acquired
                        // a target shouts to its neighbours. See Budilo for the radius and the ear gate.
                        Budilo();
                    }
                    break;

                case EnemyAIState.Attack:
                    _blackboard.AttackCooldownTicks = _attackCooldownTicks;
                    StopMovement();
                    break;

                case EnemyAIState.Buried:
                    // AS3 `zakop()` (UnitZombie.as:414-445) also sets `fixed = true` (no locomotion),
                    // `invis = true` (see the note in ZombieBrain вЂ” nothing in the port reads an
                    // invisibility flag), `scY = 0` and `Y1 = Y2` (the unit shrinks into its own floor
                    // line), and zeroes `stealthMult`. Only the movement half has a port equivalent, and
                    // it is the half the player can see.
                    StopMovement();
                    break;

                case EnemyAIState.Digging:
                    // AS3 sets `aiTCh` at the two points of entry, not in one place: `alarma()` uses 24
                    // (UnitZombie.as:340) and so does the `celUnit` branch of `control()` (:600).
                    _blackboard.StateTimerTicks = _digDurationTicks;
                    StopMovement();
                    break;

                case EnemyAIState.PrepareSuper:
                case EnemyAIState.SuperAttack:
                    // AS3 applies no movement acceleration in either state: the `aiState == 2 || 3`
                    // branch is an `else if` of the same chain, so `dx` is left to the brake. Stopping
                    // the desired speed is the port's equivalent вЂ” the motor's own friction then bleeds
                    // the residual velocity exactly as `tormoz` does.
                    //
                    // The pounce is unaffected: it writes its own velocity AFTER this call, from
                    // `superSila()`, which is where the oracle writes `dx`/`dy` too.
                    StopMovement();
                    break;

                case EnemyAIState.Dead:
                    StopMovement();
                    // Draw the corpse on the frame it dies, not on the next tick. The oracle selects the
                    // death row from `sost` inside the same `animate()` call that sees the unit die
                    // (UnitZombie.as:234-251), and a unit that has been unregistered from the sim вЂ” or
                    // one whose next tick is 33 ms away вЂ” would otherwise hold its last walking frame.
                    UpdateAnimation();
                    // AS3 `Unit.die()` calls `loc.budilo(X, Y - scY / 2, this.noiseDie)` with
                    // `noiseDie = 800` вЂ” a kill is the loudest thing in the game and pulls the room.
                    Budilo(NoiseMath.DeathAlarmRadius);
                    break;
            }
        }

        /// <summary>
        /// Drop a pending sound investigation when this unit gives up on one.
        ///
        /// <para><b>This is the second half of the "permanently Alert" bug.</b> The hearing flag used to
        /// be set every tick the target was in range and cleared only by physically arriving within
        /// 20 px, so a unit that could not reach the position вЂ” one behind a wall, one on a ledge вЂ”
        /// stayed in <see cref="EnemyAIState.Alert"/> forever. In the oracle the investigation lives in
        /// <c>celX</c>/<c>celY</c>, and <c>celUnit</c> is nulled whenever the unit is not in state 2 or
        /// 3; leaving those states <i>is</i> the reset. So the clear happens on the transition out of
        /// Alert/Chase, not on a timer.</para>
        ///
        /// <para>Deliberately not cleared on every entry to Idle: <c>SetState(Idle)</c> is also how a
        /// unit re-enters the state it is already in (the guard at the top of <see cref="SetState"/>
        /// exempts Idle), and clearing there would drop a sound heard on the same tick.</para>
        /// </summary>
        private void ClearInvestigation(EnemyAIState previousState)
        {
            if (previousState == EnemyAIState.Alert || previousState == EnemyAIState.CombatChase)
            {
                _blackboard.HasHeardNoise = false;
            }
        }

        /// <summary>
        /// AS3 <c>Unit.budilo(param1 = 500)</c> вЂ” shout to every unit on the same side, then let each of
        /// them decide whether it heard.
        ///
        /// <para><b>Four rules, and the port had none of them.</b> The oracle's loop
        /// (<c>actionscript_project_context.txt:126071-126098</c>) walks <c>loc.units</c>, keeps only
        /// same-faction living units, <b>skips an <c>unres</c> receiver outright</b>, and reaches a
        /// neighbour when <c>distВІ &lt; radiusВІ Г— neighbour.earВІ</c> вЂ” the <b>receiver's</b> ear, not
        /// the shouter's. So a deaf ally never receives an alarm. Robots are the one exception: the
        /// <c>opt.robot</c> branch uses a plain <c>distВІ &lt; radiusВІ</c> with no ear factor, which is
        /// the only thing that makes the robot network reachable at all, because every robot authors
        /// <c>ear='0'</c>. The position handed over is randomised by <c>В±125 px</c>, never exact.</para>
        ///
        /// <para><b>The shout is itself a sound.</b> <c>makeNoise(noiseRun * 1.2)</c> is the first line of
        /// the oracle's <c>budilo</c>, so shouting makes the shouter louder than running вЂ” which is what
        /// lets a player who survives one guard's alarm still be hunted by the room.</para>
        ///
        /// <para><b>Cost, and why it is acceptable here.</b> This is event-driven вЂ” on acquiring a target
        /// and on dying вЂ” not per tick, and it reuses the same <c>FindObjectsByType</c> the per-tick
        /// candidate refresh already performs. A faction registry would be cheaper and is the right
        /// follow-up; inventing one here would be a bigger change than the feature.</para>
        /// </summary>
        /// <param name="radius">
        /// AS3 <c>param1</c> вЂ” 500 by default (<c>:126071</c>), or <c>noiseDie = 800</c> on death
        /// (<c>:29075</c>, <c>:29836</c>).
        /// </param>
        protected virtual void Budilo(float radius = NoiseMath.DefaultAlarmRadius)
        {
            if (_controller == null || radius <= 0f)
            {
                return;
            }

            // AS3's first line: `this.makeNoise(this.noiseRun * 1.2);`
            _controller.MakeNoise(
                Mathf.RoundToInt(_controller.NoiseRun * AlarmNoiseMultiplier), isEvent: true);

            FactionType faction = _controller.Faction;
            Vector2 selfPx = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel;

            IReadOnlyList<EnemyBrain> brains = LiveBrains();
            for (int i = 0; i < brains.Count; i++)
            {
                EnemyBrain neighbour = brains[i];
                if (neighbour == null || neighbour == this || neighbour._controller == null)
                {
                    continue;
                }

                if (!neighbour._controller.IsAlive || neighbour._controller.Faction != faction)
                {
                    continue;
                }

                // AS3 `Unit.as:4279` вЂ” `!_loc2_.unres`. A named set-piece placement is deaf to its
                // allies' shout on purpose: the `rubanok` slaver and the `room_5_0` sniper raider are
                // holding still for their own fight, and clearing the room around them must not start
                // it. See UnitController.IsUnresponsiveToShouts for the data and the other readers.
                if (neighbour._controller.IsUnresponsiveToShouts)
                {
                    continue;
                }

                Vector2 otherPx =
                    (Vector2)neighbour._controller.transform.position * TileQueryConstants.UnitToPixel;
                float distSq = (otherPx - selfPx).sqrMagnitude;

                if (!NoiseMath.AlarmReaches(
                        distSq,
                        radius,
                        neighbour._controller.Ear,
                        // NOT the neighbour's `EarMultiplier`, and that is deliberate: `Unit.budilo`'s
                        // gate is `distВІ < radiusВІ Г— _loc2_.earВІ` (`:126090`) with **no `earMult` term at
                        // all**. The location-level `Location.budilo` is the variant that folds `earMult`
                        // in (`:36411`) вЂ” and it is a different function with different gates (no faction
                        // test), which this port does not implement. Passing the field here would apply a
                        // difficulty modifier twice over once the halving is ever wired, and today it
                        // would be a no-op that reads like fidelity.
                        NoiseMath.DefaultEarMultiplier,
                        neighbour._controller.IsMechanical))
                {
                    continue;
                }

                NoiseMath.NoiseOffset jitter = NoiseMath.RandomisedOffset(
                    NoiseMath.UnitAlarmSpreadPixels,
                    UnityEngine.Random.value,
                    UnityEngine.Random.value);

                // `_loc2_.alarma(X + (Math.random()-0.5)*250, Y + (Math.random()-0.5)*250)` (:4292) вЂ”
                // **the receiver's own virtual `alarma`, not a direct sensor write.** That dispatch is
                // the whole mechanism: `UnitRaider.alarma` (:486-501) arms `aiSpok = maxSpok + 10`,
                // promotes `aiState` to 3, staggers the body (`shok`) and stamps
                // `areaTestTip = "raider"`; a zombie or an alicorn gets its own override. Calling
                // `RaiseAlarm` here, as this used to, flattened all of that into a 90-tick search and
                // left every shouted raider in Patrol вЂ” the "allies of an alerted guard ignore it"
                // report. See ArmedShooterBrain.Alarma for the raider body and for why it does not
                // chain back into this method.
                neighbour.Alarma(selfPx.x + jitter.X, selfPx.y + jitter.Y);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.budilo()</c>'s <c>this.noiseRun * 1.2</c> вЂ” a shout is 20 % louder than a sprint,
        /// so the alarm propagates as sound as well as by the loop above.
        /// </summary>
        protected const float AlarmNoiseMultiplier = 1.2f;

        /// <summary>AS3 Unit.alarma() entry point for external noise or sight alarm.</summary>
        public virtual void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
            Vector2 src = (sourceX >= 0 && sourceY >= 0)
                ? new Vector2(sourceX, sourceY)
                : (Vector2)transform.position * 100f;
            OnDamaged(0f, src);
        }

        /// <summary>
        /// Hand this brain an objective it did not see for itself вЂ” AS3 <c>Unit.setCel(celUnit)</c>
        /// (<c>Unit.as:4703-4735</c>), reached from <c>UnitAlicorn.telepat()</c> (<c>:403-413</c>).
        ///
        /// <para><b>Why a public seam and not a field write.</b> <c>TargetUnit</c> is the one piece of
        /// state <c>EnemySensors.Evaluate</c> owns, and the docs on <see cref="EnemyBlackboard"/> are
        /// explicit that a second writer is how "the target flickers" bugs happen. A named method keeps
        /// the invariant visible: <b>the position and the unit are written together</b>, because a
        /// <c>TargetUnit</c> with no position sends <c>TickAlert</c> walking to whatever the last
        /// sighting was, and a position with no unit leaves a chase with nothing to shoot.</para>
        ///
        /// <para><b>What it deliberately does not touch.</b> <c>AlertTimerTicks</c> вЂ” the awareness
        /// budget вЂ” and the current state. AS3's <c>setCel</c> assigns only <c>celUnit</c>/<c>celX</c>/
        /// <c>celDY</c>; a shared target is an <i>objective</i>, not a promotion, and a receiver that
        /// cannot see the target still has to reach it under its own budget.</para>
        ///
        /// <para><b>The receiver may lose it on the next sensor pass.</b> <c>TargetUnit</c> is cleared
        /// whenever nothing is visible, so what survives a hand-off is the position. That is a known
        /// divergence from the oracle's <c>celUnit</c>, which survives a failed <c>findCel</c> вЂ” recorded
        /// on <c>AlicornBrain.Telepat</c>.</para>
        /// </summary>
        /// <param name="target">The unit to pursue. A null target is ignored rather than clearing.</param>
        /// <param name="lastKnownPositionPixels">The target's position, in world pixels.</param>
        public void ShareTarget(UnitController target, Vector2 lastKnownPositionPixels)
        {
            if (target == null) return;

            _blackboard.TargetUnit = target;
            _blackboard.LastKnownTargetPosition = lastKnownPositionPixels;
            _blackboard.HasLastKnownTargetPosition = true;
        }

        /// <summary>
        /// A look at the incoming <b>shot</b> before it is applied вЂ” AS3's third parameter to
        /// <c>Unit.damage(param1, param2, param3)</c>, which <see cref="OnDamaged"/> cannot carry.
        ///
        /// <para><b>The default is "let it land".</b> Nothing in the base brain has ever inspected a
        /// shot, and every family that does not override this keeps exactly the behaviour it had before
        /// the seam existed.</para>
        ///
        /// <para><b>Reached through <c>EnemyController</c>, not through the brain directly</b> вЂ” the
        /// resolver asks the <i>target</i> (<see cref="PFE.Systems.Combat.IDamageContextSink"/>), and the
        /// target is the controller. See <c>DamageSystem.Apply</c> for where in the pipeline it lands and
        /// why that is the oracle's position.</para>
        /// </summary>
        /// <returns><c>true</c> to refuse the hit entirely (AS3's <c>return 0</c>).</returns>
        public virtual bool OnDamageContext(in PFE.Systems.Weapons.DamageContext context) => false;

        /// <summary>
        /// A chance to <b>deflect an incoming shot before it is reported</b> вЂ” AS3
        /// <c>UnitDron.udarBullet()</c>'s override, which returns <c>-1</c> for a <c>dron3</c>
        /// (<c>fe/unit/UnitDron.as:319-354</c>) so the round is neither consumed nor rolled against
        /// avoidance. See <see cref="PFE.Systems.Combat.IProjectileDeflector"/> for why this is a
        /// separate ask from <see cref="OnDamageContext"/>.
        ///
        /// <para><b>The default is "let it hit".</b> Only the Enclave drone overrides it.</para>
        /// </summary>
        /// <returns><c>true</c> when the shot was deflected; the caller then skips damage and lets the round fly on.</returns>
        public virtual bool TryDeflectProjectile(in PFE.Systems.Weapons.DamageContext context,
                                                 Vector2 projectileVelocityUnitsPerSecond) => false;

        /// <summary>
        /// AS3 <c>Unit.udarBullet()</c> (<c>Unit.as:4092-4095</c>):
        /// <c>if (param1.owner &amp;&amp; param1.owner.fraction != 0) this.priorUnit = param1.owner;</c>.
        /// Records a live, non-neutral attacker of a different faction so this unit can retaliate
        /// even when <see cref="ScansAllRoomUnits"/> is <c>false</c>.
        /// </summary>
        public void RecordDamageAttacker(in PFE.Systems.Weapons.DamageContext context)
        {
            if (_controller == null || !_controller.IsAlive) return;
            if (context.OwnerFaction == FactionType.Neutral || !context.OwnerId.IsValid) return;

            UnitViewRegistry registry = _controller.ViewRegistry;
            if (registry == null) return;

            UnitController attacker = registry.FindByEntityId(context.OwnerId);
            if (attacker == null || ReferenceEquals(attacker, _controller) || !attacker.IsAlive) return;
            if (!FactionPermitsTargeting(attacker.Faction, _controller.Faction)) return;

            _retaliationTarget = attacker;
        }

        /// <summary>
        /// How hard an incoming shot lands, as a multiplier вЂ” AS3's per-unit
        /// <c>damage()</c> overrides that scale <c>param1</c> rather than refusing it
        /// (<c>UnitZebra.damage():114-120</c> is the only one in the oracle).
        ///
        /// <para><b>The default is 1, and it has to be.</b> Every family that does not override this
        /// keeps exactly the damage it had before the seam existed, and a target with no override
        /// cannot silently start taking less. A multiplier that defaults to anything else is a
        /// balance change nobody asked for.</para>
        ///
        /// <para><b>Asked through <c>EnemyController</c></b>, for the same reason
        /// <see cref="OnDamageContext"/> is: the resolver holds an <c>IDamageable</c> and nothing
        /// else. See <see cref="PFE.Systems.Combat.IIncomingDamageScaler"/> for why this is a second
        /// interface and <c>DamageSystem.Apply</c> for why it sits before the vulnerability term.</para>
        /// </summary>
        public virtual float IncomingDamageScale(in PFE.Systems.Weapons.DamageContext context) => 1f;

        /// <summary>
        /// AS3 <c>Unit.oduplenie</c> (<c>Unit.as:400</c>) as this brain's authoritative copy вЂ” the spawn
        /// grace that keeps <c>findCel()</c> answering <c>false</c> until it drains
        /// (<c>:4648-4651</c>).
        ///
        /// <para><b>Kept on the blackboard, exposed here.</b> The counter is per-unit state like every
        /// other timer the perception pass owns, so it lives beside <c>AlertTimerTicks</c>; the property
        /// exists because <see cref="Alarma"/>/<see cref="OnDamaged"/> zero it and the fixtures assert
        /// it without knowing the board's layout.</para>
        /// </summary>
        public int AggroGraceTicks
        {
            get => _blackboard != null ? _blackboard.AggroGraceTicks : 0;
            set
            {
                if (_blackboard != null) _blackboard.AggroGraceTicks = value;
            }
        }

        /// <summary>
        /// <c>(this.opt &amp;&amp; this.opt.izvrat &amp;&amp; World.w.pers.socks) || this.noAgro</c>
        /// (<c>Unit.as:3071</c>) вЂ” the two conditions under which the spawn grace <b>does not drain</b>,
        /// i.e. the unit stays blind indefinitely.
        /// </summary>
        /// <remarks>
        /// <para><b>The socks half is a disguise, not a bug.</b> <c>Pers.socks</c> is set by the
        /// <c>socks</c> armour (<c>Pers.as:2073</c>, port <c>CharacterStats.socks</c>), and only the
        /// <c>izvrat</c> families вЂ” raiders, slavers, mercs вЂ” respect it. The localisation says so
        /// outright: "raiders, slavers and mercenaries will not attack you unless you provoke them"
        /// (<c>text_en.xml:1643-1645</c>). <c>noAgro</c> is the single NPC placement
        /// (<c>RoomsComm</c>'s colonel) that is authored never to aggro.</para>
        /// </remarks>
        protected bool AggroGraceHolds
        {
            get
            {
                if (_controller == null) return false;

                UnitDefinition definition = _controller.Definition;
                bool izvrat = definition != null && definition.izvrat;

                bool socks = false;
                if (izvrat)
                {
                    // The player lookup runs only for a row that can use the answer вЂ” eight of the 149
                    // rows author `izvrat`, and asking the scene for a player on every brain tick to
                    // then throw it away is the kind of cost that only shows up in a full room.
                    PFE.Entities.Player.PlayerController player =
                        PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
                    PFE.Systems.RPG.CharacterStats stats = player != null ? player.CharacterStats : null;
                    socks = stats != null && stats.socks;
                }

                return EnemyAwarenessMath.AggroGraceHolds(izvrat, socks, _controller.PlacementNoAgro);
            }
        }

        /// <summary>
        /// Drain the spawn grace by one tick вЂ” AS3 <c>actions()</c>'s
        /// <c>if(this.oduplenie &gt; 0) if(!(вЂ¦)) --this.oduplenie;</c> (<c>Unit.as:3069-3075</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Ticked beside the other timers, not inside the sensor cadence.</b> The oracle's
        /// decrement lives in <c>actions()</c>, which runs every frame regardless of whether
        /// <c>findCel()</c> sampled this one вЂ” the same reason <c>ShockTimerTicks</c> drains outside the
        /// ten-tick gate in <see cref="UpdatePerception"/>.</para>
        /// </remarks>
        void TickAggroGrace()
        {
            if (_blackboard == null || _blackboard.AggroGraceTicks <= 0) return;
            if (AggroGraceHolds) return;

            _blackboard.AggroGraceTicks--;
        }

        public virtual void OnDamaged(float amount, Vector2 damageSourcePx)
        {
            if (_currentState == EnemyAIState.Dead)
            {
                return;
            }

            // AS3 `Unit.alarma()` zeroes `oduplenie` (<c>:4264</c>), and `damage()` reaches it on
            // every hit (<c>:3985-3988</c>). A unit that is shot or shouted at is provoked out of its
            // spawn grace вЂ” which is what stops the socks disguise from surviving a bullet.
            _blackboard.AggroGraceTicks = 0;

            // `alarma()` on taking damage, gated the way `UnitAIRobot.as:134-141` gates it: only a unit
            // that is not already searching or chasing is startled. For a robot this is exact. For the
            // zombie the oracle's set is wider (`aiState <= 1 || aiState == 5`, `UnitZombie.as:334`) and
            // that extra arm is NOT modelled here вЂ” recorded rather than guessed, because the port has no
            // separate "caught mid-hesitation" state to test against.
            _sensors.RaiseAlarm(
                _blackboard,
                damageSourcePx,
                durationTicks: 90,
                caughtUnawares: _currentState == EnemyAIState.Idle
                                || _currentState == EnemyAIState.Patrol);

            if (_currentState == EnemyAIState.Idle || _currentState == EnemyAIState.Patrol)
            {
                SetState(EnemyAIState.Alert);
            }
        }

        /// <summary>
        /// Whether AS3's <c>if(stun) return;</c> lock applies to this brain. Every archetype gates on
        /// <c>_controller.IsStunned</c>; the flyer family overrides it so <c>UnitBloatEmitter</c> вЂ”
        /// which has no stun check in AS3 вЂ” keeps running (<c>UnitBloatEmitter.as:111-146</c>).
        /// </summary>
        protected virtual bool IsStunLocked => _controller != null && _controller.IsStunned;

        public virtual void SimTick(int tickIndex)
        {
            if (_currentState == EnemyAIState.Dead)
            {
                // A corpse still animates. The oracle branches on `sost` <i>first</i>
                // (`UnitZombie.as:234-251`), before it looks at `aiState` or `dx`, and the death
                // sequence is three separate rows вЂ” `die`, then `death` while airborne, then `fall` once
                // the body lands. Returning without a draw freezes the corpse on whatever walking frame
                // it died on, which is the visible half of "the zombie has no animation".
                using (PfeProfiler.Region("brain.corpse",
                           "dead: the draw half only. A corpse still animates and nothing else runs, " +
                           "so this row is what a corpse population costs per tick."))
                {
                    UpdateAnimation();
                }

                return;
            }

            // в”Ђв”Ђ Client mirror: this brain is not the authority for its unit в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // A client spawns the same NPCs the host does (same seed, same deterministic ids) and so
            // gets the same brains. Without this gate each brain runs a second, independent AI from a
            // shared starting point, and every fact the AI writes вЂ” position, target, attack cadence,
            // death вЂ” diverges from the host's within a second. The client's copy is a mirror: its
            // transform, health and pose are written from the snapshot, so the decision half must not
            // run.
            //
            // The shape deliberately matches the `EnemyActivity.IsFrozen` branch below вЂ” the DRAWING
            // half still runs, because the animator's frame cursor is local (the host replicates the
            // state id, not the frame) and a mirror that stopped animating would look like a freeze.
            // UpdatePerception is skipped with the rest of the decision half: a mirrored unit must
            // not acquire a target it can never act on, or its alarm/sharing calls would fire a
            // second time on the client. TickWeapons is skipped too вЂ” the host owns the trigger, and
            // a client that also fired would duplicate every shot.
            //
            // This return is the SECOND line of defence. The first is SetReplicatedMirror, which
            // unregisters the brain from the drive lane, so a subclass that overrides SimTick
            // without calling base never runs at all. A guard that a subclass can bypass by
            // overriding is not a guard; the lane registration is the one that cannot be.
            if (_replicatedMirror)
            {
                using (PfeProfiler.Region("brain.mirror",
                           "client mirror: the decision half is skipped, the draw half still runs. " +
                           "This is what a peer's NPC population costs on the client."))
                {
                    UpdateAnimation();
                }

                return;
            }

            // в”Ђв”Ђ AS3's freeze: World.w.enemyAct <= 0 в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // The gate sits inside `control()`, after the facing/turn bookkeeping and BEFORE the
            // `aiLaz`/`aiJump`/`aiTCh` decrements, `findCel()` and the whole state branch
            // (`UnitRaider.as:680-697`). Three consequences, all of which this branch reproduces:
            //
            //  1. It returns from `control()` only. The unit's per-frame step calls `control()` in the
            //     middle of `forces() вЂ¦ control() вЂ¦ run() вЂ¦ actions() вЂ¦ animate()`
            //     (`Unit.as:1806-1840`), so physics, movement, the weapon mounts and the DRAWING all
            //     keep running. A frozen enemy still falls, still slides on momentum it already had and
            //     still animates вЂ” which is why `UpdateAnimation()` and `TickWeapons()` are called here
            //     rather than skipped with the decision half.
            //  2. It does NOT clear the target. An enemy that had already acquired the player keeps
            //     `celUnit`; it stops acting on it and stops re-checking it. `UpdatePerception` is the
            //     `findCel()` equivalent and is the thing being skipped.
            //  3. The cadence timers stop. `_blackboard.ShockTimerTicks` etc. are decremented inside
            //     `UpdatePerception`, which is skipped вЂ” so un-freezing resumes the tick phase where it
            //     left off rather than restarting it.
            if (EnemyActivity.IsFrozen)
            {
                using (PfeProfiler.Region("brain.frozen",
                           "AS3 World.w.enemyAct <= 0: draw + weapons keep running, the decision half " +
                           "does not. A frozen population should cost only this row."))
                {
                    UpdateAnimation();
                    TickWeapons();
                }

                return;
            }

            // в”Ђв”Ђ AS3's stun lock: `if(stun) { aiState = 0; aiTCh = 3; walk = 0; }` в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Every archetype's `control()` opens with this block (`UnitAnt.as:227`,
            // `UnitAIRobot.as:161`, `UnitBat.as:126`, вЂ¦), and it is the <i>only</i> consumer of
            // `Unit.stun` besides the spark emitter. Three consequences, all of them the oracle's:
            //
            //  1. It returns from `control()` only. Physics, gravity, the draw and the corpse/effect
            //     blocks keep running, so a stunned unit still falls, still slides to a stop and still
            //     animates. `SetState(Idle)` is the port's `aiState = 0` and it zeroes the walk for the
            //     same reason (`StopMovement`), which is AS3's `walk = 0`.
            //  2. `TickWeapons` is NOT called. AS3's lock sits above the whole state branch, so the
            //     firing arm inside it never runs вЂ” a stunned enemy holds its fire. The frozen branch
            //     above does call it, and the difference is deliberate: a freeze is the world pausing
            //     the AI, a stun is the unit being unable to act.
            //  3. The stun counter itself is not touched here. It belongs to the unit's own step
            //     (`UnitController.TickStatus`), which runs on the physics driver, so the lock lifts on
            //     the frame the counter reaches zero whether or not this brain ticked.
            //
            // One copy, not fifteen: AS3 duplicates the block because it has no shared `control()`
            // hook, and every archetype brain in the port reaches this method through `base.SimTick`.
            //
            // No profiler scope: the region table partitions the brain lane by *decision* work, and a
            // stunned brain is the absence of a decision rather than a new kind of it. A new id here
            // would also widen the eight-region table every perf baseline is keyed on.
            if (IsStunLocked)
            {
                SetState(EnemyAIState.Idle);
                UpdateAnimation();
                return;
            }

            // The perception half, hoisted out so a subclass that replaces the state machine can still
            // acquire a target. See UpdatePerception вЂ” the `brain.perception` scope lives inside it,
            // so this call is attributed whether it comes from here or from an override.
            UpdatePerception(tickIndex);

            // Execute state tick
            using (PfeProfiler.Region("brain.state",
                       "the per-archetype state tick: one virtual call per brain. Everything the AI " +
                       "decides this tick is inside this row, including every subclass override."))
            {
                switch (_currentState)
                {
                    case EnemyAIState.Idle:
                        TickIdle(tickIndex);
                        break;

                    case EnemyAIState.Patrol:
                        TickPatrol(tickIndex);
                        break;

                    case EnemyAIState.Alert:
                        TickAlert(tickIndex);
                        break;

                    case EnemyAIState.CombatChase:
                        TickCombatChase(tickIndex);
                        break;

                    case EnemyAIState.Attack:
                        TickAttack(tickIndex);
                        break;

                    case EnemyAIState.Buried:
                        TickBuried(tickIndex);
                        break;

                    case EnemyAIState.Digging:
                        TickDigging(tickIndex);
                        break;

                    case EnemyAIState.PrepareSuper:
                        TickPrepareSuper(tickIndex);
                        break;

                    case EnemyAIState.SuperAttack:
                        TickSuperAttack(tickIndex);
                        break;
                }
            }

            // The port-only `Attack` state's one and only entry point.
            //
            // It lives HERE rather than inside `TickCombatChase` because every archetype and every boss
            // overrides `TickCombatChase` WITHOUT calling `base`. The base's `if (StopsToAttack)` arm
            // therefore never ran for any brain in the game, and since `SetState(EnemyAIState.Attack)`
            // appears nowhere else, the whole `Attack` state was unreachable вЂ” while
            // `EnemyFamiliesAndBossesTests.StopsToAttack_FollowsArchetypeRules` passed, because it
            // asserts the property's VALUE and not that anything reads it. A property no code path reads
            // is dead code whatever it returns.
            using (PfeProfiler.Region("brain.postState",
                       "attack-state entry + door push. Two probes that were always here; one row so " +
                       "the accounting closes without two near-zero lines."))
            {
                TryEnterAttackState();

                // A body pressed against a door pushes it open вЂ” AS3's `pumpObj` (`Unit.as:2129`, consumed
                // at `UnitRaider.as:1378-1387` / `UnitAIRobot.as:452-461`). After the state tick, because
                // the facing it probes with is the one the tick just set.
                TryPushDoorOpen();
            }

            // ...and draw, which the oracle also does last. `UnitZombie.animate()` runs after
            // `control()` in the same frame, and the state it picks is a function of the decision
            // `control()` just made вЂ” including the speed this tick commanded.
            //
            // No scope here: `brain.animate` lives inside UpdateAnimation, so the eight brains that
            // override SimTick and call it directly are attributed too, and wrapping both ends would
            // count the work twice.
            UpdateAnimation();

            // Advance the unit's weapons, so a mount that was told to fire this tick actually produces
            // a projectile. Last in the tick on purpose: the state tick above is what sets the facing
            // and the aim point, and the weapon has to consume this tick's values rather than the
            // previous tick's. Scope inside TickWeapons, for the same reason as the draw half.
            TickWeapons();
        }

        /// <summary>
        /// The perception half of the tick вЂ” timers, the grounded mirror, candidate targets and the
        /// sensory evaluation that writes <see cref="EnemyBlackboard.TargetUnit"/>.
        ///
        /// <para><b>Why this is its own virtual and not inlined.</b> <c>EnemySensors.Evaluate</c> is the
        /// ONLY writer of <c>TargetUnit</c> anywhere in the project, and <c>EnemyBrain.SimTick</c> was
        /// its only caller. A subclass that overrides <c>SimTick</c> without calling <c>base</c> вЂ”
        /// which is what every brain in the game does, because the base is a state machine it replaces
        /// вЂ” therefore dropped the whole perception step on the floor. That is exactly what
        /// <see cref="TrapBrain"/> did: every trap-family unit was permanently blind, and every
        /// `if (_blackboard.TargetUnit == null) return;</c> guard in it was unconditionally true. The
        /// symptom was "turrets never target the player and never attack", reported per unit and
        /// actually per family.</para>
        ///
        /// <para>The oracle has no such fork. `UnitTurret.control()` runs the shared
        /// <c>findCel()</c> on the same tick as its own branch (`UnitTurret.as:648</c>), and the trap
        /// subclasses are ordinary <c>Unit</c>s that override <c>control()</c> and call
        /// <c>super.control()</c> first.</para>
        /// </summary>
        protected virtual void UpdatePerception(int tickIndex)
        {
            // The region lives HERE, not at the call site in SimTick, because eight brains override
            // SimTick without calling base (TrapBrain, UnitNpcBrain, the five bosses) and call this
            // method directly. Wrapping only the base path left their perception вЂ” the most expensive
            // half, 42.5% of the lane вЂ” inside `units.brainDrive` self time, where it read as "the
            // loop". One scope in the virtual is attributed for every caller and cannot double-open.
            using (PfeProfiler.Region("brain.perception",
                       "timers, the grounded mirror, candidate targets and EnemySensors.Evaluate. The " +
                       "prime suspect: it walks the unit population once per brain per tick."))
            {
                // Decrement timers
                if (_blackboard.ShockTimerTicks > 0) _blackboard.ShockTimerTicks--;
                if (_blackboard.AttackCooldownTicks > 0) _blackboard.AttackCooldownTicks--;
                if (_blackboard.AlertTimerTicks > 0) _blackboard.AlertTimerTicks--;

                // `oduplenie`'s decrement (`Unit.as:3069-3075`) вЂ” see TickAggroGrace.
                TickAggroGrace();

                // Mirror the unit's `stay` onto the blackboard, which is where the F3 panel reads it from.
                //
                // It has to be written rather than read on demand: `EnemyBlackboard.IsGrounded` was a
                // declared field with a `true` initialiser that NOTHING ever assigned, so the panel's
                // `grounded=` readout was the constant `True` for every enemy in every state вЂ” a diagnostic
                // that agreed with a broken build and would have agreed with a fixed one. The value is
                // `UnitController.IsGrounded`, which is the same flag the archetypes branch on
                // (`ResolveAnimState`, `HandleLedgeAhead`, `UpdateJump`), so the panel cannot disagree with
                // the code it is describing.
                if (_controller != null)
                {
                    _blackboard.IsGrounded = _controller.IsGrounded;
                }

                UpdateSenses(tickIndex);
            }
        }

        /// <summary>
        /// The expensive half of <see cref="UpdatePerception"/> вЂ” rebuild the candidate list, run the
        /// sensors, raise the sighting alarm. Split out so an archetype can throttle it to the oracle's
        /// own cadence <i>without</i> also freezing the timer countdowns and the grounded mirror above it.
        ///
        /// <para><b>Why a separate call rather than a guard inside <see cref="UpdatePerception"/>.</b>
        /// `ShockTimerTicks`, `AttackCooldownTicks` and `AlertTimerTicks` are decremented once per tick in
        /// AS3 whether or not `findCel()` ran that tick вЂ” a stunned unit's timers keep draining. A
        /// subclass that wrapped the whole method in a cadence gate would stop those clocks for nine
        /// ticks in ten, and the only symptom would be "a stun lasts ten times longer". Nothing else in
        /// the code would notice, so the seam has to be here rather than at the caller.</para>
        ///
        /// <para><b>Throttling this freezes the target fields, and that is faithful.</b>
        /// <see cref="EnemyBlackboard.TargetDistance"/>, <c>TargetDeltaX/Y</c> and
        /// <see cref="EnemyBlackboard.HasLineOfSight"/> are written only from
        /// <see cref="EnemySensors.Evaluate"/>, which is what AS3 does too: `celX`/`celDX` are assigned
        /// only inside `setCel()` (`Unit.as:4703-4734`), so the oracle's own turret aims at a target
        /// sampled at its `findCel` cadence, not every tick.</para>
        /// </summary>
        protected virtual void UpdateSenses(int tickIndex)
        {
            // в”Ђв”Ђ The cadence gate. One tick in ten, staggered per brain. в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // This is where `brain.perception` (722 ms, 42.5 % of the whole brain lane on
            // 2026-12-06) actually comes from: the candidate sweep walks every live unit in the room
            // and reads several world slots off each one, and it ran 30 times a second for every
            // brain. The oracle runs `findCel()` at `aiTCh % 10 == 1` вЂ” 3 Hz, per unit вЂ” so
            // throttling is both the cheaper answer and the closer one: suspicion used to accumulate
            // ten times faster here than in AS3, which is why a player standing in the open was
            // spotted almost instantly.
            //
            // Timers and the grounded mirror are NOT inside this gate вЂ” they live in
            // `UpdatePerception` above it, because a stunned unit's clocks keep draining in the
            // oracle whether or not it looked that tick.
            if (!_sensors.ShouldSampleOn(tickIndex))
            {
                return;
            }

            // в”Ђв”Ђ `if(this.oduplenie > 0) return false;` (`Unit.as:4648-4651`) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // The spawn grace short-circuits the whole of `findCel()`, and `findCel` is where AS3 does
            // its candidate scan, its sight and hearing, and the suspicion it feeds the player's meter.
            // Skipping `Evaluate` is therefore the faithful reading, not an approximation: a unit inside
            // its grace has no target, hears nothing and reports nothing. Retaliation is untouched вЂ”
            // `_retaliationTarget` is written by damage, which zeroes the grace in `OnDamaged`.
            if (_blackboard.AggroGraceTicks > 0)
            {
                return;
            }

            // Update candidate targets (find living players)
            RefreshTargetCandidates(tickIndex);

            // The occlusion walk's own origin, which the oracle keeps separate from the eye that the
            // range is measured from. Handed over with the rest of the call state rather than derived
            // inside the sensors, because only this side knows the body it belongs to.
            Vector2 rayOriginPx = GetSightRayOriginPixels();

            // Evaluate sensory perception
            Vector2 eyePosPx = GetEyePositionPixels();
            _sensors.Evaluate(_blackboard, eyePosPx, _blackboard.FacingDirection, _tileQuery, _targetCandidates, tickIndex, rayOriginPx);

            // в”Ђв”Ђ The authored unit alarm script, started once on the first committed sighting в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // AS3 `UnitRaider.as:800-807` inside `findCel()`:
            //   if(celUnit) { вЂ¦ if(this.scrAlarmOn && Boolean(scrAlarm)) {
            //       scrAlarm.start(); this.scrAlarmOn = false; return; } }
            //
            // `scrAlarm` is built from the placement at spawn (`Unit.as:1566-1586` вЂ” an
            // `<scr eve="alarm">` child or the `alarm="вЂ¦"` attribute), and only three shipped
            // placements author one: `<obj id="ranger" alarm="rangerStory3">` in `RoomsMbase`, and an
            // `<scr eve="alarm">` on the raider in `Rooms`' room_3_1 and the slaver in `RoomsSerial`'
            // room_6_0. The script runs through the room's ScriptRunner
            // (`AreaTriggerSystem.OnUnitAlarm`), once, latched by `_scrAlarmOn`.
            //
            // A room alarm is NOT this: `scrAlarm` is null unless the placement authors it, and a room
            // alarm only fires from an alarm panel or a script's `<s act="alarm"/>`. Routing a unit
            // alarm script through `SecurityRuntime.NotifySighting` was the misroute that woke every
            // would-be guard with an armed panel instead of running the authored scene.
            TryStartAuthoredAlarmScript();
        }

        /// <summary>
        /// Advance this unit's weapon mounts by one simulation step, so a mount told to fire this tick
        /// actually produces a projectile.
        ///
        /// <para>Split out of <see cref="SimTick"/> for the same reason as
        /// <see cref="UpdatePerception"/>: a brain that replaces the tick has to be able to run the
        /// weapon half without inheriting the state machine. See
        /// <see cref="EnemyController.TickWeaponMounts"/> for why this is driven from the brain rather
        /// than from <c>UnitController.StepUnit</c> (the live settings run every unit on the hand-rolled
        /// motor, whose step bypasses <c>StepUnit</c> entirely).</para>
        ///
        /// <para><c>_simLoop</c> is the legacy-path guard: a bare test spawn with no clock has no
        /// <c>SimDt</c> to advance by, and its mounts stay frozen rather than stepping by 0.</para>
        /// </summary>
        protected virtual void TickWeapons()
        {
            // Region in the virtual, not at the call site: eight brains call this directly from
            // their own SimTick override. See UpdatePerception for the same reasoning.
            using (PfeProfiler.Region("brain.weapons",
                       "TickWeapons: advances every mount the brain owns. A no-op for an unarmed unit, " +
                       "so a large row means the armed population is doing real work."))
            {
                // `_controller` is typed `UnitController` here (it is the base the brain drives), so the
                // weapon half needs the enemy cast; a brain on a non-enemy controller has no mounts.
                if (_controller is EnemyController enemy && _simLoop != null)
                {
                    enemy.TickWeaponMounts(_simLoop.Clock.SimDt);
                }
            }
        }

        /// <summary>
        /// The AS3 <c>animState</c> id this unit should be drawing, or <c>null</c> for "no opinion".
        ///
        /// <para><b>The base returns <c>null</c> on purpose, and that is not a stub.</b> In the oracle
        /// <c>Unit.animate()</c> is <i>empty</i> (<c>Unit.as:2936-2938</c>) and every concrete unit
        /// overrides it with its own state selection вЂ” 40 files, one implementation each, and they do not
        /// agree with one another. There is no shared shape to hoist, so inventing a generic
        /// walk/trot/run mapping here would be porting behaviour the oracle does not have, and it would
        /// be indistinguishable from a real port. Each archetype opts in by overriding this and citing
        /// the <c>animate()</c> it ported.</para>
        /// </summary>
        protected virtual string ResolveAnimState()
        {
            return null;
        }

        public string CurrentResolvedAnimState => ResolveAnimState();

        /// <summary>
        /// True when the animator is <b>already</b> showing <paramref name="as3Id"/> вЂ” the port of AS3's
        /// <c>animState != "death"</c> test, which the death arms of <c>UnitAnt.as:132</c>,
        /// <c>UnitMonstrik.as:104</c> and <c>UnitRaider.as:406-416</c> all use to decide between
        /// <c>die</c> and <c>death</c>.
        ///
        /// <para><b>It has to ask the animator, not a brain field.</b> AS3's <c>animState</c> is the
        /// <i>last id the animator was given</i> вЂ” it is written by the assignment the test reads, and it
        /// survives across frames. A brain field would be a second copy of that value and the two would
        /// drift the first time a state was set from anywhere else. <see cref="UnitAnimator.StateName"/>
        /// is the same string AS3's <c>animState</c> holds, and it is already what
        /// <see cref="AlicornBrain"/> reads for the same purpose.</para>
        ///
        /// <para>Returns <c>false</c> when there is no animator, which matches AS3: a unit with no
        /// <c>anims</c> entry cannot be showing anything, so the <c>!= "death"</c> test is true and the
        /// <c>die</c> arm is taken.</para>
        /// </summary>
        protected bool ShowingAnimState(string as3Id)
        {
            return _animator != null && string.Equals(_animator.StateName, as3Id, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when this unit's oracle <c>animate()</c> has a reachable death arm вЂ” AS3's
        /// <c>trup &amp;&amp; (sost == 2 || sost == 3)</c> (<c>UnitAnt.as:130</c>,
        /// <c>UnitMonstrik.as:102</c>, <c>UnitRaider.as:402</c>).
        ///
        /// <para><b><c>trup</c> is Russian for "corpse", and <c>trup='0'</c> makes the whole arm
        /// unreachable.</b> The three units that author it вЂ” <c>rat</c>, <c>tarakan</c> and <c>ant</c> вЂ”
        /// also author <b>no</b> <c>die</c> and no <c>death</c> row, which is the corroboration that the
        /// flag and the data agree: if the arm were reachable, AS3's
        /// <c>anims[animState].restart()</c> would be a TypeError on an unregistered id. So a dead rat
        /// does not play a death animation and never could вЂ” it keeps playing its live state, which is
        /// what "the corpse stops moving" looks like in this game.</para>
        ///
        /// <para>Defaulting to <c>true</c> when the definition is missing is AS3's own field default
        /// (<c>Unit.as:422 public var trup:Boolean = true</c>), so an unbound brain behaves like the
        /// majority of units rather than like the three exceptions.</para>
        /// </summary>
        protected bool HasReachableDeathAnimation
        {
            get
            {
                // `trup` after BOTH writers вЂ” the row's flag and a runtime clear. `Location.waveSpawn`
                // sets `trup = false` on every wave body (`Location.as:3019`), so reading the definition
                // alone made a wave's raider play a death animation for a body that never exists.
                return _controller == null || _controller.LeavesCorpse;
            }
        }

        /// <summary>
        /// Pose a state that is driven from outside rather than by stepping вЂ” AS3's
        /// <c>BlitAnim.setStab</c> call sites. No-op by default: only the rows declared
        /// <c>stab='1'</c> need it, and in <c>AllData.as</c> every one of those is a <c>jump</c>.
        ///
        /// <para><b>Called <i>before</i> <see cref="UnitAnimator.SetState"/>, and that order is the
        /// oracle's.</b> <c>UnitZombie.animate()</c> poses at <c>:308</c> and restarts at <c>:318</c>, and
        /// <c>restart()</c> overwrites the cursor вЂ” so the pose is discarded on the frame the state
        /// <i>changes</i> and cell 0 is drawn instead. Swapping the two calls here would draw the
        /// velocity-derived cell on the change frame, which is the launch cell's job. See
        /// <see cref="UnitAnimator.SetStab"/>.</para>
        /// </summary>
        /// <param name="state">The id <see cref="ResolveAnimState"/> has just chosen, so an override can
        /// decide whether it is a row it knows how to pose without asking the animator what it is
        /// showing.</param>
        protected virtual void PoseAnimationState(string state)
        {
        }

        /// <summary>
        /// Push <see cref="ResolveAnimState"/>'s answer into the animator. Re-selecting the state already
        /// showing is a no-op inside <see cref="UnitAnimator.SetState"/>, which is what lets an AI assert
        /// its state every tick without rewinding the animation.
        /// </summary>
        protected virtual void UpdateAnimation()
        {
            // Region in the virtual, not at the call site. Every branch that draws вЂ” corpse, mirror,
            // frozen, the live tail, and eight overrides that never call base вЂ” funnels through this
            // method, so one scope here attributes all of them and none of them can double-open.
            using (PfeProfiler.Region("brain.animate",
                       "ResolveAnimState + the animator's SetState. Runs on every branch, including a " +
                       "corpse and a client mirror, so it is the floor cost of a brain population."))
            {
                if (_animator == null)
                {
                    return;
                }

                string state = ResolveAnimState();
                if (!string.IsNullOrEmpty(state))
                {
                    // Pose first: the oracle poses a `stab` row at :308 and restarts the state at :318, and
                    // the restart wins on a change. See PoseAnimationState.
                    PoseAnimationState(state);
                    _animator.SetState(state);
                }
            }
        }

        protected virtual void TickIdle(int tickIndex)
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
            {
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            if (--_blackboard.StateTimerTicks <= 0)
            {
                // <b>The oracle's idle does NOT flip the facing, and flipping here was a bug.</b>
                // `aiState == 0` (`UnitRaider.as:1046-1075`) only reacts to a lip (`shX1/shX2`), jumps
                // in water and emits its idle replic; the direction change lives in the *patrol* arm
                // (`:1156-1164`, `aiNapr = tstor = turnX`). The port reversed the facing on the idle
                // timer instead, which is why a standing enemy visibly ping-ponged every three seconds
                // with nothing to react to. Turning is now the patrol's job вЂ” see HandleLedgeAhead.
                SetState(EnemyAIState.Patrol);
            }
        }

        protected virtual void TickPatrol(int tickIndex)
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
            {
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            // The oracle's order: the edge reaction is decided before the move, so a turn it performs is
            // the direction this tick's move follows (UnitZombie.as:789-835, then the speed write).
            HandleLedgeAhead(tickIndex);

            MoveHorizontal(_blackboard.FacingDirection * _patrolSpeed);

            // <b>The cycle DOES re-roll the state, and dropping this was an over-correction.</b> AS3
            // re-derives `aiState` once per `aiTCh` cycle while calm:
            // `if(stroll) aiState = Math.floor(Math.random()*2); else aiState = 0;`
            // (`UnitRaider.as:723-738`), so patrol returning to idle on the cycle is the oracle's
            // behaviour and `ArmedShooterBrain.TickPatrol` does the same thing. What is NOT the
            // oracle is re-rolling the *direction*: the facing only ever changes at a lip or a wall,
            // which is what HandleLedgeAhead above now does.
            if (--_blackboard.StateTimerTicks <= 0)
            {
                SetState(EnemyAIState.Idle);
            }
        }

        protected virtual void TickAlert(int tickIndex)
        {
            // `!ChaseBudgetExhausted` is part of the promotion, and leaving it out is an infinite loop
            // rather than a nuance.
            //
            // `EnemySensors.Evaluate` can leave a STALE `TargetUnit` while `HasLineOfSight` is true: the
            // "seen but the observation meter has not filled" branch (`EnemySensors.cs:758-772`) sets
            // `HasLineOfSight = true` and does NOT clear `TargetUnit` and does NOT re-commit, so the
            // awareness budget keeps draining. Once it is below `ChaseThresholdTicks`, this method
            // promoted to `CombatChase` on `T && L` alone, and `TickCombatChase` immediately bailed on
            // `ChaseBudgetExhausted` back to `Alert` вЂ” every tick, forever. The F3 label showed
            // `T L вЂ¦ Alert`, `shok` was re-armed on every promotion, and the unit never reached
            // `ExecuteAttackAction`. Reported as "bot has weapon now but it's not using it, it's just
            // alert".
            //
            // It is also the faithful gate: the oracle enters `aiState == 3` only from
            // `aiSpok >= maxSpok`, and a sound-only commit deliberately sits one short
            // (`EnemyAwarenessMath.SoundOnlyAwarenessTicks` = 290 vs a 300 threshold) so that hearing
            // something can never promote a unit into the chase. Without this test that documented
            // invariant is defeated by this line.
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight && !ChaseBudgetExhausted)
            {
                SetState(EnemyAIState.CombatChase);
                return;
            }

            // Move toward the committed sound, or failing that the last place the target was seen.
            //
            // Both branches are gated on their own "has ever been set" flag rather than on the position
            // being non-zero. `LastKnownTargetPosition` is a Vector2 and (0, 0) is a real place вЂ” the
            // corner of the map вЂ” so reading it unconditionally sent a unit that had only ever *heard*
            // something on a long walk to the world origin the moment it arrived and the heard latch was
            // cleared. That path is reachable now and was not before: the latch used to be re-armed
            // every tick while the target was in range, so the fallback was almost never taken.
            Vector2 goalPx;
            bool hasGoal;

            if (_blackboard.HasHeardNoise)
            {
                goalPx = _blackboard.LastHeardNoisePosition;
                hasGoal = true;
            }
            else if (_blackboard.HasLastKnownTargetPosition)
            {
                goalPx = _blackboard.LastKnownTargetPosition;
                hasGoal = true;
            }
            else
            {
                goalPx = Vector2.zero;
                hasGoal = false;
            }

            float currentX = transform.position.x * 100f;
            float diffX = goalPx.x - currentX;

            if (hasGoal && Mathf.Abs(diffX) > 20f)
            {
                int moveDir = diffX > 0 ? 1 : -1;
                _blackboard.FacingDirection = moveDir;
                ApplyFacing(moveDir);

                // UnitZombie.as:890-900 is gated on `aiState == 2 || aiState == 3` вЂ” the alert state as
                // well as the chase вЂ” so this hook belongs here too. See HandleLedgeAhead's remarks for
                // why a handler must not expect a facing flip to survive this branch.
                HandleLedgeAhead(tickIndex);

                MoveHorizontal(moveDir * _alertSpeed);
            }
            else
            {
                _blackboard.HasHeardNoise = false;
                StopMovement();
            }

            if (_blackboard.AlertTimerTicks <= 0 && --_blackboard.StateTimerTicks <= 0)
            {
                SetState(EnemyAIState.Idle);
            }
        }

        /// <summary>
        /// <c>true</c> when the awareness budget has drained past the chase band вЂ” the oracle's
        /// <c>aiSpok &lt; maxSpok</c>. See <see cref="EnemyAwarenessMath"/>.
        ///
        /// <para><b>Why every archetype needs this and not just the base.</b> Every archetype and boss
        /// overrides <see cref="TickCombatChase"/> without calling <c>base</c>, and each one re-stated
        /// the old exit condition вЂ” <c>if (TargetUnit == null) в†’ Alert</c>. Because
        /// <c>EnemySensors.Evaluate</c> nulls <c>TargetUnit</c> on the <i>first</i> obscured tick, that
        /// exit fires immediately and the unit forgets the player the instant line of sight breaks:
        /// the "it loses me too quickly" report. <c>ZombieBrain</c> does not override
        /// <c>TickCombatChase</c>, so it inherited the fixed base version вЂ” which is why the fix
        /// appeared to work for zombies and for nothing else.</para>
        /// </summary>
        protected bool ChaseBudgetExhausted => !EnemyAwarenessMath.IsChasing(_blackboard.AlertTimerTicks);

        /// <summary>
        /// Keep pursuing the last place the target was seen вЂ” AS3's <c>celX</c>/<c>celY</c>, which
        /// survive the sighting that set them.
        ///
        /// <para>Called by an archetype's <see cref="TickCombatChase"/> when
        /// <see cref="ChaseBudgetExhausted"/> is <c>false</c> but <c>TargetUnit</c> is <c>null</c> вЂ”
        /// i.e. the unit is still hunting a target it cannot see. The direction is taken from
        /// <see cref="EnemyBlackboard.LastKnownTargetPosition"/> (the port's <c>celX</c>/<c>celY</c>),
        /// which is why a sighting, not a sighting <i>right now</i>, is what keeps the chase alive.</para>
        ///
        /// <para><b>The <c>HasLastKnownTargetPosition</c> gate is load-bearing.</b>
        /// <c>LastKnownTargetPosition</c> is a <c>Vector2</c> and <c>(0,0)</c> is a real place вЂ” the
        /// corner of the map вЂ” so reading it ungated walks the unit to the world origin. That bug has
        /// already shipped once (see <see cref="TickAlert"/>).</para>
        /// </summary>
        protected virtual void ChaseLastKnownPosition(int tickIndex)
        {
            if (!_blackboard.HasLastKnownTargetPosition)
            {
                StopMovement();
                return;
            }

            float currentX = transform.position.x * 100f;
            float diffX = _blackboard.LastKnownTargetPosition.x - currentX;
            if (Mathf.Abs(diffX) <= 5f)
            {
                StopMovement();
                return;
            }

            int dir = ResolveChaseDirection(diffX, tickIndex);
            _blackboard.FacingDirection = dir;
            ApplyFacing(dir);

            // Same placement as the base chase and TickPatrol: decide the edge reaction before the
            // move, so a turn it performs is the direction this tick's move follows.
            HandleLedgeAhead(tickIndex);

            MoveHorizontal(_blackboard.FacingDirection * _chaseSpeed);
        }

        /// <summary>
        /// The direction to walk this tick, from the signed distance to the goal вЂ” AS3's
        /// <c>aiNapr</c>, which the movement ladder reads instead of recomputing from <c>celDX</c>
        /// every frame.
        ///
        /// <para><b>Why this is a seam and not an inline <c>Mathf.Sign</c>.</b> The base returns the
        /// sign of the distance, which is "walk at the target" and is right for every archetype that
        /// has no direction state of its own. <c>UnitZombie</c> does: its <c>aiNapr</c> is a
        /// <b>latch</b>, re-asserted only at <c>aiTCh % 15 == 1</c> with <c>isrnd(0.8)</c> and
        /// <c>|celDX| &gt; 100</c> (<c>UnitZombie.as:844-857</c>), which is what makes a turn it
        /// commits at a wall survive the next tick instead of being undone by the live delta. See
        /// <see cref="ZombieBrain"/>.</para>
        /// </summary>
        /// <param name="deltaXPx"><c>celDX</c> вЂ” the signed distance from this unit to its goal, in pixels.</param>
        protected virtual int ResolveChaseDirection(float deltaXPx, int tickIndex)
        {
            return deltaXPx >= 0f ? 1 : -1;
        }

        protected virtual void TickCombatChase(int tickIndex)
        {
            // A DEAD target ends the hunt outright вЂ” there is nothing left to search for. This is the
            // only remaining use of `TargetUnit` as an exit condition, and it is deliberately narrower
            // than the old `TargetUnit == null` test. See the awareness note below.
            if (_blackboard.TargetUnit != null && !_blackboard.TargetUnit.IsAlive)
            {
                _blackboard.ClearTarget();
                SetState(EnemyAIState.Alert);
                return;
            }

            // в”Ђв”Ђ The exit is the AWARENESS BUDGET, not the sighting. в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // This was `if (TargetUnit == null) { ClearTarget(); SetState(Alert); }` followed by
            // `if (TimeSinceTargetSpottedTicks > 90) SetState(Alert);` вЂ” and the second line was DEAD
            // CODE, because `EnemySensors.Evaluate` nulls `TargetUnit` on the very first tick the target
            // is not visible. So the first guard always fired first, the 90-tick grace period could
            // never be read, and the unit dropped out of the chase вЂ” and out of its run speed вЂ” on the
            // FIRST obscured tick. That is the report: "it loses me too quickly вЂ¦ and can find me only
            // if I go back into its LOS or make a sound."
            //
            // AS3 does not work that way. `celUnit` does clear the moment the target is not seen
            // (`findCel()`'s trailing `this.celUnit = null`), but the hunt is driven by `aiSpok` and the
            // GOAL by `celX`/`celY` вЂ” which survive, and which `aiSpok` keeps the unit walking toward
            // until the budget drains. So a sighting is not what keeps the chase alive; the budget is.
            //
            // The direction below already reads `LastKnownTargetPosition`, which is the port's
            // `celX`/`celY`, so nothing else has to change for the unit to keep pursuing a target it can
            // no longer see. EnemyAwarenessMath carries the oracle's numbers.
            if (ChaseBudgetExhausted)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            // в”Ђв”Ђ Port-only reaction pause. This is NOT an AS3 `shok` behaviour. в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // This gate was previously commented "Reaction pause (AS3: shok)". That attribution was
            // wrong twice over, and the correction matters because it changes how the value should be
            // read:
            //
            //   * In the oracle `shok` never gates movement. Its only two effects are halving a
            //     zombie's contact damage (`UnitZombie.as:940`) and refusing a raider's attacks
            //     (`UnitRaider.cs:1486`, `:1498`, `:1521` in the port; the oracle's equivalents are the
            //     same three sites) вЂ” both offence, neither locomotion. The damage half is already
            //     modelled (`ZombieBrain.ExecuteAttackAction`, via `StaggerMath.HalvesOutgoingDamage`).
            //   * The pause this code wants is not `shok` at all. It is a port-only "I have just noticed
            //     you" beat, kept because a zombie that starts moving on the exact tick it acquires a
            //     target reads as a teleport rather than as a reaction.
            //
            // It USED to be described here as a stand-in for `aiSpok`, on the grounds that the port did
            // not model `aiSpok`. That is no longer true вЂ” `EnemyAwarenessMath` now carries the ladder,
            // and `TickCombatChase`'s exit condition reads it. So this gate stands on its own as a
            // deliberate port-only delay, and the two must not be conflated: `aiSpok` decides how long a
            // unit KEEPS a target, this decides how long it waits before it starts moving toward one.
            // Widening `shok` to the oracle's 5..19 lengthened this pause from at most 0.23 s to at most
            // 0.63 s as a side effect of a different edit; that is still a real change and it is not
            // justified by the oracle.
            if (_blackboard.ShockTimerTicks > 0)
            {
                StopMovement();
                return;
            }

            float currentX = transform.position.x * 100f;
            float diffX = _blackboard.LastKnownTargetPosition.x - currentX;
            int chaseDir = ResolveChaseDirection(diffX, tickIndex);
            _blackboard.FacingDirection = chaseDir;
            ApplyFacing(chaseDir);

            // AS3 gates the contact attack on `celUnit` вЂ” a unit swings at something it can SEE
            // (`UnitZombie.as:938`, `if(celUnit && celDX < optDistAtt && вЂ¦)`). That gate matters more now
            // that the chase deliberately outlives the sighting: `TargetDeltaX`/`TargetDeltaY` and
            // `TargetDistance` are refreshed only while the target is visible, so without this test the
            // unit would keep swinging at remembered distances for the whole awareness budget вЂ” through
            // walls, at a player it cannot see.
            bool inRange = _blackboard.TargetUnit != null && IsTargetInAttackRange();

            if (inRange && _blackboard.AttackCooldownTicks <= 0)
            {
                // The `Attack` state is a port-only construct: AS3's zombies and raiders have no attack
                // state, only a per-frame contact test. A brain that models one opts into it through
                // StopsToAttack; one that does not still gets ExecuteAttackAction every tick, with the
                // target's own `neujaz` window as the rate limit (AS3 Unit.as:3273/4135).
                if (StopsToAttack)
                {
                    SetState(EnemyAIState.Attack);
                }

                ExecuteAttackAction();
            }

            if (StopsToAttack && inRange)
            {
                StopMovement();
                return;
            }

            // UnitZombie.as:890-900 sits at the end of the chase's movement block, after the speed is
            // decided and before it is applied вЂ” the same place this does.
            HandleLedgeAhead(tickIndex);

            // Facing, not the local `chaseDir`: an edge/wall hook is allowed to commit a turn
            // (AS3's `aiNapr = storona = turnX`), and moving on the value captured before the hook is
            // what made such a turn one tick late вЂ” or, against a live re-derived direction, no turn
            // at all. TickPatrol has always moved on the blackboard for exactly this reason.
            MoveHorizontal(_blackboard.FacingDirection * _chaseSpeed);
        }

        /// <summary>
        /// Whether the target is close enough to swing at, in this archetype's own terms.
        ///
        /// <para><b>The base implementation has no oracle basis and every archetype should override
        /// it.</b> AS3 tests the <i>collision boxes</i>, not a radius вЂ” <c>Unit.attKorp()</c> refuses
        /// unless <c>param1.X1 &lt;= X2 &amp;&amp; param1.X2 &gt;= X1 &amp;&amp; вЂ¦</c>
        /// (<c>Unit.as:3273</c>) вЂ” and each attacker additionally guards the attempt with its own
        /// window (<c>UnitZombie.as:938</c> is <c>|celDX| &lt; 200 &amp;&amp; |celDY| &lt; 80</c>). The
        /// distance heuristic below is a placeholder so that a brain which has not ported its own
        /// <c>control()</c> is not silently melee-less; it is not evidence about any unit.</para>
        /// </summary>
        protected virtual bool IsTargetInAttackRange()
        {
            float absDx = Mathf.Abs(_blackboard.TargetDeltaX);
            float absDy = Mathf.Abs(_blackboard.TargetDeltaY);
            return _blackboard.TargetDistance <= _attackRangePixels
                || (absDx <= _attackRangePixels && absDy <= 50f);
        }

        /// <summary>
        /// Whether this archetype halts to land a hit. <c>true</c> for the generic stop-and-swing shape;
        /// <c>false</c> for AS3's contact attackers, which keep running and damage whatever their box
        /// happens to overlap.
        /// </summary>
        protected virtual bool StopsToAttack => true;
        public bool CanStopToAttack => StopsToAttack;

        /// <summary>
        /// Enter <see cref="EnemyAIState.Attack"/> for a brain that opted in via
        /// <see cref="StopsToAttack"/> and has a target inside its own <see cref="IsTargetInAttackRange"/>.
        ///
        /// <para><b>Called from <see cref="SimTick"/>, after the state tick</b>, so that it applies to
        /// every brain rather than only to one that happens to call <c>base.TickCombatChase</c> вЂ” see the
        /// note at the call site. A brain whose <see cref="StopsToAttack"/> is <c>false</c> (the twelve
        /// AS3 contact attackers, which damage whatever their box overlaps while still running) is
        /// unaffected: the first guard returns immediately.</para>
        ///
        /// <para>The entry is gated on <c>AttackCooldownTicks</c> so the state is a <i>swing marker</i>
        /// rather than a per-tick oscillation. <see cref="SetState"/> arms the cooldown to
        /// <c>_attackCooldownTicks</c> (30 = one second), so a unit in range enters the state about once a
        /// second instead of alternating chase/attack every tick вЂ” which would otherwise halve its
        /// movement, because <see cref="SetState"/>'s <c>Attack</c> arm calls <c>StopMovement()</c>. The
        /// gate cannot suppress a hit: <c>AttackCooldownTicks</c> has no archetype reader (only the F3
        /// overlay and the base <c>TickCombatChase</c>, which no archetype runs), so each archetype still
        /// attacks on its own cadence inside its own chase tick.</para>
        /// </summary>
        void TryEnterAttackState()
        {
            if (_currentState != EnemyAIState.CombatChase) return;
            if (!StopsToAttack) return;
            if (_blackboard.TargetUnit == null) return;
            if (_blackboard.AttackCooldownTicks > 0) return;
            if (!IsTargetInAttackRange()) return;

            SetState(EnemyAIState.Attack);
        }

        protected virtual void TickAttack(int tickIndex)
        {
            SetState(EnemyAIState.CombatChase);
        }

        /// <summary>
        /// The per-tick behaviour of <see cref="EnemyAIState.Buried"/>.
        ///
        /// <para><b>The base does nothing, and that is a decision rather than a stub.</b> "Buried" is not
        /// a generic enemy state: AS3 defines <c>aiState 5</c> only in <c>UnitZombie.control()</c>
        /// (<c>UnitZombie.as:574-606</c>), where the wake conditions are the zombie's own вЂ” the two
        /// floor tiles it was buried under, and the digger tier that decides whether it is allowed to
        /// care. Inventing a generic wake rule here would be porting behaviour the oracle does not have,
        /// and it would be indistinguishable from a real port вЂ” the same argument
        /// <see cref="ResolveAnimState"/> makes.</para>
        ///
        /// <para>A brain that does not override this cannot reach the state either: only
        /// <c>ZombieBrain</c> ever calls <c>SetState(EnemyAIState.Buried)</c>. So the no-op is
        /// unreachable in practice, and if a future archetype does enter it, standing still forever is
        /// the honest failure вЂ” visible, and traceable to the missing override.</para>
        /// </summary>
        protected virtual void TickBuried(int tickIndex)
        {
        }

        /// <summary>
        /// The per-tick behaviour of <see cref="EnemyAIState.Digging"/>. See
        /// <see cref="TickBuried"/> for why the base does nothing.
        ///
        /// <para>Unlike <see cref="TickBuried"/> this one <i>does</i> have a shared half worth not
        /// duplicating вЂ” the timer вЂ” so an archetype that opts in can call
        /// <see cref="AdvanceDigTimer"/> and only supply the exit.</para>
        /// </summary>
        protected virtual void TickDigging(int tickIndex)
        {
        }

        /// <summary>
        /// The per-tick behaviour of <see cref="EnemyAIState.PrepareSuper"/> вЂ” AS3's <c>aiState 4</c>
        /// wind-up (<c>UnitZombie.as:607-615</c>).
        ///
        /// <para><b>The base does nothing, for the same reason <see cref="TickBuried"/> does.</b> The
        /// wind-up's only content is the zombie's own <c>superSila()</c>, and only <c>ZombieBrain</c>
        /// ever enters the state вЂ” so a generic implementation here would be a second, invented rule for
        /// a state no other archetype can reach.</para>
        /// </summary>
        protected virtual void TickPrepareSuper(int tickIndex)
        {
        }

        /// <summary>
        /// The per-tick behaviour of <see cref="EnemyAIState.SuperAttack"/> вЂ” AS3's <c>aiState 7</c>
        /// (<c>UnitZombie.as:616-620</c> and the <c>superSila2()</c> call at <c>:706-709</c>).
        ///
        /// <para><b>The base does nothing</b> вЂ” see <see cref="TickPrepareSuper"/>. Note this is
        /// deliberately <i>not</i> <see cref="TickAttack"/>: that one belongs to the port-only
        /// stop-and-swing state and returns to the chase on its first tick, which would cancel a super
        /// one tick after it started.</para>
        /// </summary>
        protected virtual void TickSuperAttack(int tickIndex)
        {
        }

        /// <summary>
        /// Count the dig down one tick. <c>true</c> once the counter has already reached zero, i.e. the
        /// unit should be standing on this tick вЂ” AS3 <c>UnitZombie.control()</c>'s
        /// <c>else if(aiState == 6)</c> arm (<c>UnitZombie.as:586-594</c>).
        ///
        /// <para><b>The countdown and the exit are two separate ticks in the oracle, not one.</b>
        /// <c>aiTCh</c> is decremented by the leading <c>if(aiTCh &gt; 0)</c> and the <c>aiState == 6</c>
        /// branch is an <c>else if</c> of the same chain, so the tick that takes the counter from 1 to 0
        /// takes the <c>if</c> and never reaches the rise; <c>vykop()</c> happens on the <i>next</i> tick.
        /// Collapsing the two вЂ” <c>--timer &lt;= 0</c> вЂ” makes the dig <b>1 tick short (24 instead of
        /// 25)</b>, which is invisible in play and wrong in a fixture.</para>
        /// </summary>
        protected bool AdvanceDigTimer()
        {
            if (_blackboard.StateTimerTicks > 0)
            {
                _blackboard.StateTimerTicks--;
                return false;
            }

            return true;
        }

        protected abstract void ExecuteAttackAction();

        /// <summary>
        /// Command a horizontal speed, in <b>AS3's units вЂ” pixels per 30 Hz frame</b>.
        ///
        /// <para><b>The two consumers do not share a unit, and this method is where that is reconciled.</b>
        /// <see cref="IMovementMotor.SetDesiredHorizontalSpeed"/> assigns straight into the motor's
        /// <c>dx</c>, which is px/frame (<c>TilePhysicsController.cs:544</c>);
        /// <c>UnitController.SetVelocityX</c> assigns into a Unity-units-per-second field
        /// (<c>UnitController.cs:1130</c>). Passing one number to both means the same "3.5" is 105 px/s on
        /// one path and 350 px/s on the other вЂ” a 3.33Г— difference that no test covers, because the motor
        /// path is off by default (<c>RoomUnitSpawner._useTileMotor</c>). Converting here makes the
        /// oracle's own numbers (zombie0 walks at 1.5 px/frame, runs at 10) mean the same thing either
        /// way.</para>
        /// </summary>
        protected virtual void MoveHorizontal(float speedPixelsPerFrame)
        {
            if (_motor != null)
            {
                _motor.SetDesiredHorizontalSpeed(speedPixelsPerFrame);
            }
            else if (_controller != null)
            {
                _controller.SetVelocityX(speedPixelsPerFrame * TileQueryConstants.PerFrameVelocityToUnitsPerSecond);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) вЂ” tell the <b>live</b> movement layer whether
        /// one-way platforms are ground for this unit right now.
        ///
        /// <para><b>Routed exactly the way <see cref="MoveHorizontal"/> is routed, and for the same
        /// reason.</b> Exactly one of the two layers is driving this unit вЂ” <c>RoomUnitSpawner</c> picks
        /// one вЂ” and a brain that wrote to both would have its answer honoured by whichever one is
        /// actually stepping the unit, i.e. possibly by neither. One place decides which layer is live so
        /// the two cannot disagree.</para>
        ///
        /// <para><b>It is a level, not a request.</b> The caller asserts it every tick it holds, and must
        /// assert <c>false</c> on the ticks it does not вЂ” merely stopping the calls would leave the flag
        /// latched, which is not the oracle's behaviour. <c>UnitZombie.control()</c> recomputes it every
        /// frame with an explicit else-branch (<c>:857-864</c>) and clears it again near the room's floor
        /// (<c>:934-937</c>).</para>
        /// </summary>
        protected virtual void SetDropThroughPlatforms(bool shouldDropThrough)
        {
            if (_motor != null)
            {
                _motor.SetDropThroughPlatforms(shouldDropThrough);
            }
            else if (_controller != null)
            {
                _controller.SetDropThroughPlatforms(shouldDropThrough);
            }
        }

        /// <summary>
        /// AS3 <c>UnitZombie.jump()</c> (<c>UnitZombie.as:388-399</c>) вЂ” give this unit an <b>upward</b>
        /// velocity, in AS3's units (pixels per 30 Hz frame).
        ///
        /// <para><b>Routed exactly the way <see cref="MoveHorizontal"/> and
        /// <see cref="SetDropThroughPlatforms"/> are routed, and for the same reason.</b> Exactly one of
        /// the two layers is driving this unit вЂ” <c>RoomUnitSpawner</c> picks one вЂ” so a brain that wrote
        /// to both would have its answer honoured by whichever one is actually stepping the unit, i.e.
        /// possibly by neither.</para>
        ///
        /// <para><b>The two layers do not share a unit, and this method is where that is reconciled</b> вЂ”
        /// the same 3.33Г— trap <see cref="MoveHorizontal"/> documents.
        /// <c>TilePhysicsController.Jump</c> assigns straight into its <c>dy</c> (px/frame,
        /// <c>:612</c>); <c>UnitController.SetVelocityY</c> assigns into a Unity-units-per-second field
        /// (<c>:1565</c>).</para>
        ///
        /// <para><b>The sign is positive, and it is not a typo.</b> AS3 writes <c>dy = -jumpdy</c> because
        /// AS3's Y grows <i>downward</i>; the port's grows <i>upward</i>, so the same impulse is positive
        /// here. The negation belongs to the axis and not to the caller вЂ” a caller that carried the
        /// oracle's minus sign across would drive the zombie into the floor.</para>
        ///
        /// <para><b>No "can I jump" test lives here.</b> The oracle's <c>jump()</c> guards on <c>stay</c>
        /// and <c>Unit.as:1890</c> refuses when <c>jumpdy &lt;= 0</c>; both are the caller's, and both are
        /// applied by <c>ZombieBrain.UpdateJump</c> before it gets here. A second copy in this seam would
        /// be a second answer to "is this unit allowed to jump".</para>
        /// </summary>
        /// <param name="upwardForcePixelsPerFrame">The impulse in AS3's units вЂ” <c>jumpdy</c>, i.e.
        /// <c>UnitDefinition.JumpForce</c> (18 for <c>zombie0</c>). Positive is up.</param>
        protected virtual void JumpVertical(float upwardForcePixelsPerFrame)
        {
            if (_motor != null)
            {
                _motor.Jump(upwardForcePixelsPerFrame);
            }
            else if (_controller != null)
            {
                _controller.SetVelocityY(
                    upwardForcePixelsPerFrame * TileQueryConstants.PerFrameVelocityToUnitsPerSecond);
            }
        }

        /// <summary>
        /// Command a vertical velocity for this step, in AS3's units (pixels per 30 Hz frame), without
        /// touching the unit's grounded state.
        ///
        /// <para><b>Why this is not <see cref="JumpVertical"/>.</b> <c>Jump</c> is an <i>impulse</i> that
        /// also clears <c>isGrounded</c> and the ladder/platform flags вЂ” correct for a walker leaving the
        /// floor, wrong for a flyer that is being steered. A flyer that called it every tick would never
        /// read as grounded, and the landing rule (<c>UnitRaider.as:1313-1331</c>, 20 ticks of contact
        /// before <c>isFly = false</c>) is exactly a test on groundedness.</para>
        ///
        /// <para><b>Routed like every other movement verb.</b> The motor's
        /// <c>SetDesiredVerticalSpeed</c> is consumed once per step and assigns <c>dy</c> outright
        /// (<c>TilePhysicsController.cs:914-918</c>), after the gravity/flight pass, so it is the last
        /// word on vertical velocity for that step вЂ” the same ordering AS3 gives
        /// <c>forces()</c> в†’ <c>control()</c>. The motor-less path goes through
        /// <c>SetVelocityY</c> with the same 3.33Г— unit reconciliation as
        /// <see cref="JumpVertical"/>.</para>
        /// </summary>
        protected virtual void SetVerticalSpeed(float speedPixelsPerFrame)
        {
            if (_motor != null)
            {
                _motor.SetDesiredVerticalSpeed(speedPixelsPerFrame);
            }
            else if (_controller != null)
            {
                _controller.SetVelocityY(
                    speedPixelsPerFrame * TileQueryConstants.PerFrameVelocityToUnitsPerSecond);
            }
        }

        protected virtual void StopMovement()
        {
            MoveHorizontal(0f);
        }

        /// <summary>
        /// A per-tick chance to react to the <b>edge of what this unit is standing on</b>, called
        /// <i>before</i> the move in <see cref="TickPatrol"/> and <see cref="TickCombatChase"/>.
        ///
        /// <para><b>Why a hook rather than overriding the two ticks.</b> Both ticks do more than move вЂ”
        /// they test the target and the noise latch and run the state timer вЂ” so an archetype that
        /// overrode them would have to restate all of it to add one reaction. The oracle's shape is the
        /// same: <c>UnitZombie.control()</c> decides a jump request and a desired direction, and
        /// <c>move()</c> applies them. The reaction belongs <i>inside</i> the state branch, not instead
        /// of it.</para>
        ///
        /// <para><b>The placement is load-bearing, not cosmetic.</b> It runs after the transitions and
        /// before the move, so a reaction may flip the facing and the move then follows the <i>new</i>
        /// facing вЂ” which is exactly what "turn around at the lip" means. Called before the transitions it
        /// would react to an edge in a state the unit is already leaving.</para>
        ///
        /// <para><b>A caller that has already derived its own direction keeps it.</b>
        /// <see cref="TickPatrol"/> moves along <c>_blackboard.FacingDirection</c>, so a flip by the
        /// handler is followed. <see cref="TickCombatChase"/> moves along the direction to the target,
        /// which it re-derives every tick, so a flip there lasts only until the next tick вЂ” which is the
        /// oracle's behaviour too, since a chasing unit's <c>aiNapr</c> is re-derived from <c>celX</c>.
        /// A handler that needs to change a chaser's course must do something other than flip.</para>
        ///
        /// <para><b>The base handles the patrol arm; an archetype overrides only for its own chase.</b>
        /// This hook used to do nothing at all, and the gap was filled by a <i>facing flip on the idle
        /// timer</i> вЂ” which is not the oracle for any archetype and made standing enemies ping-pong
        /// every three seconds. The patrol arm now carries the oracle's real reaction
        /// (<c>UnitRaider.as:1118-1164</c>): at a lip, a 10% probe for something to hop onto, otherwise
        /// a turn; and the turn alone may drop the unit to idle (10%). A wall in the facing direction
        /// turns it too, because AS3's physics pass sets <c>turnX</c> on a wall hit (<c>Unit.as:2070</c>)
        /// and this same arm consumes it.</para>
        ///
        /// <para><b>The chase arms are still deliberately untouched.</b> AS3's ledge idiom is
        /// per-archetype вЂ” <c>UnitAIRobot</c>, <c>UnitAlicorn</c>, <c>UnitAnt</c>, <c>UnitBossNecr</c>,
        /// <c>UnitBossRaider</c>, <c>UnitHellhound</c> and <c>UnitZombie</c> each carry a chase variant
        /// with its own threshold and its own hop, and the ones that do not must not inherit one. That
        /// is why <see cref="ZombieBrain"/> overrides this hook: its chase has a half-body threshold and
        /// a half hop the base must not apply to everyone.</para>
        /// </summary>
        protected virtual void HandleLedgeAhead(int tickIndex)
        {
            // <b>Patrol only, and the restriction is the oracle's.</b> `aiState == 1` runs the `shX`
            // turn (`UnitRaider.as:1118-1164`). The chase arms (`aiState 2/3`, `:1176-1190`) re-derive
            // their direction from `celX` every tick and carry no `shX` test, so a turn there would be
            // overwritten on the next tick and only serve to fight the chase.
            if (_currentState != EnemyAIState.Patrol) return;
            if (_controller == null || _tileQuery == null || _tileQuery.Room == null) return;
            if (!_controller.IsGrounded) return;

            int facing = _blackboard.FacingDirection;

            // `stay && shX1 > 0.25 && aiNapr < 0`, mirrored for shX2 вЂ” the lip test, at the patrol's
            // quarter-body threshold (UnitOverhangMath.PatrolEdgeThreshold, which is this `0.25`).
            if (UnitOverhangMath.IsAtEdgeToward(
                    facing,
                    _controller.OverhangLeft,
                    _controller.OverhangRight,
                    UnitOverhangMath.PatrolEdgeThreshold))
            {
                // `if(isrnd(0.1)) { getAbsTile(X + storona*80, Y+10); if(phis==1 || shelf) jump(0.5); }`
                // вЂ” the minority branch: nine visits in ten turn without probing at all.
                if (UnityEngine.Random.value < PatrolProbeChance && HasHopSurfaceAhead(facing))
                {
                    HopOntoLip();
                    return;
                }

                TurnAroundAtPatrolLip();
                return;
            }

            // A wall, not a lip. AS3 sets `turnX` from the physics pass on a wall hit (`Unit.as:2070`,
            // `:2080`) and the patrol arm consumes it (`:1156-1164`) вЂ” same turn, different trigger.
            // Without this a unit whose facing runs into geometry would push at it forever, because
            // the lip test can never fire while it is standing on solid ground.
            //
            // The flags come from the motor's state, not from `UnitController`: `WallLeft`/`WallRight`
            // live on `MovementMotorState`, which is the seam the brain already holds. `TilePhysicsController`
            // exposes the same pair, but reaching for the concrete class would bind the brain to it.
            if (_motor != null)
            {
                bool wallAhead = facing < 0 ? _motor.State.WallLeft : _motor.State.WallRight;
                if (wallAhead)
                {
                    TurnAroundAtPatrolLip();
                }
            }
        }

        /// <summary>
        /// `loc.getAbsTile(X + storona * 80, Y + 10)`, asked as `phis == 1 || shelf` вЂ” is there a solid
        /// column or a shelf at floor level 80 px ahead, i.e. something this unit could hop onto?
        /// </summary>
        /// <remarks>
        /// The Y sign is the trap: AS3's `Y + 10` is ten pixels <i>below</i> the feet because AS3's Y
        /// grows downward, while this port's room-local Y grows upward. That conversion lives in
        /// <see cref="UnitOverhangMath.AheadProbePoint"/>; getting it wrong puts the probe above the
        /// unit's head, where there is never a crate, and the unit then turns at every lip and never
        /// hops вЂ” with no exception and nothing in a log.
        /// </remarks>
        /// <summary>
        /// AS3's <c>checkJump()</c> вЂ” the headroom probe that gates every jump in the family
        /// (<c>UnitZombie.as:465-484</c>, <c>UnitRaider.as:603-623</c>: the two are line-for-line the
        /// same function).
        ///
        /// <para><b>Four probes, and any one of them being non-air refuses the jump.</b> Two heights above
        /// the feet (85 and 125 px) in the unit's own column and in the column one tile toward its facing.
        /// The oracle writes it as four early <c>return false</c>s; this writes it as four
        /// <c>&amp;&amp;</c>s, which is the same predicate.</para>
        ///
        /// <para><b><c>phis != 0</c> maps to <c>IsWallAtRoomLocalPixels</c>, and that is not an
        /// approximation.</b> AS3 asks whether the tile is <i>anything but air</i>. The port's
        /// <see cref="PFE.Data.Definitions.Map.TilePhysicsType"/> splits AS3's <c>phis == 0</c> case into
        /// the geometry markers <c>Platform</c> and <c>Stair</c>, and <c>TileDecoder.MapPhysicsType</c>
        /// maps <b>every non-zero <c>phis</c> to <c>Wall</c></b> вЂ” so <c>physicsType == Wall</c> <i>is</i>
        /// the port's encoding of "AS3 <c>phis</c> is non-zero", and a catwalk or a ladder (air to AS3) is
        /// correctly <b>not</b> a headroom blocker.</para>
        ///
        /// <para><b>Why this is on the base class and not in one archetype.</b> It was written once, in
        /// <c>ZombieBrain</c>, and the ArmedShooter family then needed the identical function. A second
        /// copy is how the two definitions of <c>isrnd(0.1)</c> drifted apart before; the probe heights
        /// and the <c>phis</c> mapping are exactly the kind of literal that goes stale in the copy nobody
        /// reads.</para>
        ///
        /// <para><b>No room to ask is not a refusal.</b> A brain spawned without a room cannot answer the
        /// question, and refusing would make a bare test spawn permanently unable to jump for a reason
        /// that has nothing to do with headroom. <c>true</c> is the honest degradation: the caller has
        /// already established the unit is grounded and has an impulse.</para>
        /// </summary>
        protected virtual bool HasJumpHeadroom()
        {
            if (_tileQuery == null || _tileQuery.Room == null)
            {
                return true;
            }

            // Room-local pixels: world pixels minus the room origin, the same space `HasWallUnderFeet`
            // uses and the space AS3's `X`/`Y` are already in.
            Vector2 origin = _tileQuery.OriginPixel;
            float feetX = transform.position.x * 100f - origin.x;
            float feetY = transform.position.y * 100f - origin.y;

            int facing = _controller != null ? _controller.FacingDirection : 1;

            float aheadX = UnitJumpMath.HeadroomAheadPixelX(feetX, facing);
            float lowY = UnitJumpMath.HeadroomLowPixelY(feetY);
            float highY = UnitJumpMath.HeadroomHighPixelY(feetY);

            RoomInstance room = _tileQuery.Room;

            return !room.IsWallAtRoomLocalPixels(new Vector2(feetX, lowY))
                && !room.IsWallAtRoomLocalPixels(new Vector2(feetX, highY))
                && !room.IsWallAtRoomLocalPixels(new Vector2(aheadX, lowY))
                && !room.IsWallAtRoomLocalPixels(new Vector2(aheadX, highY));
        }

        private bool HasHopSurfaceAhead(int facing)
        {
            Vector2 origin = _tileQuery.OriginPixel;
            float feetX = transform.position.x * 100f - origin.x;
            float feetY = transform.position.y * 100f - origin.y;

            Vector2 probe = UnitOverhangMath.AheadProbePoint(feetX, feetY, facing);
            return _tileQuery.Room.IsSolidOrShelfAtRoomLocalPixels(probe);
        }

        /// <summary>`this.jump(0.5)` (`:1125`) вЂ” the crate hop, at half the unit's own jump force.</summary>
        private void HopOntoLip()
        {
            float jumpForce = (_controller != null && _controller.Stats != null)
                ? _controller.Stats.JumpForce
                : 0f;

            // `jump()`'s `if(stay)` is the caller's IsGrounded gate; `jumpdy <= 0` (`Unit.as:1890`) is
            // the other refusal, and "cannot jump" is a real data property (`bigrobot` carries 0).
            if (jumpForce <= 0f) return;

            JumpVertical(jumpForce * UnitOverhangMath.CrateHopMagnitude);
        }

        /// <summary>
        /// `aiNapr = this.tstor = turnX` plus `if(isrnd(0.1)) aiState = 0` (`:1156-1161`) вЂ” the patrol
        /// turn, and the only way a patrol ends.
        /// </summary>
        private void TurnAroundAtPatrolLip()
        {
            int turned = -_blackboard.FacingDirection;
            _blackboard.FacingDirection = turned;
            ApplyFacing(turned);

            if (UnityEngine.Random.value < PatrolStopChance)
            {
                SetState(EnemyAIState.Idle);
            }
        }

        // в”Ђв”Ђ doors в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// Whether this archetype pushes a door open by walking into it.
        ///
        /// <para><b>Two archetypes in the oracle, and the list is exhaustive.</b> <c>UnitRaider</c>
        /// (<c>:1378-1387</c>) and <c>UnitAIRobot</c> (<c>UnitAIRobot.as:452-461</c>) consume the
        /// <c>pumpObj</c> the physics pass parks on a door-tile collision. The others вЂ” <c>UnitAlicorn</c>
        /// (<c>:1003</c>), <c>UnitZombie</c> (<c>:933</c>), <c>UnitHellhound</c> (<c>:535</c>),
        /// <c>UnitMsp</c> (<c>:375</c>) вЂ” only <i>clear</i> it, so they never open a door and must not
        /// inherit this. Default <c>false</c> is therefore the faithful answer, not a placeholder.</para>
        /// </summary>
        protected virtual bool CanOpenDoors => false;

        /// <summary>
        /// AS3's <c>pumpObj</c> push. The oracle's gate is
        /// <c>pumpObj.lock &lt;= 0 &amp;&amp; pumpObj.active &amp;&amp; pumpObj.action == 1</c>, plus the
        /// raider's extra <c>lockTip != 4</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Probed with the same 80 px / floor-level point as the lip hop</b>, because AS3's
        /// <c>pumpObj</c> is set by the <i>collision</i> pass on the tile the body ran into вЂ” i.e. the
        /// tile in front of the feet, not the tile the unit is standing on.</para>
        ///
        /// <para><b>A locked door is left alone, not forced.</b> <c>lock &lt;= 0</c> is the whole test;
        /// there is no pick attempt here, and adding one would turn every raider into a locksmith.
        /// </para>
        /// </remarks>
        private void TryPushDoorOpen()
        {
            if (!CanOpenDoors) return;
            if (_controller == null || _tileQuery == null) return;

            RoomInstance room = _tileQuery.Room;
            if (room == null) return;

            Vector2 origin = _tileQuery.OriginPixel;
            float feetX = transform.position.x * 100f - origin.x;
            float feetY = transform.position.y * 100f - origin.y;

            Vector2 probe = UnitOverhangMath.AheadProbePoint(feetX, feetY, _blackboard.FacingDirection);
            TileData tile = room.GetTileAt(probe);
            if (tile == null || string.IsNullOrEmpty(tile.doorId)) return;

            ObjectInstance door = FindDoorObject(room, tile.doorId);
            if (door == null) return;

            // `pumpObj.active` and `pumpObj.lock <= 0`. `action == 1` is the interactive/usable flag,
            // which the port reads as "this object answers verbs at all" вЂ” a non-interactive door object
            // has no runtime state to open.
            if (!door.isActive) return;
            if (door.runtimeState != null && door.runtimeState.lockValue > 0f) return;

            ObjectInteractionBroadcast.Current?.RunOn(
                room, door, "open", ObjectVerbCommand.BroadcastParam);
        }

        /// <summary>
        /// The object owning a door tile. The importer stamps the tile with the door object's id, so the
        /// match is by <c>uid</c> first (the placement's unique id) and <c>objectId</c> second (the
        /// authored one) вЂ” a room may be authored with either, and a mismatch here is silent: the door
        /// simply never opens.
        /// </summary>
        private static ObjectInstance FindDoorObject(RoomInstance room, string doorId)
        {
            if (room?.objects == null) return null;

            for (int i = 0; i < room.objects.Count; i++)
            {
                ObjectInstance candidate = room.objects[i];
                if (candidate == null) continue;

                if (string.Equals(candidate.uid, doorId, StringComparison.Ordinal) ||
                    string.Equals(candidate.objectId, doorId, StringComparison.Ordinal))
                {
                    return candidate;
                }
            }

            return null;
        }

        /// <summary>
        /// Turn the unit, and turn its <b>perception</b> with it.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this writes the blackboard as well as the controller.</b> AS3 has one field,
        /// <c>storona</c>, and it is read by both halves: the sprite's <c>scaleX</c> and the cone gate
        /// in <c>look()</c> (<c>Unit.as:4598</c> вЂ” <c>if(!(dГ©tectingвЂ¦) &amp;&amp; storona * diffX &lt; 0)
        /// return null;</c>). The port split the fact in two вЂ” <c>UnitController._facingDirection</c>
        /// for the drawing and <c>EnemyBlackboard.FacingDirection</c> for
        /// <see cref="EnemySensors.Evaluate"/>'s <c>facing</c> argument вЂ” and this method used to write
        /// only the first. A brain that turned a unit therefore kept perceiving through the <i>old</i>
        /// cone, and a unit that never turned kept the cone it was spawned with.</para>
        ///
        /// <para><b>The spawn value is the worse half of that, and it is what made the Centurion zebra
        /// stand still.</b> <see cref="EnemyBrain.Initialize"/> seeds the blackboard from
        /// <c>_controller.FacingDirection</c>, but the spawner calls <c>controller.Initialize</c> and
        /// then <c>controller.ApplyPlacement</c> вЂ” so the seed reads the field's default <c>+1</c>, and
        /// the placement's <c>turn="-1"</c> arrives one line later. <c>room_7_1</c> places its zebra
        /// boss at x=28 with <c>turn="-1"</c>, facing the door the player enters from; its sprite faced
        /// left and its cone faced right, so <c>CheckVisionAngle</c> rejected every candidate more than
        /// <see cref="EnemySensors.CloseProximityPixels"/> away and the boss never acquired, never
        /// alerted and never moved. It is not a zebra bug: any placement that authors <c>turn="-1"</c>
        /// was blind in that direction, and any placement that authors no <c>turn</c> at all lost the
        /// coin flip half the time. See <see cref="OnPlacementApplied"/> for the other half of the
        /// repair.</para>
        /// </remarks>
        protected virtual void ApplyFacing(int direction)
        {
            int facing = direction >= 0 ? 1 : -1;

            if (_controller != null)
            {
                _controller.SetFacing(facing);
            }

            if (_blackboard != null)
            {
                _blackboard.FacingDirection = facing;
            }
        }

        /// <summary>
        /// Re-seed the perception cone from the facing the placement actually resolved.
        /// </summary>
        /// <remarks>
        /// <para><c>RoomUnitSpawner.Spawn</c> runs <c>controller.Initialize(definition, stats)</c> and
        /// then, as its last act, <c>controller.ApplyPlacement(unit)</c>. <c>Initialize</c> is where
        /// <see cref="EnemyBrain.Initialize"/> seeds <see cref="EnemyBlackboard.FacingDirection"/>, and
        /// at that moment <c>UnitController._facingDirection</c> is still its field default вЂ” the
        /// placement's <c>turn</c> is applied by <c>ApplyPlacement</c>, one call later. So the cone was
        /// always born pointing right, whatever the room authored.</para>
        ///
        /// <para><b>This is the same late-fact seam as <see cref="SyncSensorTuning"/></b> вЂ” the
        /// definition arrives on one call and the placement on another, and every placement-derived
        /// sensor input has to be re-read at the second one. It is separate from
        /// <see cref="ApplyFacing"/> because it is not a turn: it is the first observation of a fact
        /// that was already decided.</para>
        /// </remarks>
        protected void SyncFacingFromController()
        {
            if (_controller == null || _blackboard == null)
            {
                return;
            }

            _blackboard.FacingDirection = _controller.FacingDirection >= 0 ? 1 : -1;
        }

        protected virtual Vector2 GetEyePositionPixels()
        {
            // Center of head / upper torso
            float heightPx = (_controller != null && _controller.Stats != null)
                ? _controller.Stats.Height * 100f
                : 50f;
            Vector2 basePosPx = (Vector2)transform.position * 100f;
            return basePosPx + new Vector2(0f, heightPx * 0.5f);
        }

        /// <summary>
        /// The point AS3's occlusion walk starts from вЂ” <c>Y - scY * 0.75</c> plus
        /// <c>X + scX * 0.25 * storona</c> (<c>unit/Unit.as:4623-4624</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Deliberately NOT the eye.</b> <c>look()</c> derives its <i>range</i> from
        /// <c>eyeY = Y - 30</c> (<c>Unit.as:4581</c>) but walks its <i>occlusion samples</i> from three
        /// quarters of the body height above the feet. The two are different points on purpose, and
        /// collapsing them into one is what lets a unit's own ledge block its sight: a ray that starts at
        /// the feet crosses back down into the tile the unit is standing on within a few tens of
        /// pixels, so a raider on a rooftop, or Calamity on the perch <c>fly 40:7</c> puts him, finds the
        /// whole room occluded by the thing under him.</para>
        ///
        /// <para>The quarter-width nudge along the facing is the oracle's too, and it matters in the
        /// same way: it moves the ray's start off the unit's own centre line, so a wall the unit is
        /// hugging is not the first thing it hits.</para>
        /// </remarks>
        protected virtual Vector2 GetSightRayOriginPixels()
        {
            UnitDefinition stats = _controller != null ? _controller.Stats : null;
            float heightPx = stats != null && stats.Height > 0f ? stats.Height * 100f : 50f;
            float widthPx = stats != null && stats.Width > 0f ? stats.Width * 100f : 50f;

            int facing = _blackboard != null ? _blackboard.FacingDirection : 1;
            if (facing == 0)
            {
                facing = 1;
            }

            Vector2 feetPx = (Vector2)transform.position * 100f;
            return feetPx + new Vector2(widthPx * 0.25f * facing, heightPx * 0.75f);
        }

        /// <summary>
        /// The rule itself, as a pure function of two factions вЂ” so it can be asserted with no
        /// GameObject, no collider and no running engine. Same move as
        /// <see cref="PFE.Systems.Weapons.FactionRule.CanHitDirectly"/>, which encodes the identical
        /// predicate for the damage path: AS3 derives "may I shoot it" and "may I target it" from the
        /// one <c>fraction</c> field, so the two must agree.
        /// </summary>
        public static bool FactionPermitsTargeting(FactionType candidateFaction, FactionType ownFaction)
        {
            return candidateFaction != ownFaction;
        }

        /// <summary>
        /// AS3's target-admission rule: a unit may never target a unit of its <b>own</b> faction.
        ///
        /// <para>This is stated twice in the oracle and both forms reduce to the same test.
        /// <c>UnitTurret.as:549</c> (and <c>UnitNPC.as:449</c>) walk the room's units skipping
        /// <c>_loc3_.fraction == fraction</c>; and the base <c>Unit.findCel</c>
        /// (<c>Unit.as:4643-4655</c>) admits the player only <c>if(this.isMeet(loc.gg) &amp;&amp;
        /// !loc.gg.invulner &amp;&amp; this.fraction != F_PLAYER)</c>, while admitting a remembered
        /// opponent only <c>if(this.priorUnit.fraction != this.fraction)</c>. Because the player's own
        /// faction <i>is</i> <c>F_PLAYER</c> (<c>UnitPlayer.as:385</c>), <c>player.fraction !=
        /// this.fraction</c> is the same predicate as <c>this.fraction != F_PLAYER</c> вЂ” so one
        /// comparison covers both arms.</para>
        ///
        /// <para><b>Why it is a pre-filter and not a check inside the vision loop.</b> In AS3 the
        /// faction test is reached <i>before</i> <c>listen()</c>/<c>look()</c>: a same-faction unit is
        /// never heard, never seen and never contributes suspicion. Filtering later, inside
        /// <see cref="EnemySensors.Evaluate"/>, would still let a friendly unit's gunshot raise the
        /// alarm and still let a friendly unit accumulate the player's suspicion meter.</para>
        ///
        /// <para><b>The bug this closes.</b> <see cref="RefreshTargetCandidates"/> added every live
        /// <c>PlayerController</c> unconditionally, so faction had no effect on targeting anywhere in
        /// the game. The camp turrets are authored <c>fraction="100"</c>
        /// (<c>RoomsCamp.as:86-90, 127-130, 794</c>) вЂ” the player's own faction вЂ” so they shot the
        /// player inside the player's own base.</para>
        /// </summary>
        public static bool IsValidTarget(UnitController candidate, FactionType ownFaction)
        {
            return candidate != null && FactionPermitsTargeting(candidate.Faction, ownFaction);
        }

        /// <summary>
        /// Whether this brain proactively scans every live unit in the room (<c>for each in loc.units</c>)
        /// rather than only the player (and any provoked <c>priorUnit</c> retaliation target).
        ///
        /// <para>AS3's exact split:
        /// <list type="bullet">
        ///   <item><c>Unit.findCel()</c> (<c>Unit.as:4643-4663</c>) вЂ” standard hostile enemies and
        ///     non-reprogrammed turrets (<c>UnitTurret.as:534-537</c>, <c>if (!this.reprog) return
        ///     super.findCel(param1)</c>) only look for <c>loc.gg</c> (the player) plus
        ///     <c>priorUnit</c> (a unit that damaged them). They never proactively scan <c>loc.units</c>
        ///     for other enemy factions вЂ” which is why <c>F_ROBOT</c> (4) turrets do not attack
        ///     <c>F_RAIDER</c> (2) slavers/griffins or <c>F_MONSTER</c> (1) creatures in the same room,
        ///     and vice versa.</item>
        ///   <item><c>UnitNPC.findCel()</c> (<c>UnitNPC.as:444-460</c>), <c>UnitPet.findCel()</c>
        ///     (<c>UnitPet.as:375-410</c>), and reprogrammed/player-side <c>UnitTurret.findCel()</c>
        ///     (<c>UnitTurret.as:547-557</c>, <c>Location.as:1231-1233</c>) scan all <c>loc.units</c>
        ///     with <c>candidate.fraction != ownFaction</c>.</item>
        /// </list></para>
        ///
        /// <para><b>The turret arm is gated on <c>reprog</c>, not on <c>fraction == F_PLAYER</c>.</b>
        /// A camp turret authored <c>fraction="100"</c> without being hacked has <c>reprog == false</c>
        /// in AS3 and behaves calmly (attacks only an attacker through <c>priorUnit</c>); a
        /// <c>homeAtk</c> turret (hacked with <c>hack(2)</c> at spawn) and a turret captured by a
        /// <c>hack_robot</c> terminal have <c>IsReprogrammed == true</c> and scan the room.
        /// <c>UnitNpcBrain</c> and <c>PetBrain</c> override this to <c>true</c> for the other two
        /// AS3 classes that scan.</para>
        ///
        /// <para>Reprogrammed turrets skip <c>IsNonLiving</c> (<c>doop</c>) targets вЂ” AS3
        /// <c>UnitTurret.as:549</c>'s <c>!u.doop</c> term; the candidate sweep below enforces that
        /// for every brain's <c>entry.NonLiving</c>.</para>
        /// </summary>
        protected virtual bool ScansAllRoomUnits =>
            _controller != null && _controller.IsReprogrammed;

        /// <summary>
        /// Pure target-pool admission rule matching AS3's <c>Unit.findCel</c> vs
        /// <c>UnitTurret</c>/<c>UnitNPC</c>/<c>UnitPet.findCel</c> split. <paramref name="candidateIsNonLiving"/>
        /// carries AS3's <c>doop</c> refusal (<c>UnitTurret.as:549</c>'s <c>!u.doop</c>): a scenery unit
        /// (a transmitter, a trap, вЂ¦) is never a candidate, however broadly the brain scans.
        /// </summary>
        public static bool ShouldAdmitTargetCandidate(
            FactionType candidateFaction,
            FactionType ownFaction,
            bool candidateIsPlayer,
            bool scansAllRoomUnits,
            bool candidateIsRetaliationTarget = false,
            bool candidateIsNonLiving = false)
        {
            if (candidateIsNonLiving)
            {
                return false;
            }

            if (!FactionPermitsTargeting(candidateFaction, ownFaction))
            {
                return false;
            }

            return scansAllRoomUnits || candidateIsPlayer || candidateIsRetaliationTarget;
        }

        protected virtual void RefreshTargetCandidates(int tickIndex = -1)
        {
            _targetCandidates.Clear();

            FactionType ownFaction = _controller != null ? _controller.Faction : FactionType.Neutral;
            bool scansAllRoomUnits = ScansAllRoomUnits;

            if (_retaliationTarget != null
                && (!_retaliationTarget.IsAlive || !FactionPermitsTargeting(_retaliationTarget.Faction, ownFaction)))
            {
                _retaliationTarget = null;
            }

            // в”Ђв”Ђ Target candidate sweep (AS3 Unit.findCel vs UnitNPC/UnitPet/reprogrammed UnitTurret) в”Ђ
            //
            // Player-side units (`F_PLAYER`, e.g. camp turrets and hacked turrets), `UnitNpcBrain`
            // (Calamity / combat NPCs) and `PetBrain` scan every live unit in `UnitViewRegistry` whose
            // faction differs from `ownFaction`. Standard hostile units and non-reprogrammed turrets
            // only admit the player (`loc.gg`) and an explicit retaliation target (`priorUnit`) вЂ” so
            // `F_ROBOT` turrets never proactively open fire on `F_RAIDER` slavers/griffins or
            // `F_MONSTER` enemies sharing their room, and vice versa.
            //
            // The candidate pool is this controller's attached UnitViewRegistry instance, not
            // FindObjectsByType: the registry is the
            // same flat lifecycle list the snapshot projector uses, maintained by OnEnable/OnDisable,
            // so reading it here costs a list walk instead of a whole-scene object scan PER BRAIN
            // PER TICK (measured 2026-11-18: ~0.4 ms per brain per tick, 8+ brains per tick вЂ” the
            // dominant line of the whole sim tick). Membership is active-only, which is exactly what
            // FindObjectsByType returned. Thread E made the registry an instance handed down the
            // spawn chain; a fixture unit with no registry attached simply sees no pool.
            // `TargetViewsForTick` samples the five filter fields ONCE per simulation tick and shares
            // the result across every brain, so this loop is a faction compare over plain structs
            // instead of five `StealthData`/`SimData` slot walks per unit per brain. It also performs
            // the once-per-tick prune. A caller with no tick to offer (a fixture) gets a projection
            // rebuilt on every call вЂ” correct, just not cached.
            UnitViewRegistry registry = _controller != null ? _controller.ViewRegistry : null;
            IReadOnlyList<UnitTargetView> pool = registry == null
                ? null
                : registry.TargetViewsForTick(tickIndex);
            int unitCount = pool?.Count ?? 0;
            for (int i = 0; i < unitCount; i++)
            {
                UnitTargetView entry = pool[i];
                UnitController candidate = entry.Unit;
                if (candidate == null || ReferenceEquals(candidate, _controller))
                {
                    continue;
                }

                if (!entry.Alive || entry.NonLiving)
                {
                    continue;
                }

                // в”Ђв”Ђ A cloaked zebra is not a candidate в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                //
                // AS3 `!u.invis` appears in exactly four target sweeps вЂ” `Sats.as:464`,
                // `UnitPet.as:387`, `UnitTurret.as:549` and `UnitNPC.as:449` вЂ” and all four are the
                // player's side looking for something to shoot. The base `Unit.findCel` does not carry
                // it, but it does not need to: nothing else in the shipped game is ever `invis`, and a
                // raider of the zebra's own faction is never a candidate anyway. One skip here covers
                // the four without giving any raider a new blindness.
                if (entry.Cloaked)
                {
                    continue;
                }

                // в”Ђв”Ђ The invulnerable player is not a candidate at all. в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                //
                // AS3's base `Unit.findCel` admits the player only through
                // `if(!(this.isMeet(loc.gg) && !loc.gg.invulner && this.fraction != F_PLAYER))`
                // (`Unit.as:4658`) вЂ” `invulner` is part of the *admission* test, not a damage filter, so
                // an invulnerable player is never seen, never approached and never shot at. That is the
                // mechanism that keeps a cutscene a cutscene: `Script.as:260-271`'s `dialog` action calls
                // `gg.controlOff()`, which raises `invulner` (`UnitPlayer.as:2043`) for as long as the
                // dialogue is up.
                //
                // The predicate is `IsPlayer && IsInvulnerable` and not `IsInvulnerable` alone, because
                // that is literally what the oracle reads вЂ” `loc.gg` is the player. Gating on the flag by
                // itself would also hide an invulnerable *unit* from every other unit's candidate list,
                // which the oracle does not do: `UnitNPC.findCel` (`:444-460`) and `UnitTurret.findCel`
                // (`:541-559`) carry their own skip lists and neither mentions `invulner`.
                if (entry.IsPlayer && entry.Invulnerable)
                {
                    continue;
                }

                // `entry.Faction` rather than `candidate.Faction`: the whole point of the projection is
                // that the faction was read once, at sample time.
                if (ShouldAdmitTargetCandidate(
                    entry.Faction,
                    ownFaction,
                    entry.IsPlayer,
                    scansAllRoomUnits,
                    candidateIsRetaliationTarget: ReferenceEquals(candidate, _retaliationTarget),
                    candidateIsNonLiving: entry.NonLiving))
                {
                    _targetCandidates.Add(candidate);
                }
            }

            // A remembered target is re-admitted only while it is still a legal one. AS3 clears
            // `celUnit`/`priorUnit` at the end of `findCel` when no candidate survives
            // (`UnitTurret.as:557-558`), so a unit whose faction changed under it вЂ” the turret
            // `hack()` path, `UnitTurret.as:397-410`, sets `F_PLAYER` and drops `celUnit` вЂ” stops
            // shooting what it was shooting rather than finishing the engagement.
            if (_blackboard.TargetUnit != null && _blackboard.TargetUnit.IsAlive &&
                ShouldAdmitTargetCandidate(
                    _blackboard.TargetUnit.Faction,
                    ownFaction,
                    _blackboard.TargetUnit.IsPlayer,
                    scansAllRoomUnits,
                    candidateIsRetaliationTarget: ReferenceEquals(_blackboard.TargetUnit, _retaliationTarget),
                    candidateIsNonLiving: _blackboard.TargetUnit.IsNonLiving) &&
                // ...and the same invulnerable-player refusal as the sweep above, for the same reason:
                // a cutscene that starts while a unit is mid-engagement must break that engagement, not
                // let the remembered target ride through the new admission test on a technicality.
                !(_blackboard.TargetUnit.IsPlayer && _blackboard.TargetUnit.IsInvulnerable) &&
                // ...and the same cloak refusal: `UnitTurret.as:557-558` clears `celUnit` when no
                // candidate survives, so a zebra that fades out mid-fight must be dropped rather than
                // kept as a remembered target through the technicality of already being one.
                !_blackboard.TargetUnit.IsCloaked &&
                !_targetCandidates.Contains(_blackboard.TargetUnit))
            {
                _targetCandidates.Add(_blackboard.TargetUnit);
            }
        }
    }
}
