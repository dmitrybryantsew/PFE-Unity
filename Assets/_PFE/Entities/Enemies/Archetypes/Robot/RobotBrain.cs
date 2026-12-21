using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Sim.State;
using PFE.Sim.Units;
using PFE.Systems.Particles;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    public enum RobotKind
    {
        Standard = 0,   // Robobrain, Protectron, Gutsy, Sentinel
        Drone = 1,      // Dron1..3, Dront (flying 2D)
        Roller = 2,     // Roller, Roller2 (ground ram)
        Vortex = 3,     // Vortex (puller)
        SpriteBot = 4,  // SpriteBot (zap)
        Msp = 5         // Msp (stationary wake-and-fire)
    }

    /// <summary>
    /// Which subclass <c>attack()</c> this robot runs вЂ” AS3 gives <c>UnitGutsy</c>
    /// (<c>:121-146</c>) and <c>UnitSentinel</c> (<c>:119-130</c>) their own overrides, and both differ
    /// from <c>UnitAIRobot.attack()</c> in more than the secondary weapon: gutsy fires the
    /// <i>flamethrower</i> on the duty cycle and the primary only at long range, and sentinel fires the
    /// primary <b>every frame</b> plus the rocket when the target is outside 160Г—80.
    /// </summary>
    public enum RobotSecondaryKind
    {
        None = 0,
        Flamer = 1,     // UnitGutsy
        Rocket = 2      // UnitSentinel
    }

    /// <summary>
    /// The five AS3 classes that <c>extends UnitAIRobot</c> (<c>UnitRobobrain</c>,
    /// <c>UnitProtect</c>, <c>UnitGutsy</c>, <c>UnitSentinel</c>, <c>UnitEqd</c>). Each has its own
    /// speed ratios and its own <c>animate()</c>; the bespoke small robots (<c>UnitDron</c>,
    /// <c>UnitSpriteBot</c>, <c>UnitVortex</c>, <c>UnitRoller</c>, <c>UnitMsp</c>) extend <c>Unit</c>
    /// instead and keep their own behaviour.
    /// </summary>
    public enum RobotAirFamily
    {
        None = 0,
        Robobrain = 1,  // UnitRobobrain (+ the `robot` alias)
        Protect = 2,    // UnitProtect
        Gutsy = 3,      // UnitGutsy
        Sentinel = 4,   // UnitSentinel
        Eqd = 5         // UnitEqd
    }

    /// <summary>
    /// Robot enemy brain вЂ” a high-fidelity port of AS3 <c>fe/unit/UnitAIRobot.as</c> and small robot classes
    /// (UnitDron, UnitGutsy, UnitProtect, UnitSentinel, UnitSpriteBot, UnitVortex, UnitRoller, UnitMsp).
    /// </summary>
    public class RobotBrain : EnemyBrain, IReplicatedUnitExtras
    {
        // в”Ђв”Ђ Robot replication (ROBOT-10) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        byte _replicatedEvents;
        int _lastReplicatedShots;
        byte _lastMirroredEvents;
        bool _mirroredEventsInitialized;

        [SerializeField] protected RobotKind _kind = RobotKind.Standard;

        /// <summary>
        /// Which <c>attack()</c> override this robot runs вЂ” resolved from the unit id beside
        /// <see cref="Kind"/> in <c>ApplyDefinitionTuning</c>. Defaults to
        /// <see cref="RobotSecondaryKind.None"/>, i.e. <c>UnitAIRobot.attack()</c>.
        /// </summary>
        [SerializeField] protected RobotSecondaryKind _secondaryKind = RobotSecondaryKind.None;
        /// <summary>
        /// Burst cadence in ticks вЂ” the robot family's <c>aiAttackOch</c> (<c>UnitAIRobot.as:31</c>,
        /// declared <c>100</c>).
        ///
        /// <para><b>A constant standing in for an unimported attribute, not a tuned value.</b> AS3 takes
        /// this from the unit's own <c>&lt;un och=вЂ¦&gt;</c> node (the same read as the raider's,
        /// <c>UnitRaider.as:319-321</c>), and <c>UnitExtrasParser</c> deliberately imports only
        /// <c>res</c> from that node вЂ” see its remarks. Nothing should "balance" this number; closing the
        /// <c>&lt;un&gt;</c> import is what replaces it. No shipped robot row authors <c>och</c>, so 100
        /// is also what every robot in the game actually runs at.</para>
        ///
        /// <para>It used to be <c>40</c>, which was not the oracle's number and was not measured
        /// against anything вЂ” it was the interval between two fabricated damage reports.</para>
        /// </summary>
        [SerializeField] protected float _burstCooldownTicks = 100f;
        [SerializeField] protected float _combatRangePixels = 400f;

        /// <summary>
        /// AS3 <c>UnitAIRobot.aiDist</c> (<c>UnitAIRobot.as:28</c>, declared <c>1000</c>) вЂ” the commit
        /// range that gates the short-chase (aiState 4) roll (<c>:224</c>). It is <b>not</b> a firing
        /// range: <c>attack()</c> has no range gate at all, and the old code's use of
        /// <c>detectionDistance</c> (400) as a combat cutoff was invented.
        /// </summary>
        [SerializeField] protected float _aiDist = 1000f;

        [SerializeField] protected RobotAirFamily _airFamily = RobotAirFamily.None;

        protected bool _isAirRobotFamily;

        /// <summary>
        /// Suppresses <see cref="Budilo"/> while an <c>alarma()</c> promotion enters
        /// <c>CombatChase</c>. AS3's <c>UnitAIRobot.alarma()</c> sets <c>aiState = 3</c> without
        /// calling <c>budilo()</c> (<c>UnitAIRobot.as:134-143</c>); the shout belongs to the aggro,
        /// damage and levitation paths. Without this, a robot woken by a neighbour's shout would
        /// shout back and wake the original shouter вЂ” a chain the oracle does not have.
        /// </summary>
        private bool _suppressAlarmShout;

        protected int _aiTCh;

        // в”Ђв”Ђ UnitAIRobot state 2/3 traversal, jet-jump fuel, and Eqd teleport в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        //  One field each for the oracle's `aiNapr`, `aiVNapr`, `aiTTurn`, the Protect/Sentinel
        //  `jump_n` fuel, `throu`, `t_port` and `kol_port`. The port's regular state machine has no
        //  home for them, and the AS3 control() block reads them across state transitions, so they
        //  live here.

        /// <summary>AS3 <c>aiNapr</c> (<c>Unit.as:348</c>, initialised to <c>storona</c>) вЂ” the latched travel direction.</summary>
        private int _aiNapr = 1;

        /// <summary>AS3 <c>aiVNapr</c> вЂ” <c>+1</c> target below, <c>-1</c> target above, <c>0</c> level.</summary>
        private int _aiVNapr;

        /// <summary>AS3 <c>aiTTurn</c> (<c>Unit.as:352</c>, default <c>10</c>) вЂ” the wall-turn commitment timer.</summary>
        private int _aiTTurn = RobotMovementRules.WallTurnDefaultTicks;

        /// <summary>
        /// AS3 <c>jump_n</c> вЂ” remaining jet-jump fuel for <c>UnitProtect</c>/<c>UnitSentinel</c>.
        /// <c>UnitEqd</c> declares the same field but never consumes it (its jump is the inherited
        /// one-shot); it is still seeded to <c>100</c> so the declaration is mirrored.
        /// </summary>
        private int _jumpFuel;

        /// <summary>AS3 <c>throu</c> вЂ” ignore one-way platforms while true.</summary>
        private bool _dropThrough;

        /// <summary>Set when a post-teleport <c>findCel(true)</c> commits a target; lets the state 5 pause promote even though AS3 reset <c>aiSpok = 0</c>.</summary>
        private bool _portAmbush;

        /// <summary>AS3 <c>t_port</c> вЂ” teleport cooldown in ticks.</summary>
        private int _tPort;

        /// <summary>AS3 <c>kol_port</c> вЂ” remaining teleport charges (<c>5</c>, or <c>20</c> at hero tier 1).</summary>
        private int _kolPort = RobotTeleportRules.DefaultCharges;

        /// <summary>Last animator frame inspected for a mechanical footfall, so a held frame does not replay the sample.</summary>
        private string _lastFootstepState;
        private int _lastFootstepFrame = -1;

        /// <summary>
        /// AS3 <c>aiAttackT</c> (<c>UnitAIRobot.as:29</c>, declared <c>80</c>) вЂ” the burst's own
        /// countdown. <c>attack()</c> re-arms it to <c>round((rand * 0.4 + 0.8) * och)</c> when it
        /// reaches 0 and fires while it is above <c>och * 0.25</c>, which is what makes the robot fire
        /// in bursts with a pause between them rather than at a flat interval.
        /// </summary>
        protected int _attackTimer = 80;

        protected int _familyState;
        protected bool _isDormant;

        // в”Ђв”Ђ Self-steering state: SpriteBot and Vortex в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // `UnitSpriteBot.control()` (:99-175) and `UnitVortex.control()` (:101-193) REPLACE the base
        // `control()` outright вЂ” neither calls `super.control()` вЂ” so in the oracle these two units
        // never run the shared state machine at all. The port's state machine still runs (it is what
        // acquires targets, ticks the mounts and picks the animation), so their steering is applied
        // AFTER `base.SimTick` and overwrites whatever movement the state machine asked for. That is
        // the same seam the bespoke `SimTickSmallRobot` ticks (including `TickDrone`) use.
        //
        // The timers are SEPARATE from `_aiTCh` on purpose. In the oracle `aiTCh` is shared, but only
        // because the base machine never runs for these units; here both would decrement one field
        // and the steering would re-roll at the state machine's cadence instead of its own.
        //
        // Y IS NEGATED EVERYWHERE BELOW. AS3's Y runs down and the port's runs up, and every
        // direction in these two routines is a Y direction. The steering math is kept in AS3's
        // convention (down-positive) so it can be read against the oracle line by line, and the flip
        // happens exactly once, at the call to `SetVerticalSpeed`.
        private int _steerTimer;
        private float _steerDx, _steerDy;      // AS3 aiDx / aiDy, Y down-positive
        private float _steerDistance;          // AS3 aiRasst
        private float _steerSpeed;             // AS3 maxSpeed for the current roll
        private float _spriteWalkSpeed, _spriteRunSpeed;
        private bool _spriteSpeedsRolled;

        private int _vortexTimer;
        private int _vortexSpok;               // AS3 aiSpok (Unit.as:360, declared 0)
        private int _vortexSteerState;         // AS3 aiState, local to control(): 0 idle, 1 chase, 2 spool
        private float _vortexCelX, _vortexCelY;   // AS3 celX / celY, Y down-positive
        private float _vortexSpdX, _vortexSpdY;   // AS3 spd.x / spd.y
        private float _vortexWalkSpeed, _vortexRunSpeed;
        private bool _vortexSpeedsReady;

        /// <summary>AS3 <c>Unit.maxSpok</c> (<c>Unit.as:362</c>, declared <c>30</c>).</summary>
        private const int VortexMaxSpok = 30;

        // в”Ђв”Ђ Bespoke small-robot state (UnitSpriteBot / UnitRoller / UnitMsp) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private bool _spriteBotHostile;

        private bool _rollerInitialized;
        private int _rollerTimer;
        private int _rollerSpok;
        private float _rollerDx;
        private int _rollerFrame = 1;
        private int _rollerTurnX;
        private float _rollerRollDr;
        private float _rollerRotationDeg;

        private bool _mspInitialized;
        private bool _mspMountResolved;
        private int _mspCep;
        private bool _mspFixed;
        private int _mspState;
        private int _mspTimer = -1;
        private int _mspSpok;
        private int _mspNapr = 1;
        private int _mspVNapr;
        private int _mspTTurn = RobotMovementRules.WallTurnDefaultTicks;
        private bool _mspDropThrough;
        private float _mspDx;

        private float _vortexSpinBr;

        // в”Ђв”Ђ UnitDron state (UnitDron.as:47-354) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // The oracle's `tr`, `walkSpeed`/`runSpeed`, `aiState`/`aiTCh`/`aiSpok`, `stuk`,
        // `t_float`/`floatX`/`floatY`, `atkRasst`, `celX`/`celY` and the deflection cooldown
        // `t_krut`. `_droneCelX`/`_droneCelY` are kept in AS3's y-down pixel frame so every `cel`
        // expression in `TickDrone` reads as it does in the oracle; the single Y flip happens where
        // an impulse is handed to the controller.
        private bool _droneInitialized;
        private int _droneTr;
        private bool _droneAggressive;
        private float _droneWalkSpeed, _droneRunSpeed;
        private float _droneAccel;
        private int _droneAiState;
        private int _droneTimer;
        private int _droneSpok;
        private int _droneStuk;
        private float _droneCelX, _droneCelY;
        private float _droneAtkRasst;
        private float _droneFloatT;
        private int _droneTKrut;
        private float _droneBr;
        private bool _droneDisVisible;
        private float _droneDisAlpha;
        private float _droneDisRotationDeg;
        private int _droneDisFrame = 1;

        public bool IsMountedFixed => _kind == RobotKind.Msp && _mspFixed;
        public int MspMountSide => _mspCep;
        public int MspState => _mspState;
        public bool SpriteBotHostile => _spriteBotHostile;
        public int RollerVisualFrame => _rollerFrame;

        /// <summary>This drone's AS3 <c>tr</c> (1, 2, 3 or 100 for <c>dront</c>).</summary>
        public int DroneVariant => _droneTr;
        /// <summary><c>aiAgr</c> вЂ” true for <c>dron2</c> and <c>dront</c> (<c>UnitDron.as:72-81</c>).</summary>
        public bool DroneAggressive => _droneAggressive;
        /// <summary>AS3 <c>aiState</c> вЂ” 0 idle, 1 aggro, 2 investigate, 3 retreat.</summary>
        public int DroneAiState => _droneAiState;
        /// <summary>AS3 <c>aiTCh</c> вЂ” the 100..199 re-roll countdown (or 3 after <c>alarma()</c>).</summary>
        public int DroneTimer => _droneTimer;
        /// <summary>AS3 <c>aiSpok</c> вЂ” the drone's own awareness budget (0..40).</summary>
        public int DroneSpok => _droneSpok;
        /// <summary>AS3 <c>t_krut</c> вЂ” remaining 45-tick bullet-deflection immunity.</summary>
        public int DroneTKrut => _droneTKrut;
        public float DroneWalkSpeed => _droneWalkSpeed;
        public float DroneRunSpeed => _droneRunSpeed;
        public float DroneCelX => _droneCelX;
        public float DroneCelY => _droneCelY;
        public float DroneAttackDistanceSq => _droneAtkRasst;
        public float DroneLeanAngle => _droneBr;
        public bool DroneDisSpinnerVisible => _droneDisVisible;
        public float DroneDisSpinnerAlpha => _droneDisAlpha;
        public float DroneDisSpinnerRotationDegrees => _droneDisRotationDeg;
        public int DroneDisSpinnerFrame => _droneDisFrame;

        /// <summary>
        /// <c>maxSpeed</c> as <c>UnitDron.control()</c> leaves it for this tick вЂ” <c>walkSpeed</c> in
        /// the idle state, <c>runSpeed</c> everywhere else (<c>UnitDron.as:269-276</c>). The
        /// controller's <see cref="RobotController.ApplyFlightBrakeCore"/> reads this so the drone's
        /// <c>forces()</c> clamp uses the state's real cap instead of the row's walking speed.
        /// </summary>
        public float DroneMaxSpeedPixelsPerFrame
        {
            get
            {
                EnsureDroneInitialized();
                return DroneRules.MaxSpeedForState(_droneWalkSpeed, _droneRunSpeed, _droneAiState);
            }
        }


        public RobotKind Kind { get => _kind; set => _kind = value; }
        public RobotSecondaryKind SecondaryKind { get => _secondaryKind; set => _secondaryKind = value; }
        public RobotAirFamily AirFamily => _airFamily;
        public int FamilyState => _familyState;

        /// <summary>
        /// This unit as a <see cref="RobotController"/> вЂ” the holder of the rolled weapon and its mount.
        /// <c>_controller</c> is typed <c>UnitController</c> on <see cref="EnemyBrain"/>, so the weapon
        /// half needs the cast; null means the brain is attached to something that is not a robot.
        /// </summary>
        protected RobotController RobotCtrl => _controller as RobotController;

        /// <summary>
        /// The port-only stop-and-swing <see cref="EnemyAIState.Attack"/> state is not a robot
        /// behaviour: AS3's <c>UnitAIRobot</c> walks at <c>celX</c> and fires on the move
        /// (<c>UnitAIRobot.as:433-493</c>, <c>:490-493</c>). The bespoke small robots keep whatever
        /// they had; <c>_kind == RobotKind.Standard</c> with no <c>UnitAIRobot</c> definition (a bare
        /// fixture) keeps the old answer too.
        /// </summary>
        protected override bool StopsToAttack => _kind == RobotKind.Standard && !_isAirRobotFamily;

        /// <summary>
        /// <c>UnitAIRobot.as:452-461</c> вЂ” a robot walks doors open, on the same
        /// <c>pumpObj.lock == 0 &amp;&amp; active &amp;&amp; action == 1</c> gate as the raider. Note the
        /// oracle uses <c>== 0</c> here where the raider uses <c>&lt;= 0</c>; both are "unlocked", and
        /// the shared port test (<c>lockValue &gt; 0</c> refuses) is the weaker of the two, which can only
        /// ever open a door the robot would not have вЂ” never the reverse.
        /// </summary>
        protected override bool CanOpenDoors =>
            _controller != null && _controller.Definition != null
            && UnitArchetypeRules.UsesRobotAiFamily(_controller.Definition.id);

        protected override void Awake()
        {
            base.Awake();
            ApplyDefinitionTuning();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            ApplyDefinitionTuning();
            if (_kind == RobotKind.Msp && !_mspMountResolved && EffectiveTileQuery != null) TryResolveMspMount();
            if (_spriteBotHostile) _sensors.VisionPower = RobotSmallRobotRules.SpriteBotHostileVisionPower;
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyDefinitionTuning();
            if (_spriteBotHostile) _sensors.VisionPower = RobotSmallRobotRules.SpriteBotHostileVisionPower;
        }

        public override void OnPlacementApplied(UnitInstance placement)
        {
            base.OnPlacementApplied(placement);

            if (_spriteBotHostile) _sensors.VisionPower = RobotSmallRobotRules.SpriteBotHostileVisionPower;
            if (_kind == RobotKind.Msp && !_mspMountResolved && EffectiveTileQuery != null) TryResolveMspMount();

            if (!_isAirRobotFamily) return;

            // AS3 initialises `aiNapr = storona` in the constructor (Unit.as:612, UnitAIRobot.as:57)
            // and `setHero` raises `kol_port` to 20 for hero == 1 (UnitAIRobot.as:61-68). The
            // placement is what carries the facing and the hero tier, so both are re-read here.
            _aiNapr = _blackboard.FacingDirection >= 0 ? 1 : -1;
            _kolPort = RobotTeleportRules.ChargesForHeroTier(_controller != null ? _controller.HeroTier : 0);
        }

        protected virtual void ApplyDefinitionTuning()
        {
            if (_controller == null || _controller.Definition == null) return;
            UnitDefinition def = _controller.Definition;

            // The kind the deleted leaf controllers used to stamp in their Awake вЂ” resolved from the
            // unit id the spawner composed, like every other class fact. See UnitArchetypeRules.
            _kind = UnitArchetypeRules.RobotKindFor(def.id);
            _secondaryKind = UnitArchetypeRules.RobotSecondaryKindFor(def.id);

            _airFamily = ResolveAirRobotFamily(def.id);
            _isAirRobotFamily = _airFamily != RobotAirFamily.None;

            float spd = def.moveSpeed > 0 ? def.moveSpeed : 2f;

            if (_isAirRobotFamily)
            {
                // AS3 ratios, read off each `extends UnitAIRobot` constructor:
                //   UnitRobobrain.as:16-18 вЂ” walk = maxSpeed, run = maxSpeed*2, sit = maxSpeed
                //   UnitProtect.as:21-23   вЂ” walk = maxSpeed, sit = maxSpeed,   run = maxSpeed*3
                //   UnitGutsy.as:23-25     вЂ” walk = maxSpeed, run = maxSpeed*2, sit = maxSpeed*0.8
                //   UnitSentinel.as:23-25  вЂ” walk = maxSpeed, sit = maxSpeed,   run = maxSpeed*2
                //   UnitEqd.as:15-17       вЂ” walk = maxSpeed, sit = maxSpeed*0.35, run = maxSpeed*2.5
                // `control()` (:303-311) picks `sitSpeed` for aiState 0/1, `runSpeed` for aiState 2
                // (alert/investigate), and walks at `walkSpeed` in the combat states 3/4.
                float sitRatio;
                float runRatio;
                switch (_airFamily)
                {
                    case RobotAirFamily.Protect:  sitRatio = 1f;    runRatio = 3f;   break;
                    case RobotAirFamily.Gutsy:    sitRatio = 0.8f;  runRatio = 2f;   break;
                    case RobotAirFamily.Sentinel: sitRatio = 1f;    runRatio = 2f;   break;
                    case RobotAirFamily.Eqd:      sitRatio = 0.35f; runRatio = 2.5f; break;
                    default: /* Robobrain */      sitRatio = 1f;    runRatio = 2f;   break;
                }

                _patrolSpeed = spd * sitRatio;  // sitSpeed
                _chaseSpeed = spd;              // walkSpeed
                _alertSpeed = spd * runRatio;   // runSpeed
                _aiDist = def.aiDistance > 0 ? def.aiDistance : 1000f;
            }
            else if (_kind == RobotKind.Roller || _kind == RobotKind.Msp)
            {
                // UnitRoller.as:59 вЂ” `walkSpeed = sitSpeed = runSpeed = maxSpeed` (11).
                // UnitMsp moves at maxSpeed with its own accel; no subclass speed ratio.
                _patrolSpeed = spd;
                _chaseSpeed = spd;
                _alertSpeed = spd;

                if (def.detectionDistance > 0)
                {
                    _combatRangePixels = def.detectionDistance;
                }
            }
            else
            {
                _patrolSpeed = spd;
                _chaseSpeed = spd * 1.8f;
                _alertSpeed = spd * 1.2f;

                if (def.detectionDistance > 0)
                {
                    _combatRangePixels = def.detectionDistance;
                }
            }

            if (_kind == RobotKind.Msp)
            {
                _isDormant = true;
            }

            if (_kind == RobotKind.SpriteBot && !_spriteBotHostile
                && _animator != null
                && _animator.SheetCellCount > RobotSmallRobotRules.SpriteBotCalmCell)
            {
                _animator.SetForcedCell(RobotSmallRobotRules.SpriteBotCalmCell);
            }

            if (_kind == RobotKind.Drone)
            {
                // UnitDron.as:65-66, 72-81 вЂ” `walkSpeed = maxSpeed; runSpeed = maxSpeed * 3;` and
                // `aiAgr = true` for `tr == 2` and `tr == 100`. `TickDrone` switches between the two
                // on `aiState` instead of the generic `_chaseSpeed` / `_alertSpeed` (which stay
                // untouched so `EnemyBrain`'s legacy ratio fields remain a bespoke-robot negative
                // control; the drone no longer runs the generic state machine).
                _droneWalkSpeed = DroneRules.WalkSpeed(spd);
                _droneRunSpeed = DroneRules.RunSpeed(_droneWalkSpeed);
                _droneAccel = def.acceleration > 0f ? def.acceleration : 2f;
                _droneTr = RobotCtrl != null ? RobotCtrl.VariantTr : 0;
                if (_droneTr <= 0) _droneTr = DroneRules.VariantFor(def.id);
                _droneAggressive = DroneRules.IsAggressive(_droneTr);
                EnsureDroneInitialized();
            }

            if (_isAirRobotFamily)
            {
                _aiNapr = _controller.FacingDirection >= 0 ? 1 : -1;
                _aiTTurn = RobotMovementRules.WallTurnDefaultTicks;
                _tPort = 0;
                _dropThrough = false;
                _portAmbush = false;
                _kolPort = RobotTeleportRules.ChargesForHeroTier(_controller.HeroTier);

                switch (_airFamily)
                {
                    case RobotAirFamily.Protect:
                    case RobotAirFamily.Sentinel:
                    case RobotAirFamily.Eqd:
                        _jumpFuel = RobotMovementRules.JumpFuelInitial;
                        break;
                    default:
                        _jumpFuel = 0;
                        break;
                }
            }
        }

        private static RobotAirFamily ResolveAirRobotFamily(string id)
        {
            if (string.IsNullOrEmpty(id) || !UnitArchetypeRules.UsesRobotAiFamily(id))
            {
                return RobotAirFamily.None;
            }

            if (id.StartsWith("protect", StringComparison.Ordinal)) return RobotAirFamily.Protect;
            if (id.StartsWith("gutsy", StringComparison.Ordinal)) return RobotAirFamily.Gutsy;
            if (id.StartsWith("sentinel", StringComparison.Ordinal)) return RobotAirFamily.Sentinel;
            if (id == "eqd") return RobotAirFamily.Eqd;
            return RobotAirFamily.Robobrain;
        }

        /// <summary>
        /// AS3 <c>Unit.budilo(param1 = 500)</c> (<c>Unit.as:4271-4296</c>), plus
        /// <c>UnitAIRobot.budilo</c>'s <c>loc.robocellActivate()</c> (<c>UnitAIRobot.as:128-132</c>).
        ///
        /// <para><b>Three rules the old override got wrong.</b> (1) The shouter must never alert
        /// <i>itself</i> вЂ” the loop's first guard is <c>_loc2_ != this</c> (<c>:4279</c>); the old
        /// version had no such skip and kicked itself out of <c>CombatChase</c> back into
        /// <c>Alert</c>. (2) Only the shouter's own faction is reached
        /// (<c>_loc2_.fraction == this.fraction</c>) вЂ” the old version woke every robot in the
        /// radius, including enemy-faction ones. (3) Every same-faction unit is notified, not just
        /// <c>RobotController</c>s: turrets and other <c>EnemyBrain</c>s hear a robot's shout too.</para>
        ///
        /// <para><b>The distance gate has two arms</b> (<c>:4283-4293</c>): when both sides are
        /// robots the test is a plain <c>distВІ &lt; radiusВІ</c> (no <c>ear</c> factor вЂ” every small
        /// robot authors <c>ear='0'</c>, so the ear-scaled arm could never reach them), and
        /// otherwise it is <c>distВІ &lt; radiusВІ Г— receiver.earВІ</c>. The robot arm hands over the
        /// shouter's <c>celX</c>/<c>celY</c> вЂ” the target or last-known point вЂ” with no noise; the
        /// ear-scaled arm hands over the shouter's position with the oracle's В±125 px jitter.</para>
        /// </summary>
        protected override void Budilo(float radius = NoiseMath.DefaultAlarmRadius)
        {
            if (_suppressAlarmShout)
            {
                return;
            }

            if (_controller == null || radius <= 0f)
            {
                return;
            }

            // AS3 `Unit.budilo` first line is `this.makeNoise(this.noiseRun * 1.2)`
            // (Unit.as:4276) вЂ” the unit's OWN run noise, not the 200 default. Robots author
            // `<vis noise='500'/>`, so the shout carries 600 px, not 240. Using the default here
            // made a robot's alarm call quieter than its own footsteps.
            _controller.MakeNoise(Mathf.RoundToInt(_controller.NoiseRun * AlarmNoiseMultiplier), true);

            FactionType faction = _controller.Faction;
            bool shouterIsRobot = _controller.IsMechanical;
            Vector2 selfPx = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel;
            Vector2 alertPx = GetCelPositionPixels();

            IReadOnlyList<UnitController> units = LiveUnits();
            for (int i = 0; i < units.Count; i++)
            {
                UnitController other = units[i];
                if (other == null || ReferenceEquals(other, _controller)) continue;
                if (!other.IsAlive || other.Faction != faction) continue;

                Vector2 otherPx = (Vector2)other.transform.position * TileQueryConstants.UnitToPixel;
                float distSq = (otherPx - selfPx).sqrMagnitude;

                if (shouterIsRobot && other.IsMechanical)
                {
                    if (distSq >= radius * radius) continue;

                    other.Alarma(alertPx.x, alertPx.y);
                }
                else
                {
                    float reach = radius * other.Ear;
                    if (reach <= 0f || distSq >= reach * reach) continue;

                    NoiseMath.NoiseOffset jitter = NoiseMath.RandomisedOffset(
                        NoiseMath.UnitAlarmSpreadPixels,
                        UnityEngine.Random.value,
                        UnityEngine.Random.value);

                    other.Alarma(alertPx.x + jitter.X, alertPx.y + jitter.Y);
                }
            }

            // AS3 `UnitAIRobot.budilo` (<c>UnitAIRobot.as:128-132</c>): `super.budilo(param1);` then
            // `loc.robocellActivate();` вЂ” every still-armed robocell in the room wakes up and ejects a
            // robot. Runs after the shout's own same-faction sweep, so the newly created robots do not
            // receive this shout (the oracle's order: createUnit only calls `emergence(30)` + `step()`).
            if (_controller.Room != null)
            {
                RobocellNetwork.ActivateRoom(_controller.Room);
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.alarma</c> (<c>UnitAIRobot.as:134-143</c>): only a robot caught
        /// <b>unaware</b> (<c>sost == 1 &amp;&amp; aiState &lt;= 1</c>) is roused вЂ” it sets
        /// <c>aiSpok = maxSpok + 10</c> (400 ticks), enters <c>aiState = 3</c> (<c>CombatChase</c>)
        /// and rolls <c>shok = floor(random * 15 + 5)</c>. <c>super.alarma</c> (<c>Unit.as:4262-4269</c>)
        /// writes the alarm point into <c>celX</c>/<c>celY</c> when there is no target.
        ///
        /// <para><c>SetState(CombatChase)</c> from <c>Idle</c>/<c>Patrol</c> already assigns the
        /// 5..19 stagger through <see cref="EnemyBrain.SetState"/>, so the draw is not repeated
        /// here. The bespoke small robots keep their own <c>alarma</c> overrides (Tasks 4вЂ“5).</para>
        /// </summary>
        public override void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
            if (!_isAirRobotFamily)
            {
                if (_kind == RobotKind.Drone && _controller != null && _controller.IsAlive
                    && sourceX > 0f && sourceY > 0f && _blackboard.TargetUnit == null)
                {
                    // AS3 `Unit.alarma` (`Unit.as:4262-4269`) вЂ” writes celX/celY when there is no
                    // celUnit. `Alarma` receives port y-up pixels; `_droneCel*` is AS3 y-down, so
                    // the Y flip happens once here.
                    EnsureDroneInitialized();
                    _droneCelX = sourceX;
                    _droneCelY = -sourceY;
                }

                base.Alarma(sourceX, sourceY);
                ReactToAlarmOrDamage();
                if (_kind == RobotKind.SpriteBot) _steerTimer = 3;
                return;
            }

            if (_controller == null || !_controller.IsAlive)
            {
                return;
            }

            if (_currentState != EnemyAIState.Idle && _currentState != EnemyAIState.Patrol)
            {
                return;
            }

            if (sourceX > 0f && sourceY > 0f && _blackboard.TargetUnit == null)
            {
                _blackboard.LastKnownTargetPosition = new Vector2(sourceX, sourceY);
                _blackboard.HasLastKnownTargetPosition = true;
            }

            _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            EnterCombatChaseWithoutShout();
        }

        /// <summary>
        /// AS3 <c>alarma()</c>'s promotion is silent: <c>aiState = 3</c> only, no <c>budilo()</c>.
        /// The shared <see cref="EnemyBrain.SetState"/> shouts when it promotes from
        /// <c>Idle</c>/<c>Patrol</c> (and <see cref="SetState"/> adds the <c>Alert</c> arm), so the
        /// alarm path brackets the call with <see cref="_suppressAlarmShout"/>.
        /// </summary>
        private void EnterCombatChaseWithoutShout()
        {
            _suppressAlarmShout = true;
            try
            {
                SetState(EnemyAIState.CombatChase);
            }
            finally
            {
                _suppressAlarmShout = false;
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.damage</c> (<c>UnitAIRobot.as:116-126</c>) followed by
        /// <c>Unit.damage()</c>'s trailing <c>this.alarma()</c> (<c>Unit.as:3985-3988</c>): a robot
        /// hit while unaware calls <c>budilo()</c> and then <c>alarma()</c>, which promotes it into
        /// the chase with a full 400-tick awareness budget and a 5..19 stagger. A robot already
        /// searching or chasing ignores the hit exactly as <c>alarma()</c>'s <c>aiState &lt;= 1</c>
        /// gate says.
        /// </summary>
        public override void OnDamaged(float amount, Vector2 damageSourcePx)
        {
            if (PFE.Core.SimAuthorityContext.IsHostPeer)
            {
                _replicatedEvents ^= SimUnitState.RobotEventHit;
            }

            if (!_isAirRobotFamily)
            {
                base.OnDamaged(amount, damageSourcePx);
                ReactToAlarmOrDamage();
                return;
            }

            if (_controller == null || !_controller.IsAlive || _currentState == EnemyAIState.Dead)
            {
                return;
            }

            if (_currentState != EnemyAIState.Idle && _currentState != EnemyAIState.Patrol)
            {
                return;
            }

            // `UnitAIRobot.damage()`'s own budilo() вЂ” one shout, then the silent alarma promotion.
            Budilo();

            _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            EnterCombatChaseWithoutShout();
        }

        /// <summary>
        /// The bespoke small robots' <c>alarma</c>/<c>damage</c> reactions:
        /// <c>UnitSpriteBot.alarma:72-80</c> (<c>zlo(); aiTCh = 3;</c>), <c>UnitVortex.alarma:85-93</c>
        /// (<c>aiState = 2; aiTCh = 3;</c>), <c>UnitDron.alarma</c> (<c>UnitDron.as:142-150</c> вЂ”
        /// <c>if(sost == 1) { aiState = 2; aiTCh = 3; }</c>) and <c>UnitMsp</c>'s dormant latch
        /// clearing.
        /// </summary>
        private void ReactToAlarmOrDamage()
        {
            if (_controller == null || !_controller.IsAlive) return;

            switch (_kind)
            {
                case RobotKind.SpriteBot:
                    EnterSpriteBotHostility();
                    _steerTimer = 3;
                    break;
                case RobotKind.Vortex:
                    _vortexSteerState = RobotSmallRobotRules.VortexAlarmState;
                    _familyState = 2;
                    _vortexTimer = RobotSmallRobotRules.VortexAlarmTimerTicks;
                    break;
                case RobotKind.Msp:
                    _isDormant = false;
                    break;
                case RobotKind.Drone:
                    // `super.alarma(...); if(sost == 1) { aiState = 2; aiTCh = 3; }`
                    // (UnitDron.as:142-150). `aiState = 2` is the investigate state вЂ” the drone
                    // sweeps to its cel at run speed for three ticks before the normal timer
                    // re-derivation.
                    EnsureDroneInitialized();
                    _droneAiState = DroneRules.AlarmState;
                    _droneTimer = DroneRules.AlarmTimerTicks;
                    break;
            }
        }

        /// <summary>
        /// The <c>UnitAIRobot</c> control loop's transition rules that the shared state machine
        /// cannot express:
        /// <list type="bullet">
        /// <item><c>ai="quiet"</c> pins a robot to its post вЂ” <see cref="UnitController.PlacementStaysPut"/>
        /// means <c>UnitAIRobot.as:204-211</c>'s <c>stroll = false</c>, so a Patrol transition is
        /// redirected to <c>Idle</c>.</item>
        /// <item><c>UnitAIRobot.as:218-223</c> вЂ” entering <c>CombatChase</c> from any non-combat state
        /// shouts <c>budilo()</c>. The base <see cref="EnemyBrain.SetState"/> only does this from
        /// <c>Idle</c>/<c>Patrol</c>, and the robot's spotted-pause promotion comes from
        /// <c>Alert</c>, so that arm is added here.</item>
        /// <item>Entering combat re-rolls the state 3/4 timer (<c>UnitAIRobot.as:224-244</c>).</item>
        /// </list>
        /// </summary>
        public override void SetState(EnemyAIState newState)
        {
            if (newState == EnemyAIState.Patrol && _controller != null && _controller.PlacementStaysPut)
            {
                newState = EnemyAIState.Idle;
            }

            EnemyAIState previous = _currentState;
            base.SetState(newState);

            if (newState == EnemyAIState.CombatChase && previous != EnemyAIState.CombatChase)
            {
                if (_isAirRobotFamily)
                {
                    _aiTCh = RerollAirRobotCombatState();
                    _portAmbush = false;
                }

                if (previous == EnemyAIState.Alert)
                {
                    Budilo();
                }
            }

            if (_isAirRobotFamily)
            {
                // `if(aiState <= 1) aiTCh = rand*50+40; else if(aiState == 4) rand*10+10; else
                // rand*100+100;` (UnitAIRobot.as:233-244): a fresh Alert (state 2) gets the long
                // 100..199 timer whose `% 15 == 1` phase drives the traversal block.
                if (newState == EnemyAIState.Alert && previous != EnemyAIState.Alert)
                {
                    _aiTCh = UnityEngine.Random.Range(100, 200);
                }

                if (newState == EnemyAIState.Idle || newState == EnemyAIState.Patrol)
                {
                    // `this.kol_port = 5` when the calm branch resets (UnitAIRobot.as:212).
                    if (previous == EnemyAIState.Alert || previous == EnemyAIState.CombatChase)
                    {
                        _kolPort = RobotTeleportRules.ChargesForHeroTier(
                            _controller != null ? _controller.HeroTier : 0);
                    }

                    _dropThrough = false;
                    _portAmbush = false;
                }
                else if (newState == EnemyAIState.Dead)
                {
                    _dropThrough = false;
                    _portAmbush = false;
                }
            }
        }

        /// <summary>
        /// AS3 <c>if(World.w.enemyAct &gt; 1)</c> wraps the whole sensing cadence
        /// (<c>UnitAIRobot.as:246</c>). The port's <see cref="UpdatePerception"/> timers still run
        /// вЂ” they are outside the cadence in the oracle too вЂ” but no target is sampled below the
        /// cadence tier.
        /// </summary>
        protected override void UpdateSenses(int tickIndex)
        {
            if (!EnemyActivity.RunsCadence)
            {
                return;
            }

            base.UpdateSenses(tickIndex);
        }

        public override void SimTick(int tickIndex)
        {
            // Host-authority gate: a joined client mirrors robots from the snapshot; running the
            // decision half locally would duplicate every spawn, alarm, explosion and teleport.
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            // AS3 UnitAIRobot.control() (:145-160): the levitation panic sits before the freeze and
            // stun gates, so a lifted robot is roused even while the rest of the AI is frozen.
            UpdateLevitationPanic();

            // `if(this.t_port > 0) --this.t_port;` (:167-170) sits above the `enemyAct <= 0` freeze
            // gate and the stun block, so the teleport cooldown drains in both.
            if (_controller != null && _controller.IsAlive && !IsReplicatedMirror && _tPort > 0)
            {
                _tPort--;
            }

            // `if(aiTCh > 0) --aiTCh` sits AFTER the `enemyAct <= 0` freeze gate and the stun block
            // (:173-182), so a frozen (or stunned) robot's timer does not drain.
            if (_controller != null && _controller.IsAlive && !IsReplicatedMirror &&
                !EnemyActivity.IsFrozen && !_controller.IsStunned && _aiTCh > 0)
            {
                _aiTCh--;
            }

            // `if(this.isPort && isPlav && this.t_port <= 0) this.actPort(celUnit == null);`
            // (UnitAIRobot.as:312-315): a submerged Eqd blinks out of the water with its cooldown
            // elapsed. Runs before the state branch, like the oracle's line above it.
            if (_isAirRobotFamily && _airFamily == RobotAirFamily.Eqd &&
                _controller != null && _controller.IsAlive && !IsReplicatedMirror &&
                !EnemyActivity.IsFrozen && _tPort <= 0 && _controller.IsFullySubmerged)
            {
                TryActPort(_blackboard.TargetUnit == null, tickIndex);
            }

            // Release last tick's trigger before the state machine runs, exactly as the ArmedShooter
            // brain does and for the same reason: `EnemyWeaponMount` latches `_firing` until it is told
            // otherwise, so a robot that loses its target would keep shooting while it walks away.
            // `ExecuteAttackAction` re-arms this within the same tick, before `base.SimTick` ends in
            // `TickWeaponMounts`.
            SetWeaponTrigger(false);
            ReleaseSecondaryTrigger();

            // The bespoke `extends Unit` robots вЂ” `UnitDron`, `UnitSpriteBot`, `UnitVortex`,
            // `UnitRoller`/`UnitRoller2` and `UnitMsp` вЂ” each REPLACE `control()` outright; none of
            // them runs the base state machine. `UnitDron.control()` is `UnitDron.as:183-317`.
            if (_kind == RobotKind.SpriteBot || _kind == RobotKind.Vortex
                || _kind == RobotKind.Roller || _kind == RobotKind.Drone
                || _kind == RobotKind.Msp)
            {
                SimTickSmallRobot(tickIndex);
                return;
            }

            base.SimTick(tickIndex);

            if (_controller != null && _controller.IsAlive)
            {
                // AS3 maintains `celX`/`celY` every control() frame (:289-302, :482-485) and every
                // Weapon.actions() reads it вЂ” so the barrel tracks between bursts, not only on the
                // ticks the trigger is held. A frozen AI keeps its last published `cel` (:173-178).
                if (!IsReplicatedMirror && !EnemyActivity.IsFrozen)
                {
                    UpdateWeaponAim();
                }

                if (_isAirRobotFamily && !IsReplicatedMirror && !EnemyActivity.IsFrozen)
                {
                    UpdateAirRobotDropThrough();
                    UpdateRobotFootsteps();
                }
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.control()</c> (<c>UnitAIRobot.as:151-160</c>):
        /// <code>
        /// if(levit) {
        ///    if(aiState &lt;= 1) { shok = 15; aiState = 3; this.budilo(); }
        ///    replic("levit");
        /// }
        /// </code>
        /// The panic is roused through the alarm path so the chase has a budget to run on; the
        /// explicit 15-tick stagger is the oracle's assignment (not the 5..19 alarm roll).
        /// </summary>
        private void UpdateLevitationPanic()
        {
            if (!_isAirRobotFamily || IsReplicatedMirror) return;
            if (_controller == null || !_controller.IsAlive || !_controller.IsLevitated) return;

            if (_currentState == EnemyAIState.Idle || _currentState == EnemyAIState.Patrol)
            {
                // AS3 `if(aiState <= 1) { shok = 15; aiState = 3; this.budilo(); }` вЂ” note the
                // stagger is assigned (15) rather than rolled, and the shout happens once.
                _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
                EnterCombatChaseWithoutShout();
                _blackboard.ShockTimerTicks = StaggerMath.LevitationTicks;
                Budilo();
            }

            _controller.TryReplic(ReplicKind.Levit);
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.control()</c>'s combat re-roll (<c>:224-244</c>):
        /// <code>
        /// if(aiSpok &gt;= maxSpok + 2 &amp;&amp; celDXВІ + celDYВІ &lt; aiDistВІ)
        ///    aiState = isrnd(0.3) ? 3 : 4;   // 30% long chase, 70% short chase
        /// else aiState = 3;
        /// aiTCh = aiState == 4 ? rand*10 + 10 : rand*100 + 100;
        /// </code>
        /// State 4 is the short-chase re-roll вЂ” both states are <see cref="EnemyAIState.CombatChase"/>
        /// in the port, and <c>_familyState</c> carries 3 vs 4.
        /// </summary>
        private int RerollAirRobotCombatState()
        {
            bool shortChase = false;

            if (_blackboard.AlertTimerTicks >= EnemyAwarenessMath.ShortChaseBandTicks)
            {
                Vector2 celPx = GetCelPositionPixels();
                Vector2 selfCentrePx = EnemySensors.GetUnitCenterPixels(_controller);
                if ((celPx - selfCentrePx).sqrMagnitude < _aiDist * _aiDist)
                {
                    shortChase = UnityEngine.Random.value >= 0.3f;
                }
            }

            _familyState = shortChase ? 4 : 3;
            return shortChase
                ? UnityEngine.Random.Range(10, 20)
                : UnityEngine.Random.Range(100, 200);
        }

        /// <summary>
        /// The oracle's <c>celX</c>/<c>celY</c> as a pixel point: the live target's aim point
        /// (<see cref="EnemySensors.GetUnitAimPixels"/>) when there is one, else the last known
        /// position, else this unit's own feet. Used by <see cref="Budilo"/> for the robot network's
        /// relayed alarm and by the short-chase distance test.
        /// </summary>
        private Vector2 GetCelPositionPixels()
        {
            if (_blackboard.TargetUnit != null)
            {
                return EnemySensors.GetUnitAimPixels(_blackboard.TargetUnit);
            }

            // A sighting's last-known point is the newer cel; a sound commit without one sets
            // `celX`/`celY` to the heard point (`UnitAIRobot.as:271-273`), and an alarm sets it to
            // the alarm source through `Alarma`. The own feet are the final fallback.
            if (_blackboard.HasLastKnownTargetPosition)
            {
                return _blackboard.LastKnownTargetPosition;
            }

            if (_blackboard.HasHeardNoise)
            {
                return _blackboard.LastHeardNoisePosition;
            }

            if (_controller != null)
            {
                // AS3 `setCel()`'s default (:4729-4730): celX = X, celY = Y - scY / 2 (body mid),
                // which in the port's y-up pixels is the feet plus half the sprite height.
                return (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                       + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            }

            return Vector2.zero;
        }

        /// <summary>The <c>cel</c> aim point in Unity world units, or own position when nothing is known.</summary>
        private Vector2 ResolveAimWorldPoint()
        {
            if (_blackboard.TargetUnit != null)
            {
                return EnemySensors.GetUnitAimWorld(_blackboard.TargetUnit);
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                return _blackboard.LastKnownTargetPosition * TileQueryConstants.PixelToUnit;
            }

            return _blackboard.LastHeardNoisePosition * TileQueryConstants.PixelToUnit;
        }

        /// <summary>
        /// AS3 <c>UnitSpriteBot.control()</c> (<c>UnitSpriteBot.as:96-176</c>) вЂ” the erratic 2-D
        /// wander that makes a spritebot dart instead of hover.
        ///
        /// <para><b>The shape.</b> A roll happens only when <c>aiTCh</c> expires; between rolls the
        /// unit coasts on the velocity that roll produced. Each roll picks a speed and a heading:</para>
        /// <list type="bullet">
        /// <item><description>with a target: <c>runSpeed * (rand*0.6 + 0.7)</c> вЂ” 0.7Г— to 1.3Г— run вЂ”
        /// and a re-roll every 20-69 ticks;</description></item>
        /// <item><description>without one: <c>walkSpeed * (rand + 0.5)</c> вЂ” 0.5Г— to 1.5Г— walk вЂ” and a
        /// re-roll every 30-179 ticks.</description></item>
        /// </list>
        ///
        /// <para><b>Then the heading, and the counter-intuitive part.</b> <c>aiRasst</c> is set to the
        /// distance to the target when there is one and to <b>0</b> when there is not, and the branch
        /// below tests <c>aiRasst &gt; 500</c>. So a spritebot only walks straight at its target when
        /// that target is <i>more than 500 px away</i>; inside 500 px it takes a <b>random heading</b>
        /// at run speed. That is the whole character of the unit вЂ” it orbits and jitters around the
        /// player rather than closing вЂ” and it is easy to "fix" by accident into a straight chase.
        /// The <c>setCel(X + dx*10, Y + dy*10)</c> in the no-target arm looks like a heading but is
        /// dead for direction purposes: it runs in the same block that just set <c>aiRasst = 0</c>, so
        /// the random-heading branch always wins there.</para>
        ///
        /// <para><b>Divergence, recorded.</b> The oracle writes <c>dx</c>/<c>dy</c> once per roll and
        /// lets <c>forces()</c> damp them by 0.95 per frame, so the unit decelerates between rolls.
        /// The port commands a <i>desired</i> velocity every step (the motor has no "coast"), so the
        /// coast-and-damp is not reproduced: speed stays at the rolled value until the next roll.</para>
        /// </summary>
        private void UpdateSpriteBotSteering()
        {
            EnsureSpriteSpeeds();

            bool hasTarget = _blackboard.TargetUnit != null;
            Vector2 celDelta = ComputeCelDeltaAs3(out _);
            float celDx = celDelta.x;
            float celDy = celDelta.y;

            if (_steerTimer > 0)
            {
                _steerTimer--;
            }
            else
            {
                if (hasTarget)
                {
                    _steerSpeed = _spriteRunSpeed * (UnityEngine.Random.value * 0.6f + 0.7f);
                    _steerDistance = Mathf.Sqrt(celDx * celDx + celDy * celDy);
                    // floor(rand*50) + 20
                    _steerTimer = UnityEngine.Random.Range(20, 70);
                }
                else
                {
                    _steerSpeed = _spriteWalkSpeed * (UnityEngine.Random.value + 0.5f);
                    _steerDistance = 0f;
                    // floor(rand*150) + 30
                    _steerTimer = UnityEngine.Random.Range(30, 180);
                }

                if (_steerDistance > 500f)
                {
                    _steerDx = celDx / _steerDistance;
                    _steerDy = celDy / _steerDistance;
                }
                else
                {
                    float angle = UnityEngine.Random.value * Mathf.PI * 2f;   // Math.random() * 360 degrees
                    _steerDx = Mathf.Sin(angle);
                    _steerDy = Mathf.Cos(angle);
                }
            }

            ApplyFacing(_steerDx > 0f ? 1 : -1);

            MoveHorizontal(_steerDx * _steerSpeed);
            // The one place the mirror is undone: AS3's down-positive dy becomes Unity's up-positive Y.
            SetVerticalSpeed(-_steerDy * _steerSpeed);
        }

        /// <summary>
        /// AS3's <c>celDX</c>/<c>celDY</c> (<c>Unit.as:4733-4734</c>): the signed offset from this
        /// unit's feet to the target's aim point, with <c>celDY</c> in AS3's down-positive frame
        /// measured from this unit's body <b>top</b> (<c>celY - Y + scY</c>). <paramref name="hasCelUnit"/>
        /// is false when the point comes from the last-known position rather than a live unit.
        /// </summary>
        private Vector2 ComputeCelDeltaAs3(out bool hasCelUnit)
        {
            Vector2 selfFeet = FeetPixels;
            float heightPx = (_controller != null && _controller.Stats != null && _controller.Stats.Height > 0f)
                ? _controller.Stats.Height * TileQueryConstants.UnitToPixel
                : 50f;

            Vector2 celPx;
            if (_blackboard.TargetUnit != null)
            {
                celPx = EnemySensors.GetUnitAimPixels(_blackboard.TargetUnit);
                hasCelUnit = true;
            }
            else if (_blackboard.HasLastKnownTargetPosition)
            {
                celPx = _blackboard.LastKnownTargetPosition;
                hasCelUnit = false;
            }
            else
            {
                celPx = selfFeet + new Vector2(0f, heightPx * 0.5f);
                hasCelUnit = false;
            }

            float celDx = celPx.x - selfFeet.x;
            float celDy = RobotMovementRules.CelDy(selfFeet.y, heightPx, celPx.y);
            return new Vector2(celDx, celDy);
        }

        private Vector2 FeetPixels => (Vector2)transform.position * TileQueryConstants.UnitToPixel;

        private ITileQueryService EffectiveTileQuery =>
            _tileQuery ?? (_controller != null ? _controller.TileQuery : null);

        private void SyncSmallRobotState(EnemyAIState state)
        {
            if (_currentState == EnemyAIState.Dead || _currentState == state) return;
            _currentState = state;
            (_controller as EnemyController)?.OnAIStateChanged(state);
        }

        // в”Ђв”Ђ Bespoke small-robot control loops в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private void SimTickSmallRobot(int tickIndex)
        {
            if (_currentState == EnemyAIState.Dead)
            {
                UpdateAnimation();
                return;
            }

            if (IsReplicatedMirror)
            {
                UpdateAnimation();
                return;
            }

            if (EnemyActivity.IsFrozen)
            {
                UpdateAnimation();
                TickWeapons();
                return;
            }

            if (_controller == null)
            {
                return;
            }

            if (_controller.IsStunned)
            {
                if (_kind == RobotKind.Msp)
                {
                    _mspState = 0;
                    _mspTimer = 3;
                    _familyState = 0;
                }

                // `UnitDron.control()` returns on `stun` without touching the walk (`UnitDron.as:196-199`)
                // вЂ” the flyer's residual velocity keeps coasting through `forces()`/`run()`, so the
                // drone must NOT be stopped here the way the walking small robots are.
                if (_kind != RobotKind.Drone)
                {
                    StopMovement();
                }

                UpdateAnimation();
                return;
            }

            UpdatePerception(tickIndex);

            switch (_kind)
            {
                case RobotKind.Drone:
                    TickDrone();
                    break;
                case RobotKind.SpriteBot:
                    TickSpriteBot();
                    break;
                case RobotKind.Vortex:
                    TickVortex();
                    break;
                case RobotKind.Roller:
                    TickRoller();
                    break;
                case RobotKind.Msp:
                    TickMsp();
                    break;
            }

            UpdateAnimation();
            TickWeapons();
        }

        private void TickSpriteBot()
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
            {
                EnterSpriteBotHostility();
            }

            _familyState = _spriteBotHostile ? 1 : 0;
            UpdateSpriteBotSteering();
            ExecuteAttackAction();
            SyncSmallRobotState(_spriteBotHostile ? EnemyAIState.CombatChase : EnemyAIState.Idle);
        }

        private void EnterSpriteBotHostility()
        {
            if (_spriteBotHostile || _controller == null || !_controller.IsAlive) return;

            _spriteBotHostile = true;
            _familyState = 1;
            _sensors.VisionPower = RobotSmallRobotRules.SpriteBotHostileVisionPower;

            if (_animator != null && _animator.SheetCellCount > RobotSmallRobotRules.SpriteBotHostileCell)
            {
                _animator.SetForcedCell(RobotSmallRobotRules.SpriteBotHostileCell);
            }

            SyncSmallRobotState(EnemyAIState.CombatChase);
        }

        /// <summary><c>UnitSpriteBot.setNull(true)</c> (<c>UnitSpriteBot.as:54-61</c>): frame 1, vision 0.3, calm.</summary>
        public void ResetSpriteBotHostility()
        {
            _spriteBotHostile = false;
            _familyState = 0;
            _steerTimer = UnityEngine.Random.Range(5, 55);
            _sensors.VisionPower = _controller != null
                ? _controller.VisionPower
                : RobotSmallRobotRules.SpriteBotCalmVisionPower;

            if (_animator != null && _animator.SheetCellCount > RobotSmallRobotRules.SpriteBotCalmCell)
            {
                _animator.SetForcedCell(RobotSmallRobotRules.SpriteBotCalmCell);
            }

            SyncSmallRobotState(EnemyAIState.Idle);
        }

        /// <summary>AS3 <c>Unit.setNull(reset)</c> hook for the bespoke robots' spawn/reuse reset.</summary>
        public void SetNull(bool reset = true)
        {
            SetNullCore(reset);
        }

        /// <summary>Compatibility seam for the flyer-family <c>setNull</c> hook name.</summary>
        public void ResetOnSetNull(bool full) => SetNull(full);

        void SetNullCore(bool reset)
        {
            if (!reset) return;

            switch (_kind)
            {
                case RobotKind.SpriteBot:
                    ResetSpriteBotHostility();
                    break;
                case RobotKind.Roller:
                    _familyState = 0;
                    _rollerSpok = 0;
                    _rollerDx = 0f;
                    _rollerTimer = 0;
                    _rollerFrame = 1;
                    _animator?.SetForcedCell(0);
                    break;
                case RobotKind.Msp:
                    _mspState = 0;
                    _familyState = 0;
                    _mspSpok = 0;
                    _mspDx = 0f;
                    break;
                case RobotKind.Drone:
                    ResetDroneState();
                    break;
            }
        }

        /// <summary>
        /// AS3 <c>UnitSpriteBot.as:24-26</c> вЂ” <c>maxSpeed += Math.random()*2 - 1; walkSpeed =
        /// maxSpeed; runSpeed = maxSpeed * 1.5;</c>.
        ///
        /// <para><b>Rolled once per spawn, and that is load-bearing.</b> The В±1 px/frame jitter is
        /// what stops two spritebots spawned together from moving in lockstep. Rolling it per tick
        /// would average it away; rolling it in <see cref="ApplyDefinitionTuning"/> would re-roll it
        /// every time a definition is re-assigned, which happens more than once per spawn.</para>
        /// </summary>
        private void EnsureSpriteSpeeds()
        {
            if (_spriteSpeedsRolled)
            {
                return;
            }

            float spd = (_controller != null && _controller.Stats != null && _controller.Stats.moveSpeed > 0f)
                ? _controller.Stats.moveSpeed
                : 2f;

            float baseSpeed = spd + UnityEngine.Random.value * 2f - 1f;
            _spriteWalkSpeed = baseSpeed;
            _spriteRunSpeed = baseSpeed * 1.5f;
            _spriteSpeedsRolled = true;
        }

        /// <summary>
        /// AS3 <c>UnitVortex.control()</c> (<c>UnitVortex.as:101-193</c>) вЂ” the vortex wanders on a
        /// three-state <c>aiSpok</c> charge meter rather than on a sighting.
        ///
        /// <para><b>The meter, not the player, picks the state.</b> Every 100-199 ticks
        /// <c>aiState</c> is re-derived from <c>aiSpok</c>: <c>0</c> в†’ idle (state 0), <c>&gt;=
        /// maxSpok</c> (30) в†’ aggressive (state 1), anything between в†’ spool (state 2). Only the
        /// aggressive state chases and only it attacks.</para>
        ///
        /// <para><b>What fills the meter.</b> Every 10th tick, if <c>findCel()</c> commits a target,
        /// <c>aiSpok</c> jumps to <c>maxSpok + 10</c> вЂ” i.e. one sighting pins it at aggressive for a
        /// long time. Without a target it bleeds one point per 10 ticks. That is why a vortex that has
        /// seen the player keeps charging after losing sight of them.</para>
        ///
        /// <para><b>Idle movement is a leap, not a nudge.</b> In state 0 the target cell is re-picked
        /// 400-700 px to one side and В±100 px vertically вЂ” half the time it instead picks its own
        /// mid-body and simply hangs there. The unit then <i>accelerates</i> toward it: the offset is
        /// clamped to <c>accel</c> (<c>accel/2</c> when idle) and accumulated into the velocity, so a
        /// vortex drifts and turns instead of snapping to a direction.</para>
        ///
        /// <para><b>Three oracle quirks kept as-is.</b> (1) The facing test is <c>storona = celX &gt; X
        /// ? 1 : -1</c> вЂ” it faces the <i>wander target</i>, not the player, so a charging vortex can
        /// visually face away from what it is about to hit. (2) <c>if(rasst2 &lt; 800*800) { }</c> at
        /// the top of <c>control()</c> is an empty block: the distance is computed and discarded.
        /// (3) <b><c>celX</c>/<c>celY</c> are assigned only inside <c>if(aiState == 0)</c></b>, so once
        /// a sighting pins the state to 1 the destination is <i>frozen at the last idle point</i> and
        /// the vortex keeps accelerating toward a stale coordinate. It never actually steers at the
        /// player вЂ” it only lands damage through <c>attKorp</c> when the player happens to be close.
        /// That reads like a bug and may be one, but it is what ships.</para>
        ///
        /// <para><b>Divergence, recorded.</b> The oracle writes <c>dx</c>/<c>dy</c> and damps them
        /// 0.95/frame in <c>forces()</c> once they exceed <c>maxSpeed</c>; the port's
        /// <c>SetDesired*Speed</c> assigns the velocity outright, so the physics brake never sees these
        /// values and the same <c>if(|v|ВІ &gt; maxSpeedВІ) v *= 0.95</c> is applied here instead. The
        /// steady-state speed matches; the approach curve is shorter.</para>
        /// </summary>
        private void TickVortex()
        {
            if (_controller == null) return;

            UpdateVortexSteering();
            ExecuteAttackAction();
            SyncSmallRobotState(_vortexSteerState == 1 ? EnemyAIState.CombatChase :
                                _vortexSteerState == 2 ? EnemyAIState.Alert : EnemyAIState.Idle);
        }

        private void UpdateVortexSteering()
        {
            EnsureVortexSpeeds();

            // Work in AS3's frame throughout: pixels, Y down-positive. One conversion, at the top.
            Vector2 posPx = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel;
            float selfX = posPx.x;
            float selfY = -posPx.y;

            float heightPx = (_controller.Stats != null ? _controller.Stats.Height : 0.7f)
                             * TileQueryConstants.UnitToPixel;
            float midY = selfY - heightPx * 0.5f;   // AS3 `Y - scY/2`

            if (_vortexTimer > 0)
            {
                _vortexTimer--;
            }
            else
            {
                if (_vortexSpok == 0)
                {
                    _vortexSteerState = 0;
                }
                else if (_vortexSpok >= VortexMaxSpok)
                {
                    _vortexSteerState = 1;
                }
                else
                {
                    _vortexSteerState = 2;
                }

                // floor(rand*100) + 100
                _vortexTimer = UnityEngine.Random.Range(100, 200);

                if (_vortexSteerState == 0)
                {
                    if (UnityEngine.Random.value < 0.5f)   // isrnd()
                    {
                        float side = UnityEngine.Random.value < 0.5f ? 1f : -1f;
                        _vortexCelX = selfX + (UnityEngine.Random.value * 300f + 400f) * side;
                        _vortexCelY = selfY + UnityEngine.Random.value * 200f - 100f;
                    }
                    else
                    {
                        _vortexCelX = selfX;
                        _vortexCelY = midY;
                    }
                }
            }
            _familyState = _vortexSteerState;

            // One block, one condition, as in the oracle (`:151-166`): the meter update and the
            // acceleration impulse are the same event, and the velocity is nudged on one tick in ten
            // and coasts on the other nine.
            if (_vortexTimer % 10 == 1)
            {
                if (_blackboard.TargetUnit != null)   // findCel() committed
                {
                    _vortexSpok = VortexMaxSpok + 10;
                    _vortexSteerState = 1;
                    _familyState = 1;
                    Vector2 targetAim = EnemySensors.GetUnitAimPixels(_blackboard.TargetUnit);
                    ApplyFacing(targetAim.x > posPx.x ? 1 : -1);
                }
                else if (_vortexSpok > 0)
                {
                    _vortexSpok--;
                }

                // Read AFTER the state update above, because the oracle's `norma(spd, aiState == 0 ?
                // accel/2 : accel)` is evaluated after its own `aiState = 1` assignment вЂ” a sighting
                // therefore accelerates at the full `accel` on the very tick it is made.
                float accel = (_controller.Stats != null ? _controller.Stats.Acceleration : 1.5f);
                float step = _vortexSteerState == 0 ? accel * 0.5f : accel;

                // AS3 `spd.x`/`spd.y` is a TRANSIENT offset, distinct from `dx`/`dy`, the unit's
                // accumulated velocity. Keeping them apart matters: this is an acceleration impulse,
                // not a new velocity.
                float spdX = _vortexCelX - selfX;
                float spdY = _vortexCelY - midY;
                ClampLength(ref spdX, ref spdY, step);   // AS3 `norma(spd, вЂ¦)`

                // `dx += spd.x; dy += spd.y;`
                _vortexSpdX += spdX;
                _vortexSpdY += spdY;
            }

            // Also after the block: `maxSpeed = aiState == 0 ? walkSpeed : runSpeed` sits below it in
            // the oracle too, so the tick that promotes the vortex to aggressive already uses runSpeed.
            float maxSpeed = _vortexSteerState == 0 ? _vortexWalkSpeed : _vortexRunSpeed;

            // AS3 `UnitVortex.forces()` (:42-50) вЂ” the flyer arm damps only once the speed is OVER the
            // state's ceiling: `if(dx*dx+dy*dy > maxSpeed*maxSpeed) { dx*=0.95; dy*=0.95; }`. It is not
            // an unconditional brake, and reproducing it here is required rather than optional: the
            // port's `SetDesired*Speed` assigns the velocity outright, so the physics brake that would
            // otherwise do this never sees these values.
            float speedSq = _vortexSpdX * _vortexSpdX + _vortexSpdY * _vortexSpdY;
            if (speedSq > maxSpeed * maxSpeed)
            {
                _vortexSpdX *= 0.95f;
                _vortexSpdY *= 0.95f;
            }

            ResolveVortexMotionCollisions(out int turnX, out bool hitCeiling, out bool hitFloor);

            if (turnX != 0)
            {
                int oldFacing = _controller.FacingDirection >= 0 ? 1 : -1;
                Vector2 feetPx = FeetPixels;

                _controller.EmitParticle(
                    RobotSmallRobotRules.VortexCutSparkId,
                    RobotSmallRobotRules.VortexCutSparkPosition(feetPx, oldFacing),
                    new ParticleSpec
                    {
                        Kol = UnityEngine.Random.Range(
                            RobotSmallRobotRules.VortexCutSparkMin,
                            RobotSmallRobotRules.VortexCutSparkMaxExclusive),
                        DX = _vortexSpdX,
                    });
                RobotCtrl?.Sound?.Play(RobotSmallRobotRules.VortexCutSoundId, transform.position);

                DamageVortexWallTile(oldFacing, feetPx);
                _replicatedEvents ^= SimUnitState.RobotEventVortexCut;

                _vortexSpdX = RobotSmallRobotRules.VortexWallBounceHorizontal(_vortexSpdX, turnX);
                ApplyFacing(turnX);
                _vortexTimer = 0;
            }

            if ((hitCeiling && _vortexSpdY < 0f) || (hitFloor && _vortexSpdY > 0f))
            {
                _vortexSpdY = RobotSmallRobotRules.VortexBounceVerticalVelocity(_vortexSpdY);
            }

            MoveHorizontal(_vortexSpdX);
            SetVerticalSpeed(-_vortexSpdY);

            float spinDx = _controller.VelocityPixelsPerFrame.x;
            _vortexSpinBr = RobotSmallRobotRules.StepVortexSpin(_vortexSpinBr, spinDx);
            if (_animator != null)
            {
                _animator.SetVisualRotationDegrees(RobotSmallRobotRules.VortexVisualRotationDegrees(
                    _vortexSpinBr, _controller.FacingDirection >= 0 ? 1 : -1));
            }
        }

        private void ResolveVortexMotionCollisions(out int turnX, out bool hitCeiling, out bool hitFloor)
        {
            turnX = 0;
            hitCeiling = false;
            hitFloor = false;

            if (_motor != null)
            {
                if (_motor.State.WallLeft) turnX = 1;
                else if (_motor.State.WallRight) turnX = -1;
                hitCeiling = _motor.State.HitCeiling;
                hitFloor = _motor.State.IsGrounded;
                return;
            }

            ITileQueryService query = EffectiveTileQuery;
            if (query == null || query.Room == null || _controller == null) return;

            RoomInstance room = query.Room;
            Vector2 localFeet = FeetPixels - query.OriginPixel;
            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;
            int direction = _vortexSpdX < 0f ? -1
                : (_vortexSpdX > 0f ? 1 : (_controller.FacingDirection < 0 ? -1 : 1));

            if (direction < 0 && room.IsWallAtRoomLocalPixels(
                    new Vector2(localFeet.x - widthPx * 0.5f - 2f, localFeet.y + heightPx * 0.5f)))
            {
                turnX = 1;
            }
            else if (direction > 0 && room.IsWallAtRoomLocalPixels(
                         new Vector2(localFeet.x + widthPx * 0.5f + 2f, localFeet.y + heightPx * 0.5f)))
            {
                turnX = -1;
            }

            hitCeiling = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y + heightPx + 2f));
            hitFloor = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y - 2f));
        }

        private void DamageVortexWallTile(int facing, Vector2 feetWorldPixels)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;

            ITileQueryService query = EffectiveTileQuery;
            RoomInstance room = query != null ? query.Room : null;
            if (room == null || _controller == null) return;

            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;
            Vector2 localFeet = feetWorldPixels - query.OriginPixel;
            Vector2 probeLocal = new Vector2(
                localFeet.x + facing * (widthPx * 0.5f + 4f),
                localFeet.y + heightPx * 0.5f);

            TileData tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(probeLocal));
            if (tile == null || !tile.IsDamageable()) return;

            Vector2 worldHitUnits = (probeLocal + query.OriginPixel) * TileQueryConstants.PixelToUnit;
            TileDamageApplicator.ApplyHit(
                tile,
                RobotSmallRobotRules.VortexWallDestroyPower,
                RobotSmallRobotRules.VortexWallDecal,
                room,
                room.Decals,
                worldHitUnits,
                debugSettings: null);
        }

        /// <summary>AS3 <c>Obj.norma</c> (<c>Obj.as:248-256</c>) вЂ” clamp a vector to a maximum length.</summary>
        private static void ClampLength(ref float x, ref float y, float maxLength)
        {
            float sq = x * x + y * y;
            if (sq <= maxLength * maxLength)
            {
                return;
            }

            float length = Mathf.Sqrt(sq);
            if (length <= 0f)
            {
                return;
            }

            x *= maxLength / length;
            y *= maxLength / length;
        }

        /// <summary>
        /// AS3 <c>UnitVortex.as:22-23</c> вЂ” <c>walkSpeed = maxSpeed; runSpeed = maxSpeed * 3;</c>.
        /// The port's generic <c>_chaseSpeed</c> is <c>spd * 1.8</c>, which is neither this unit's
        /// ratio nor the spritebot's 1.5, so both are derived from their own rows.
        /// </summary>
        private void EnsureVortexSpeeds()
        {
            if (_vortexSpeedsReady)
            {
                return;
            }

            float spd = (_controller != null && _controller.Stats != null && _controller.Stats.moveSpeed > 0f)
                ? _controller.Stats.moveSpeed
                : 4f;

            _vortexWalkSpeed = spd;
            _vortexRunSpeed = spd * 3f;
            _vortexSpeedsReady = true;
        }

        // в”Ђв”Ђ UnitSpriteBot.attack() (UnitSpriteBot.as:170-176) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private void ExecuteSpriteBotAttack()
        {
            if (_controller == null || !_controller.IsAlive) return;
            if (!_spriteBotHostile) return;
            if (_blackboard.TargetUnit == null) return;
            if (_blackboard.ShockTimerTicks > 0) return;
            if (EnemyActivity.Value < EnemyActivity.Full) return;

            if (UnityEngine.Random.value < RobotSmallRobotRules.SpriteBotAttackChance)
            {
                SetWeaponTrigger(true);
            }
        }

        // в”Ђв”Ђ UnitVortex.control()'s attKorp (UnitVortex.as:193-196) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private void ExecuteVortexAttack()
        {
            if (_controller == null || !_controller.IsAlive) return;
            if (_vortexSteerState != 1 && _familyState != 1) return;
            if (_blackboard.TargetUnit == null) return;
            if (_blackboard.ShockTimerTicks > 0) return;
            if (EnemyActivity.Value < EnemyActivity.Full) return;

            _controller.TryContactAttack(_blackboard.TargetUnit, RobotSmallRobotRules.VortexContactDamageScale);
        }

        // в”Ђв”Ђ UnitRoller.control() / attack() (UnitRoller.as:143-306) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private void EnsureRollerInitialized()
        {
            if (_rollerInitialized || _controller == null) return;

            _rollerInitialized = true;
            _rollerTimer = UnityEngine.Random.Range(0, 10);
            _rollerSpok = 0;
            _rollerDx = 0f;
            _rollerFrame = 1;
            _rollerTurnX = 0;
            _rollerRollDr = 0f;
            _rollerRotationDeg = UnityEngine.Random.value * 360f;
            _aiNapr = 1;
            _aiTTurn = RobotMovementRules.WallTurnDefaultTicks;
            _familyState = 0;

            ApplyFacing(1);
            if (_animator != null && _animator.SheetCellCount > 0)
            {
                _animator.SetForcedCell(0);
                _animator.SetVisualRotationDegrees(_rollerRotationDeg);
            }
        }

        private void TickRoller()
        {
            if (_controller == null) return;
            EnsureRollerInitialized();

            if (RobotSmallRobotRules.RollerDiesInWater(_controller.IsInWater, _controller.IsFullySubmerged))
            {
                KillSelf();
                return;
            }

            if (_rollerTimer > 0)
            {
                _rollerTimer--;
            }
            else
            {
                _familyState = _rollerSpok == 0 ? 0 : 1;
                _rollerTimer = UnityEngine.Random.Range(40, 90);
            }

            Vector2 cel = ComputeCelDeltaAs3(out bool hasCelUnit);
            float celDx = cel.x;
            float celDy = cel.y;

            if (EnemyActivity.Value > 1 && _rollerTimer % 10 == 1)
            {
                if (hasCelUnit)
                {
                    _rollerSpok = VortexMaxSpok;
                }
                else if (_rollerSpok > 0)
                {
                    _rollerSpok--;
                }

                _aiVNapr = RobotMovementRules.VerticalDirection(celDy);
            }

            float accel = _controller.Stats != null ? _controller.Stats.Acceleration : 0.8f;

            if (_familyState == 0)
            {
                if (_controller.IsGrounded && _controller.OverhangLeft > 0.5f && _aiNapr < 0) _rollerTurnX = 1;
                if (_controller.IsGrounded && _controller.OverhangRight > 0.5f && _aiNapr > 0) _rollerTurnX = -1;

                if (_rollerDx > 0f) _rollerDx = Mathf.Max(0f, _rollerDx - accel);
                else if (_rollerDx < 0f) _rollerDx = Mathf.Min(0f, _rollerDx + accel);
            }
            else if (_familyState == 1)
            {
                float jumpRequest = 0f;

                if (_rollerTimer % RobotMovementRules.TraversalCadenceTicks == 1)
                {
                    if (UnityEngine.Random.value < 0.9f)
                    {
                        if (celDy > RobotMovementRules.DropThroughBandPixels) _dropThrough = true;
                        if (_aiVNapr < 0 && UnityEngine.Random.value < 0.5f)
                        {
                            jumpRequest = UnityEngine.Random.value * 0.5f + 0.5f;
                        }
                    }
                    else
                    {
                        _dropThrough = false;
                        jumpRequest = 0f;
                    }

                    if (celDx > 100f)
                    {
                        _aiNapr = 1;
                        ApplyFacing(1);
                    }
                    if (celDx < -100f)
                    {
                        _aiNapr = -1;
                        ApplyFacing(-1);
                    }
                }

                float maxSpeed = _controller.Stats != null && _controller.Stats.moveSpeed > 0f
                    ? _controller.Stats.moveSpeed
                    : 11f;
                float rate = _controller.IsLevitated
                    ? (_controller.Stats != null ? _controller.Stats.levitationAcceleration : 1.6f)
                    : accel;

                if (_aiNapr == -1)
                {
                    if (_rollerDx > -maxSpeed) _rollerDx = Mathf.Max(-maxSpeed, _rollerDx - rate);
                }
                else if (_rollerDx < maxSpeed)
                {
                    _rollerDx = Mathf.Min(maxSpeed, _rollerDx + rate);
                }

                if (_controller.IsGrounded && UnityEngine.Random.value < 0.5f && _aiVNapr <= 0 &&
                    ((_aiNapr < 0 && _controller.OverhangLeft > 0.5f) ||
                     (_aiNapr > 0 && _controller.OverhangRight > 0.5f)))
                {
                    jumpRequest = 0.5f;
                }

                ResolveRollerWallCollision(out int turnX, out bool hitCeiling);
                if (turnX != 0)
                {
                    int reset = UnityEngine.Random.Range(
                        RobotMovementRules.WallTurnResetMinTicks,
                        RobotMovementRules.WallTurnResetMinTicks + RobotMovementRules.WallTurnResetSpanTicks);
                    RobotMovementRules.WallTurnResult turn = RobotMovementRules.StepWallTurn(
                        turnX, hitCeiling, _aiTTurn, UnityEngine.Random.value, reset);
                    _aiTTurn = turn.AiTTurn;
                    if (turn.Jump) jumpRequest = 1f;
                    if (turn.NewDirection != 0)
                    {
                        _aiNapr = turn.NewDirection;
                        ApplyFacing(_aiNapr);
                    }
                }
                _rollerTurnX = 0;

                if (jumpRequest > 0f)
                {
                    RollerJump(jumpRequest);
                }

                if (hasCelUnit)
                {
                    ExecuteRollerAttack();
                }
            }

            MoveHorizontal(_rollerDx);

            ITileQueryService rollerQuery = EffectiveTileQuery;
            if (rollerQuery != null && rollerQuery.Room != null)
            {
                float roomLocalFeetY = transform.position.y * TileQueryConstants.UnitToPixel - rollerQuery.OriginPixel.y;
                if (RobotMovementRules.IsNearRoomFloor(roomLocalFeetY)) _dropThrough = false;
            }
            SetDropThroughPlatforms(_dropThrough);

            UpdateRollerVisuals();
            SyncSmallRobotState(_familyState == 1 ? EnemyAIState.CombatChase : EnemyAIState.Idle);
        }

        private void ExecuteRollerAttack()
        {
            if (_controller == null || !_controller.IsAlive) return;
            if (_blackboard.TargetUnit == null) return;

            Vector2 cel = ComputeCelDeltaAs3(out bool hasCelUnit);
            if (!hasCelUnit) return;
            if (!RobotSmallRobotRules.RollerAttackWindow(cel.x, cel.y)) return;

            if (_blackboard.ShockTimerTicks <= 0)
            {
                _controller.TryContactAttack(
                    _blackboard.TargetUnit, RobotSmallRobotRules.RollerAttackDamageScale);
            }

            RollerJump(RobotSmallRobotRules.RollerPostAttackJumpForce);
        }

        private void ResolveRollerWallCollision(out int turnX, out bool hitCeiling)
        {
            turnX = _rollerTurnX;
            hitCeiling = false;

            if (_motor != null)
            {
                if (_motor.State.WallLeft) turnX = 1;
                else if (_motor.State.WallRight) turnX = -1;
                hitCeiling = _motor.State.HitCeiling;
                return;
            }

            ITileQueryService query = EffectiveTileQuery;
            if (query == null || query.Room == null || _controller == null) return;

            RoomInstance room = query.Room;
            Vector2 localFeet = FeetPixels - query.OriginPixel;
            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;
            float dir = _aiNapr >= 0 ? 1f : -1f;

            if (room.IsWallAtRoomLocalPixels(
                    new Vector2(localFeet.x + dir * (widthPx * 0.5f + 2f), localFeet.y + heightPx * 0.5f)))
            {
                turnX = _aiNapr >= 0 ? -1 : 1;
            }

            hitCeiling = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y + heightPx + 2f));
        }

        private void RollerJump(float force)
        {
            if (_controller == null || !_controller.IsGrounded) return;
            float jumpForce = _controller.Stats != null ? _controller.Stats.JumpForce : 0f;
            if (jumpForce <= 0f) return;
            JumpVertical(jumpForce * force);
        }

        private float ComputeRollerRasst2()
        {
            UnitController gg = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
            if (gg == null) gg = _blackboard.TargetUnit;
            if (gg == null || _controller == null) return -1f;

            Vector2 selfFeet = FeetPixels;
            Vector2 ggFeet = (Vector2)gg.transform.position * TileQueryConstants.UnitToPixel;
            float selfHeight = _controller.Stats != null ? _controller.Stats.Height * TileQueryConstants.UnitToPixel : 30f;
            float ggHeight = gg.Stats != null ? gg.Stats.Height * TileQueryConstants.UnitToPixel : 50f;

            float dx = ggFeet.x - selfFeet.x;
            float dy = (ggFeet.y + ggHeight * 0.75f) - (selfFeet.y + selfHeight * 0.5f);
            return dx * dx + dy * dy;
        }

        private void UpdateRollerVisuals()
        {
            float rasst2 = ComputeRollerRasst2();
            int nextFrame = RobotSmallRobotRules.RollerFrameFor(_rollerFrame, _familyState, rasst2);
            if (nextFrame != _rollerFrame)
            {
                _rollerFrame = nextFrame;
                if (_animator != null && _animator.SheetCellCount > _rollerFrame - 1)
                {
                    _animator.SetForcedCell(_rollerFrame - 1);
                }
            }

            if (_controller.IsGrounded)
            {
                _rollerRollDr = RobotSmallRobotRules.RollerRollDr(_controller.VelocityPixelsPerFrame.x);
            }

            _rollerRotationDeg += _rollerRollDr;
            if (_animator != null)
            {
                _animator.SetVisualRotationDegrees(_rollerRotationDeg);
            }
        }

        // в”Ђв”Ђ UnitMsp.control() / putLoc / animate (UnitMsp.as:15-386) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        private void EnsureMspInitialized()
        {
            if (_mspInitialized || _controller == null) return;

            _mspInitialized = true;
            _mspState = 0;
            _mspTimer = UnityEngine.Random.Range(0, 10);
            _mspSpok = 0;
            _mspNapr = _controller.FacingDirection >= 0 ? 1 : -1;
            _mspVNapr = 0;
            _mspTTurn = RobotMovementRules.WallTurnDefaultTicks;
            _mspDropThrough = false;
            _mspDx = 0f;
            _familyState = 0;
        }

        private void TryResolveMspMount()
        {
            ITileQueryService query = EffectiveTileQuery;
            if (_mspMountResolved || query == null || _controller == null) return;

            RoomInstance room = query.Room;
            if (room == null) return;

            _mspMountResolved = true;

            Vector2 feetWorld = FeetPixels;
            Vector2 localFeet = feetWorld - query.OriginPixel;
            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;

            bool airBelow = !room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y - 10f));
            bool ceiling = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y + 50f));
            bool left = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x - 40f, localFeet.y + 10f));
            bool right = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x + 40f, localFeet.y + 10f));

            RobotSmallRobotRules.MspMountResult mount = RobotSmallRobotRules.DetectMspMount(
                airBelow, ceiling, left, right, widthPx, heightPx);

            _mspCep = mount.Side;
            _mspFixed = mount.Side != RobotSmallRobotRules.MspMountNone;

            if (_mspFixed)
            {
                Vector2 newWorldPx = feetWorld + mount.OffsetPixels;
                var newPosition = new Vector3(
                    newWorldPx.x * TileQueryConstants.PixelToUnit,
                    newWorldPx.y * TileQueryConstants.PixelToUnit,
                    transform.position.z);
                transform.position = newPosition;
                if (_motor != null) _motor.SetUnityPosition(newPosition);
                _isDormant = true;
            }

            ApplyMspMountVisual();
        }

        private void ApplyMspMountVisual()
        {
            if (_animator == null) return;

            Vector2 size = _controller != null ? _controller.SpriteSizePixels : new Vector2(30f, 30f);
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;

            _animator.SetVisualOffsetPixels(
                RobotSmallRobotRules.MspMountVisualOffsetPixels(_mspCep, widthPx, heightPx));
            _animator.SetVisualRotationDegrees(
                RobotSmallRobotRules.MspMountVisualRotationUnityDegrees(_mspCep));
        }

        private void TickMsp()
        {
            if (_controller == null) return;
            EnsureMspInitialized();
            if (!_mspMountResolved) TryResolveMspMount();

            if (_controller.IsLevitated && _mspState <= 1 && _controller.IsAlive)
            {
                _blackboard.ShockTimerTicks = StaggerMath.LevitationTicks;
                _mspState = 3;
                _familyState = 3;
                _isDormant = false;
                Budilo();
            }

            if (EnemyActivity.Value <= 0) return;

            if (_mspState >= 3 && _mspCep > 0)
            {
                _mspCep = 0;
                _mspFixed = false;
                ApplyMspMountVisual();
            }

            if (_isDormant)
            {
                StopMovement();
                ApplyMspMountVisual();
                if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
                {
                    _isDormant = false;
                    _mspState = 2;
                    _familyState = 2;
                    _mspTimer = UnityEngine.Random.Range(30, 40);
                }
                SyncSmallRobotState(EnemyAIState.Idle);
                return;
            }

            if (_mspTimer > 0)
            {
                _mspTimer--;
            }
            else if (_mspState == 2)
            {
                if (_blackboard.TargetUnit != null)
                {
                    _mspSpok = VortexMaxSpok + 10;
                    Vector2 wakeCel = ComputeCelDeltaAs3(out _);
                    if (wakeCel.x > 40f) _mspNapr = 1;
                    if (wakeCel.x < -40f) _mspNapr = -1;
                    _mspState = 3;
                }
                else
                {
                    _mspState = 1;
                }
            }
            else
            {
                if (_mspSpok <= 0)
                {
                    _mspState = 1;
                    _mspTimer = UnityEngine.Random.Range(40, 80);
                }
                else
                {
                    _mspTimer = UnityEngine.Random.Range(40, 90);
                }

                if (_mspSpok > 0) _mspState = 4;
                if (_mspSpok >= VortexMaxSpok) _mspState = 3;
            }
            _familyState = _mspState;

            if (EnemyActivity.Value > 1 && _mspTimer % 10 == 1)
            {
                if (_blackboard.TargetUnit != null)
                {
                    if (_mspState <= 1)
                    {
                        _mspState = 2;
                        _familyState = 2;
                        _mspTimer = UnityEngine.Random.Range(30, 40);
                    }
                    else if (_mspState >= 3)
                    {
                        _mspState = 3;
                        _familyState = 3;
                    }
                }
                else if (_mspSpok > 0)
                {
                    _mspSpok--;
                }
            }

            if (_mspState >= 3 && _mspCep > 0)
            {
                _mspCep = 0;
                _mspFixed = false;
                ApplyMspMountVisual();
            }

            if (_mspFixed)
            {
                StopMovement();
                SyncSmallRobotState(EnemyAIState.Alert);
                return;
            }

            Vector2 cel = ComputeCelDeltaAs3(out bool hasCelUnit);
            float celDx = cel.x;
            float celDy = cel.y;

            if (celDy > RobotMovementRules.VerticalAwarenessBandPixels) _mspVNapr = 1;
            else if (celDy < -RobotMovementRules.VerticalAwarenessBandPixels) _mspVNapr = -1;
            else _mspVNapr = 0;

            if (_mspState == 3)
            {
                float jumpRequest = 0f;

                if (_mspTimer % RobotMovementRules.TraversalCadenceTicks == 1)
                {
                    if (UnityEngine.Random.value < 0.9f)
                    {
                        if (celDy > RobotMovementRules.DropThroughBandPixels) _mspDropThrough = true;
                        if (_mspVNapr < 0 && UnityEngine.Random.value < 0.2f) jumpRequest = 1f;
                    }
                    else
                    {
                        _mspDropThrough = false;
                        jumpRequest = 0f;
                    }

                    if (celDx > 40f) _mspNapr = 1;
                    if (celDx < -40f) _mspNapr = -1;
                    ApplyFacing(_mspNapr);
                }

                float maxSpeed = _controller.Stats != null && _controller.Stats.moveSpeed > 0f
                    ? _controller.Stats.moveSpeed
                    : 11f;
                float accel = _controller.Stats != null ? _controller.Stats.Acceleration : 0.8f;
                float levitAccel = _controller.Stats != null ? _controller.Stats.levitationAcceleration : 0.8f;

                if (_controller.IsLevitated)
                {
                    if (_mspNapr == -1)
                    {
                        if (_mspDx > -maxSpeed) _mspDx -= levitAccel;
                    }
                    else if (_mspDx < maxSpeed)
                    {
                        _mspDx += levitAccel;
                    }
                }
                else if (_mspNapr == -1)
                {
                    if (_mspDx > -maxSpeed) _mspDx -= accel;
                }
                else if (_mspDx < maxSpeed)
                {
                    _mspDx += accel;
                }

                if (_controller.IsGrounded && UnityEngine.Random.value < 0.5f && _mspVNapr <= 0 &&
                    ((_mspNapr < 0 && _controller.OverhangLeft > 0.5f) ||
                     (_mspNapr > 0 && _controller.OverhangRight > 0.5f)))
                {
                    jumpRequest = 0.5f;
                }

                ResolveMspWallCollision(out int turnX, out bool hitCeiling);
                if (turnX != 0)
                {
                    int reset = UnityEngine.Random.Range(
                        RobotMovementRules.WallTurnResetMinTicks,
                        RobotMovementRules.WallTurnResetMinTicks + RobotMovementRules.WallTurnResetSpanTicks);
                    RobotMovementRules.WallTurnResult turn = RobotMovementRules.StepWallTurn(
                        turnX, hitCeiling, _mspTTurn, UnityEngine.Random.value, reset);
                    _mspTTurn = turn.AiTTurn;
                    if (turn.Jump) jumpRequest = 1f;
                    if (turn.NewDirection != 0)
                    {
                        _mspNapr = turn.NewDirection;
                        ApplyFacing(_mspNapr);
                    }
                }

                if (jumpRequest > 0f)
                {
                    MspJump(jumpRequest);
                }

                if (hasCelUnit)
                {
                    ExecuteMspAttack();
                    if (_controller == null || !_controller.IsAlive) return;
                }
            }
            else
            {
                _mspDx = 0f;
            }

            MoveHorizontal(_mspDx);

            ITileQueryService mspQuery = EffectiveTileQuery;
            if (mspQuery != null && mspQuery.Room != null)
            {
                float roomLocalFeetY = transform.position.y * TileQueryConstants.UnitToPixel - mspQuery.OriginPixel.y;
                if (RobotMovementRules.IsNearRoomFloor(roomLocalFeetY)) _mspDropThrough = false;
            }
            SetDropThroughPlatforms(_mspDropThrough);

            SyncSmallRobotState(_mspState >= 3 ? EnemyAIState.CombatChase :
                                _mspState == 2 || _mspState == 4 ? EnemyAIState.Alert : EnemyAIState.Idle);
        }

        private void ExecuteMspAttack()
        {
            if (_controller == null || !_controller.IsAlive) return;
            if (_blackboard.TargetUnit == null) return;

            if (!RobotSmallRobotRules.MspShouldSelfDestruct(
                    FeetPixels, EnemySensors.GetUnitAimPixels(_blackboard.TargetUnit)))
            {
                return;
            }

            _isDormant = false;
            KillSelf();
        }

        private void ResolveMspWallCollision(out int turnX, out bool hitCeiling)
        {
            turnX = 0;
            hitCeiling = false;

            if (_motor != null)
            {
                if (_mspNapr < 0 && _motor.State.WallLeft) turnX = 1;
                else if (_mspNapr > 0 && _motor.State.WallRight) turnX = -1;
                hitCeiling = _motor.State.HitCeiling;
                return;
            }

            ITileQueryService query = EffectiveTileQuery;
            if (query == null || query.Room == null || _controller == null) return;

            RoomInstance room = query.Room;
            Vector2 localFeet = FeetPixels - query.OriginPixel;
            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;
            float dir = _mspNapr >= 0 ? 1f : -1f;

            if (room.IsWallAtRoomLocalPixels(
                    new Vector2(localFeet.x + dir * (widthPx * 0.5f + 2f), localFeet.y + heightPx * 0.5f)))
            {
                turnX = _mspNapr >= 0 ? -1 : 1;
            }

            hitCeiling = room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y + heightPx + 2f));
        }

        private void MspJump(float force)
        {
            if (_controller == null || !_controller.IsGrounded) return;
            float jumpForce = _controller.Stats != null ? _controller.Stats.JumpForce : 0f;
            if (jumpForce <= 0f) return;
            JumpVertical(jumpForce * force);
        }

        private void KillSelf()
        {
            if (_controller == null || !_controller.IsAlive) return;
            _controller.TakeDamage(float.MaxValue);
        }

        // в”Ђв”Ђ Small-robot death effects в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>UnitSpriteBot.expl</c>/<c>UnitVortex.expl</c>/<c>UnitRoller.expl</c>/<c>UnitMsp.expl</c>
        /// вЂ” the shared <c>newPart("metal", 4); newPart("miniexpl")</c> burst вЂ” plus the
        /// <c>UnitMsp.dropLoot</c> D_EXPL blast (<c>UnitMsp.as:149-152, 60-63</c>) and the
        /// <c>UnitRoller.dropLoot</c> tr==2 plasma blast (<c>UnitRoller.as:79-86</c>).
        /// </summary>
        public void HandleSmallRobotDeath()
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;
            if (_controller == null) return;

            if (_controller.IsCorpseRemoved)
            {
                Vector2 centrePixels = (Vector2)transform.position * TileQueryConstants.UnitToPixel
                                       + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
                for (int i = 0; i < 4; i++) _controller.EmitParticle("metal", centrePixels);
                _controller.EmitParticle("miniexpl", centrePixels);
            }

            if (_kind == RobotKind.Msp)
            {
                SpawnRobotExplosion(
                    _controller.MeleeDamage,
                    RobotSmallRobotRules.MspExplosionDamageType,
                    RobotSmallRobotRules.MspExplosionRadiusPixels,
                    RobotSmallRobotRules.MspExplosionDestroyTiles,
                    RobotSmallRobotRules.MspExplosionKnockback,
                    RobotSmallRobotRules.MspExplosionDecal,
                    RobotSmallRobotRules.MspAlarmRadiusPixels);
            }
            else if (_kind == RobotKind.Roller &&
                     _controller.Definition != null &&
                     RobotSmallRobotRules.IsRoller2(_controller.Definition.id))
            {
                SpawnRobotExplosion(
                    _controller.MeleeDamage * RobotSmallRobotRules.Roller2PlasmaDamageScale,
                    DamageType.Plasma,
                    RobotSmallRobotRules.Roller2ExplosionRadiusPixels,
                    RobotSmallRobotRules.Roller2ExplosionDestroyTiles,
                    RobotSmallRobotRules.Roller2ExplosionKnockback,
                    RobotSmallRobotRules.Roller2ExplosionDecal,
                    RobotSmallRobotRules.Roller2AlarmRadiusPixels);
            }
        }

        private void SpawnRobotExplosion(float damage, DamageType damageType, float radiusPixels,
            float destroyTiles, float knockback, DecalType decal, float alarmRadiusPixels)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;

            float radiusUnits = radiusPixels * TileQueryConstants.PixelToUnit;
            Vector3 centre = transform.position + Vector3.up * (3f * TileQueryConstants.PixelToUnit);

            ExplosionTileDamage.Apply(EffectiveTileQuery, centre, radiusUnits, destroyTiles, damageType, decal);

            DamageContext context = DamageContext.Blast(damage, damageType, destroyTiles);
            Collider2D[] hits = Physics2D.OverlapCircleAll(centre, radiusUnits);
            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null || hit.isTrigger) continue;

                var damageable = hit.GetComponent<IDamageable>();
                if (damageable == null || !damageable.CanBeHit) continue;
                if (damageable is Component self && self.transform == transform) continue;

                if (_controller.DamageSystem != null)
                {
                    _controller.DamageSystem.Report(PendingDamage.Explosion(
                        context, damageable, hit.transform.position, centre, radiusUnits,
                        factionMultiplier: 1f,
                        blastKnockback: knockback,
                        isBlastShape: true));
                }
                else
                {
                    damageable.TakeDamage(damage);
                }
            }

            var emits = new List<ParticleEmit>(4);
            if (ExplosionVisualRules.Plan(
                    visExpl: null, damageType: damageType, inWater: _controller.IsInWater,
                    isInitialPulse: true, rng: null, emits: emits, out string soundId))
            {
                Vector2 centrePixels = (Vector2)centre * TileQueryConstants.UnitToPixel;
                for (int i = 0; i < emits.Count; i++)
                {
                    ParticleEmit emit = emits[i];
                    _controller.EmitParticle(emit.Id,
                        centrePixels + new Vector2(emit.OffsetX, -emit.OffsetY), emit.Spec);
                }

                if (!string.IsNullOrEmpty(soundId))
                {
                    RobotCtrl?.Sound?.Play(soundId, centre);
                }
            }

            Budilo(alarmRadiusPixels);
        }

        // в”Ђв”Ђ UnitDron (UnitDron.as:47-354) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>The drone's <c>scY</c> in pixels, from its definition.</summary>
        private float DroneBodyHeightPixels
        {
            get
            {
                if (_controller != null && _controller.Stats != null && _controller.Stats.Height > 0f)
                {
                    return _controller.Stats.Height * TileQueryConstants.UnitToPixel;
                }

                return 38f;
            }
        }

        private void EnsureDroneInitialized()
        {
            if (_droneWalkSpeed <= 0f || _droneRunSpeed <= 0f)
            {
                float spd = (_controller != null && _controller.Stats != null && _controller.Stats.moveSpeed > 0f)
                    ? _controller.Stats.moveSpeed
                    : 4f;
                _droneWalkSpeed = DroneRules.WalkSpeed(spd);
                _droneRunSpeed = DroneRules.RunSpeed(_droneWalkSpeed);
                if (_droneAccel <= 0f)
                {
                    _droneAccel = (_controller != null && _controller.Stats != null && _controller.Stats.acceleration > 0f)
                        ? _controller.Stats.acceleration
                        : 2f;
                }
            }

            if (_droneInitialized)
            {
                return;
            }

            _droneInitialized = true;
            ResetDroneState();
        }

        /// <summary>
        /// AS3 constructor / <c>Unit.setNull(true)</c> field state for the drone:
        /// <c>aiTCh = floor(random * 10)</c> (<c>Unit.as:358</c>), <c>aiState = 0</c>,
        /// <c>aiSpok = 0</c>, <c>t_float = random</c> (<c>UnitDron.as:31</c>), <c>t_krut = 0</c> and
        /// <c>setCel()</c>'s own-mid default (<c>Unit.as:4729-4730</c>).
        /// </summary>
        private void ResetDroneState()
        {
            _droneAiState = DroneRules.StateIdle;
            _droneTimer = UnityEngine.Random.Range(0, DroneRules.InitialTimerRollSpan);
            _droneSpok = 0;
            _droneStuk = 0;
            _droneAtkRasst = 0f;
            _droneFloatT = UnityEngine.Random.value;
            _droneTKrut = 0;
            _droneBr = 0f;
            _droneDisVisible = false;
            _droneDisAlpha = 0f;
            _droneDisRotationDeg = 0f;
            _droneDisFrame = 1;

            Vector2 feetPx = FeetPixels;
            _droneCelX = feetPx.x;
            _droneCelY = -feetPx.y - DroneBodyHeightPixels * DroneRules.BodyCentreFraction;
        }

        /// <summary>
        /// AS3 <c>UnitDron.control()</c> (<c>UnitDron.as:183-317</c>) вЂ” the whole bespoke loop,
        /// replacing the generic <c>UnitAIRobot</c> stand-off chase.
        ///
        /// <para><b>The oracle's shape, in its order.</b></para>
        /// <list type="number">
        /// <item><description><c>t_krut</c> and <c>aiTCh</c> count down; an expired <c>aiTCh</c>
        /// re-derives <c>aiState</c> from <c>aiSpok</c> (0 idle в†’ 1 aggro at в‰Ґ30 в†’ 2 investigate)
        /// and re-rolls 100..199, picking a 400..700 px wander point when it lands on idle.</description></item>
        /// <item><description>On <c>aiTCh % 10 == 1</c> (and <c>enemyAct &gt; 1</c>): a committed
        /// target refreshes <c>cel</c> to its aim point, resets <c>stuk</c>, raises <c>aiSpok</c> to
        /// 40 and promotes idle/investigate to aggro (never out of retreat); without a target
        /// <c>aiSpok</c> bleeds one point per ten ticks, jittering the cel В±40 on every tenth.
        /// Then <c>atkRasst</c> is recomputed, the direction to the body-centred cel is clamped to
        /// <c>accel/2</c> (idle) or <c>accel</c>, and added to the velocity вЂ” subtracted in retreat,
        /// replaced by the sinusoidal float drift for a non-aggressive drone that is outside 250 px
        /// and not investigating.</description></item>
        /// <item><description><c>maxSpeed</c> becomes <c>walkSpeed</c> in idle and <c>runSpeed</c>
        /// (3Г—) in every other state; <c>tr == 1</c> turns toward the cel every tick.</description></item>
        /// <item><description>A latched <c>turnX</c> bumps <c>stuk</c>, turns the facing, flips an
        /// idle drone's cel 400 px the other way, and after six bumps re-rolls the cel; a ceiling
        /// <c>turnY &lt; 0</c> commands a 6 px/frame upward impulse via <c>SetVerticalSpeed</c> вЂ”
        /// the post-brake channel, so the impulse survives (there is no brake deadzone on this
        /// unit at all вЂ” see <see cref="RobotController.ApplyFlightBrakeCore"/>).</description></item>
        /// <item><description>With <c>enemyAct &gt;= 3</c>, in aggro, holding a target and not
        /// shocked: fire when <c>atkRasst &gt; 250ВІ</c>, and on a landed
        /// <see cref="UnitController.TryContactAttack"/> push the cel 20 px down, enter retreat for
        /// 20..39 ticks, and fly away.</description></item>
        /// </list>
        /// </summary>
        private void TickDrone()
        {
            if (_controller == null) return;
            EnsureDroneInitialized();

            // `if(this.t_krut > 0) --this.t_krut; if(aiTCh > 0) --aiTCh; else { вЂ¦ }` (UnitDron.as:197-222)
            if (_droneTKrut > 0) _droneTKrut--;
            if (_droneTimer > 0)
            {
                _droneTimer--;
            }
            else
            {
                _droneAiState = DroneRules.StateFromSpok(_droneSpok);
                _droneTimer = UnityEngine.Random.Range(
                    DroneRules.StateTimerMin, DroneRules.StateTimerMin + DroneRules.StateTimerSpan);

                if (_droneAiState == DroneRules.StateIdle)
                {
                    // `celX = X + (Math.random() * 300 + 400) * (isrnd() ? 1 : -1); celY = Y - scY / 2;`
                    Vector2 idleFeet = FeetPixels;
                    float side = UnityEngine.Random.value < 0.5f ? 1f : -1f;
                    _droneCelX = idleFeet.x
                                 + (UnityEngine.Random.value * DroneRules.IdleWanderSpanPixels
                                    + DroneRules.IdleWanderMinPixels) * side;
                    _droneCelY = -idleFeet.y - DroneBodyHeightPixels * DroneRules.BodyCentreFraction;
                }
            }

            Vector2 feetPx = FeetPixels;
            float selfX = feetPx.x;
            float selfYAs3 = -feetPx.y;
            float heightPx = DroneBodyHeightPixels;
            float midYAs3 = selfYAs3 - heightPx * DroneRules.BodyCentreFraction;

            // `if(World.w.enemyAct > 1 && aiTCh % 10 == 1)` (UnitDron.as:226-267)
            if (EnemyActivity.Value > 1 && _droneTimer % DroneRules.CadenceTicks == 1)
            {
                if (_blackboard.TargetUnit != null)   // findCel() committed a sighting
                {
                    // `setCel(unit)`: the target's aim point, quarter-width lead and half-height up.
                    Vector2 aimPort = EnemySensors.GetUnitAimPixels(_blackboard.TargetUnit);
                    _droneCelX = aimPort.x;
                    _droneCelY = -aimPort.y;

                    _droneStuk = 0;
                    _droneSpok = DroneRules.SightingSpok;
                    if (_droneAiState != DroneRules.StateRetreat)
                    {
                        _droneAiState = DroneRules.StateAggro;
                    }

                    ApplyFacing(_droneCelX > selfX ? 1 : -1);
                }
                else if (_droneSpok > 0)
                {
                    _droneSpok--;
                    if (_droneSpok % DroneRules.CadenceTicks == 1)
                    {
                        // `setCel(null, celX + rand*80 - 40, celY + rand*80 - 40)`
                        _droneCelX += UnityEngine.Random.value * (DroneRules.CelJitterHalfPixels * 2f)
                                      - DroneRules.CelJitterHalfPixels;
                        _droneCelY += UnityEngine.Random.value * (DroneRules.CelJitterHalfPixels * 2f)
                                      - DroneRules.CelJitterHalfPixels;
                    }
                }

                float celDx = _droneCelX - selfX;
                float celDyFromTop = RobotMovementRules.CelDy(feetPx.y, heightPx, -_droneCelY);
                _droneAtkRasst = DroneRules.AttackDistanceSq(celDx, celDyFromTop);

                // `spd.x = celX - X; spd.y = celY - (Y - scY / 2); norma(spd, aiState == 0 ? accel / 2 : accel);`
                var direction = new Vector2(_droneCelX - selfX, _droneCelY - midYAs3);
                float accel = _droneAccel > 0f ? _droneAccel : 2f;
                float thrustLimit = _droneAiState == DroneRules.StateIdle
                    ? accel * DroneRules.IdleAccelerationScale
                    : accel;
                Vector2 thrustAs3 = DroneRules.ClampThrust(direction, thrustLimit);

                if (_droneAiState == DroneRules.StateRetreat)
                {
                    // `dx -= spd.x; dy -= spd.y;` вЂ” AS3's dy is down-positive, the port's up-positive,
                    // so the X keeps the oracle's sign and only the Y flips.
                    _controller.AddVelocityPixelsPerFrame(new Vector2(-thrustAs3.x, thrustAs3.y));
                }
                else if (DroneRules.ShouldCloseIn(_droneAggressive, _droneAtkRasst, _droneAiState))
                {
                    _controller.AddVelocityPixelsPerFrame(new Vector2(thrustAs3.x, -thrustAs3.y));
                }
                else
                {
                    // `t_float += 0.97; floatX = sin(t_float); floatY = cos(t_float); dx += floatX * accel; dy += floatY * accel;`
                    _droneFloatT += DroneRules.FloatPhaseStep;
                    Vector2 drift = DroneRules.FloatDrift(_droneFloatT, accel);
                    _controller.AddVelocityPixelsPerFrame(new Vector2(drift.x, -drift.y));
                }
            }

            // `if(aiState == 0) maxSpeed = walkSpeed; else maxSpeed = runSpeed;` (UnitDron.as:269-276)
            _controller.SetFlySpeedCapPixelsPerFrame(DroneMaxSpeedPixelsPerFrame);

            // `if(this.tr == 1) storona = celX > X ? 1 : -1;` (UnitDron.as:277-280)
            if (_droneTr == 1)
            {
                ApplyFacing(_droneCelX > selfX ? 1 : -1);
            }

            // The physics run() that follows the previous control tick is what sets turnX/turnY
            // (Unit.as:2070-2502): the motor latches its last step's wall/ceiling contacts, and the
            // motor-less fallback probes the room.
            ResolveDroneTurnSignals(out int turnX, out int turnY);

            if (turnX != 0)
            {
                _droneStuk++;
                ApplyFacing(turnX);
                if (_droneAiState == DroneRules.StateIdle)
                {
                    _droneCelX = selfX + DroneRules.WallTurnIdleCelOffsetPixels * turnX;
                }
                if (_droneStuk > DroneRules.WallStukThreshold)
                {
                    _droneCelX += (UnityEngine.Random.value * DroneRules.WallTurnJitterSpanPixels
                                   + DroneRules.WallTurnJitterMinPixels) * turnX;
                    _droneCelY += UnityEngine.Random.value * (DroneRules.CelJitterHalfPixels * 2f)
                                  - DroneRules.CelJitterHalfPixels;
                }
            }

            if (turnY < 0)
            {
                // `if(turnY < 0) dy = -6;` (UnitDron.as:297-301) вЂ” a ceiling bump, upward in AS3's
                // y-down frame. `SetVerticalSpeed` is the post-brake channel (the motor consumes it
                // after ApplyGravity), never JumpVertical: the drone's hover must not clear its
                // grounded flag, and the general flyer brake would deadzone it away anyway.
                SetVerticalSpeed(DroneRules.CeilingTurnUpVelocityPixelsPerFrame);
            }

            // `if(enemyAct >= 3 && aiState == 1 && celUnit && shok <= 0)` (UnitDron.as:303-316)
            if (EnemyActivity.Value >= EnemyActivity.Full && _droneAiState == DroneRules.StateAggro
                && _blackboard.TargetUnit != null && _blackboard.ShockTimerTicks <= 0)
            {
                // `critCh = 0` вЂ” the drone zeroes its own crit chance each attack frame. The port
                // has no per-unit crit field (EnemyWeaponStatSource.CritCh is 0 already); the
                // weapon row's own crit stays as authored.
                if (DroneRules.IsBeyondAttackDistance(_droneAtkRasst))
                {
                    SetWeaponTrigger(true);   // `currentWeapon.attack()`
                }

                if (_controller.TryContactAttack(_blackboard.TargetUnit, 1f))
                {
                    _droneCelY += DroneRules.RetreatCelYOffset;
                    _droneTimer = UnityEngine.Random.Range(
                        DroneRules.RetreatTimerMin, DroneRules.RetreatTimerMin + DroneRules.RetreatTimerSpan);
                    _droneAiState = DroneRules.StateRetreat;
                }
            }

            SyncSmallRobotState(
                _droneAiState == DroneRules.StateIdle ? EnemyAIState.Idle
                : _droneAiState == DroneRules.StateInvestigate ? EnemyAIState.Alert
                : EnemyAIState.CombatChase);

            // AS3's `Weapon.actions()` reads `owner.celX/celY` every frame (Weapon.as:1074-1086),
            // and the port's shared `UpdateWeaponAim` call sits on the base `SimTick` path this
            // bespoke robot bypasses. Syncing here keeps the barrel pointed between bursts, not
            // only on the ticks the trigger is held.
            UpdateWeaponAim();
        }

        private void ResolveDroneTurnSignals(out int turnX, out int turnY)
        {
            turnX = 0;
            turnY = 0;

            if (_motor != null)
            {
                if (_motor.State.WallLeft) turnX = 1;
                else if (_motor.State.WallRight) turnX = -1;
                if (_motor.State.HitCeiling) turnY = -1;
                return;
            }

            ITileQueryService query = EffectiveTileQuery;
            if (query == null || query.Room == null || _controller == null) return;

            RoomInstance room = query.Room;
            Vector2 localFeet = FeetPixels - query.OriginPixel;
            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 30f;
            float heightPx = size.y > 0f ? size.y : 30f;

            float vx = _controller.VelocityPixelsPerFrame.x;
            int direction = vx < 0f ? -1 : (vx > 0f ? 1 : (_controller.FacingDirection < 0 ? -1 : 1));

            if (direction < 0 && room.IsWallAtRoomLocalPixels(
                    new Vector2(localFeet.x - widthPx * 0.5f - 2f, localFeet.y + heightPx * 0.5f)))
            {
                turnX = 1;
            }
            else if (direction > 0 && room.IsWallAtRoomLocalPixels(
                         new Vector2(localFeet.x + widthPx * 0.5f + 2f, localFeet.y + heightPx * 0.5f)))
            {
                turnX = -1;
            }

            if (room.IsWallAtRoomLocalPixels(new Vector2(localFeet.x, localFeet.y + heightPx + 2f)))
            {
                turnY = -1;
            }
        }

        /// <summary>
        /// AS3 <c>UnitDron.animate()</c> (<c>UnitDron.as:152-171</c>) вЂ” the lean rotation and the
        /// <c>vis.dis</c> spinner. Hooked into <see cref="UpdateAnimation"/> so it runs on the same
        /// branches (dead, frozen, stunned) as every other brain's draw half.
        ///
        /// <para><b>Spinner art gap.</b> The imported <c>visualDron*</c>/<c>visualMegaDron</c> exports
        /// only carry the body (<c>osn</c>) frame вЂ” the SWF's <c>dis</c> child never got a PNG вЂ” so
        /// the oracle's 15-tick flash is tracked as state here (and pinned by tests) rather than
        /// drawn with an invented particle.</para>
        /// </summary>
        private void UpdateDroneAnimate()
        {
            if (_controller == null || !_droneInitialized) return;

            int storona = _controller.FacingDirection >= 0 ? 1 : -1;

            // `br += (dx * 1.5 - br) / 4; vis.osn.rotation = br * storona;`
            _droneBr = DroneRules.StepLean(_droneBr, _controller.VelocityPixelsPerFrame.x);
            if (_animator != null)
            {
                _animator.SetVisualRotationDegrees(DroneRules.VisualRotationDegrees(_droneBr, storona));
            }

            // `if(Boolean(celUnit) && aiTCh % 15 == 1) { vis.dis.visible = true; vis.dis.alpha = 1;
            //  vis.dis.rotation = Math.random() * 360; vis.dis.gotoAndStop(floor(random*4+1)); }
            //  if(vis.dis.alpha > 0.1) vis.dis.alpha -= 0.2; else vis.dis.visible = false;`
            if (DroneRules.DisSpinnerTriggers(_blackboard.TargetUnit != null, _droneTimer))
            {
                _droneDisVisible = true;
                _droneDisAlpha = 1f;
                _droneDisRotationDeg = UnityEngine.Random.value * 360f;
                _droneDisFrame = UnityEngine.Random.Range(1, DroneRules.DisFrameCount + 1);
            }

            if (_droneDisAlpha > DroneRules.DisHideThreshold)
            {
                _droneDisAlpha = DroneRules.StepDisAlpha(_droneDisAlpha);
            }
            else
            {
                _droneDisVisible = false;
            }
        }

        protected override void UpdateAnimation()
        {
            base.UpdateAnimation();

            if (_kind == RobotKind.Drone)
            {
                UpdateDroneAnimate();
            }
        }

        /// <summary>
        /// AS3 <c>UnitDron.udarBullet()</c> (<c>UnitDron.as:319-354</c>) вЂ” <c>dron3</c> only.
        ///
        /// <para><b>What a deflection is.</b> A <c>dron3</c> that is not already in its 45-tick
        /// <c>t_krut</c> window slips sideways off the shot: the perpendicular
        /// <c>В±(dy, -dx)</c> of the bullet's velocity, clamped to <c>maxSpeed * 3</c>, is added to
        /// <b>the drone's own velocity</b>, the immunity timer is armed for 45 ticks, and the shot
        /// is refused (the oracle returns <c>-1</c>, so the round keeps flying and deals nothing вЂ”
        /// the caller does the refusing). Fast rounds (<c>vel &gt;= 1000</c>) cannot be deflected;
        /// a melee swing has a <c>6 / rapid</c> chance to land, a flying round a <c>vel / 300</c>
        /// chance, both drawn lazily in the oracle's order by
        /// <see cref="DroneRules.ShouldDeflectBullet"/>.</para>
        ///
        /// <para><b>The miss float</b> is published by the caller (<c>Projectile.HandleImpact</c> /
        /// <c>MeleeHitVolume</c> via <c>DamageSystem.PublishDeflectedMiss</c>) unless the round is a
        /// flame round, <c>param1.flame == 0</c> being the oracle's own gate.</para>
        /// </summary>
        public override bool TryDeflectProjectile(
            in DamageContext context, Vector2 projectileVelocityUnitsPerSecond)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return false;
            if (_kind != RobotKind.Drone || _controller == null || !_controller.IsAlive) return false;

            // AS3 `param1.vel` is the round's scalar speed stamped at fire time from the weapon's
            // `<phis speed>` (`Bullet.vel = this.speed * this.speedMult`), not the current measured
            // velocity. The weapon context carries that same authored value; a contextless shot (a
            // bare factory round) falls back to the measured velocity.
            float speedPxPerFrame = context.Weapon != null
                ? context.Weapon.projectileSpeed
                : projectileVelocityUnitsPerSecond.magnitude / ProjectilePhysicsMath.VelocityScale;

            bool hasWeapon = context.Weapon != null;
            float weaponRapid = hasWeapon ? context.Weapon.rapid : 0f;

            if (!DroneRules.ShouldDeflectBullet(
                    _droneTr, _droneTKrut, isTargetBullet: false, speedPxPerFrame,
                    context.IsMelee, hasWeapon, weaponRapid,
                    () => UnityEngine.Random.value))
            {
                return false;
            }

            // `_loc3_ = { x: param1.dy, y: -param1.dx }; if(rand < 0.5) flip; norma(_loc3_, maxSpeed * 3);`
            Vector2 bulletVelocityPxPerFrame =
                projectileVelocityUnitsPerSecond / ProjectilePhysicsMath.VelocityScale;
            float sign = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            Vector2 impulse = DroneRules.DeflectionImpulse(
                bulletVelocityPxPerFrame, DroneMaxSpeedPixelsPerFrame, sign);

            _controller.AddVelocityPixelsPerFrame(impulse);
            _droneTKrut = DroneRules.BulletDeflectionCooldownTicks;
            _replicatedEvents ^= SimUnitState.RobotEventHit;
            return true;
        }

        /// <summary>
        /// The robot's idle line вЂ” <c>if((aiState == 0 || aiState == 1) &amp;&amp; aiTCh % 30 == 1 &amp;&amp;
        /// isrnd(0.02)) replic("neutral");</c> (<c>UnitAIRobot.as:316-319</c>).
        /// </summary>
        /// <remarks>
        /// <para><b><c>_aiTCh % 30 == 1</c> is not a timer, it is a phase.</b> The oracle decrements
        /// <c>aiTCh</c> and re-rolls it in the state bodies, so the modulo lands on whatever tick the
        /// current value happens to hit вЂ” the roll is therefore not "every thirty ticks" but "on the
        /// one tick in thirty whose phase matches". Reading it as a period and firing on a fixed
        /// thirty-tick timer would give every robot in a room the same cadence.</para>
        /// </remarks>
        private void TryBarkRobotNeutral()
        {
            if (_controller == null) return;
            if (_controller.PlacementIsQuiet) return;
            if (_aiTCh % 30 != 1) return;
            if (UnityEngine.Random.value >= 0.02f) return;

            _controller.TryReplic(ReplicKind.Neutral);
        }

        protected override void TickIdle(int tickIndex)
        {
            _familyState = 0;

            // `UnitAIRobot.as:316-319` вЂ” `if((aiState == 0 || aiState == 1) && aiTCh % 30 == 1 &&
            // isrnd(0.02)) replic("neutral");`. A robot's idle chatter is a 2 % roll on one tick in
            // thirty, not the raider's 0.1 % per frame: same average rate, completely different shape,
            // and the shape is what makes the two archetypes sound different.
            TryBarkRobotNeutral();

            if (_isDormant)
            {
                StopMovement();
                if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
                {
                    _isDormant = false;
                    _familyState = 4; // wake state
                    _aiTCh = 25;
                }
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);
                SetState(RollCalmState());
                return;
            }

            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                _familyState = 5; // spotted pause
                _aiTCh = UnityEngine.Random.Range(20, 50);
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                // `UnitAIRobot.as:263-267` вЂ” `else { replic("ear"); aiSpok = maxSpok - 1; }`.
                _controller.TryReplic(ReplicKind.Ear);
                SetState(EnemyAIState.Alert);
                return;
            }

            StopMovement();

            // AS3 `UnitAIRobot.as:330-333` вЂ” `if(isPlav && plav) this.jump();` in state 0. `plav` is
            // the row's `<move plav>` (the port's `canSwim`); `isPlav` is the upper body in water.
            if (_isAirRobotFamily && _controller != null && _controller.IsFullySubmerged
                && _controller.Definition != null && _controller.Definition.canSwim)
            {
                TryRobotJump(1f);
            }
        }

        protected override void TickPatrol(int tickIndex)
        {
            _familyState = 1;

            // Same idle roll as `TickIdle`; the oracle's condition names both states in one test.
            TryBarkRobotNeutral();

            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                _familyState = 5;
                _aiTCh = UnityEngine.Random.Range(20, 50);
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                _controller.TryReplic(ReplicKind.Ear);
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);
                SetState(RollCalmState());
                return;
            }

            HandleLedgeAhead(tickIndex);
            float dir = (_controller != null && _controller.FacingDirection < 0) ? -1f : 1f;
            MoveHorizontal(dir * _patrolSpeed);
        }

        /// <summary>
        /// AS3 <c>if(this.stroll) aiState = Math.floor(Math.random() * 2); else aiState = 0;</c>
        /// (<c>UnitAIRobot.as:204-211</c>) вЂ” each calm cycle picks Idle or Patrol with an even coin,
        /// and a placement with <c>stroll = false</c> (the port's
        /// <see cref="UnitController.PlacementStaysPut"/>, i.e. <c>ai="quiet"</c>) stays in Idle and
        /// never wanders.
        /// </summary>
        private EnemyAIState RollCalmState()
        {
            if (_controller != null && _controller.PlacementStaysPut)
            {
                return EnemyAIState.Idle;
            }

            return UnityEngine.Random.value < 0.5f ? EnemyAIState.Idle : EnemyAIState.Patrol;
        }

        protected override void TickAlert(int tickIndex)
        {
            if (_familyState == 5)
            {
                StopMovement();
                if (_aiTCh <= 0)
                {
                    // The oracle's test here is `if(celUnit)` (`UnitRaider.as:698-715`), and `celUnit`
                    // is the unit this brain has COMMITTED to вЂ” not merely "a target object exists".
                    // The port's `TargetUnit` can be a stale reference: `EnemySensors` keeps it while
                    // `HasLineOfSight` is true even after the observation meter has drained below the
                    // chase threshold (`EnemySensors.cs:758-772`). Promoting on `!= null` alone sent
                    // the unit into `CombatChase` only for it to bail straight back on
                    // `ChaseBudgetExhausted`, and it did so on a `_aiTCh` period вЂ” a slower version of
                    // the per-tick `Alert`/`CombatChase` ping-pong fixed in `EnemyBrain.TickAlert`.
                    // The `else` arm below is the oracle's `else { aiState = 1; }`, so a stale target
                    // demotes to patrol rather than freezing in the deciding state.
                    //
                    // `_portAmbush` is the one exception: AS3's teleport sets `aiSpok = 0` before
                    // entering state 5 (`UnitAIRobot.as:558-562`) and then state 5 promotes on
                    // `celUnit` alone (`:185-190`). The flag carries that committed sighting past the
                    // port's budget gate.
                    bool hasTarget = _blackboard.TargetUnit != null
                                     && (!ChaseBudgetExhausted || _portAmbush);
                    _portAmbush = false;

                    if (hasTarget)
                    {
                        // `UnitAIRobot.as:185-189` вЂ” `if(celUnit) { replic("attack"); aiSpok = maxSpok + 10;
                        // aiState = 3; }`.
                        _controller.TryReplic(ReplicKind.Attack);

                        _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
                        SetState(EnemyAIState.CombatChase);
                    }
                    else
                    {
                        SetState(EnemyAIState.Patrol);
                    }
                }
                return;
            }

            _familyState = 2;

            if (!_isAirRobotFamily)
            {
                base.TickAlert(tickIndex);
                return;
            }

            TickAirRobotAlert(tickIndex);
        }

        protected override void TickCombatChase(int tickIndex)
        {
            // The hunt ends on the awareness budget, not on the sighting вЂ” see
            // `EnemyBrain.ChaseBudgetExhausted`. Exiting on `TargetUnit == null` made every archetype
            // forget the player on the first obscured tick.
            if (ChaseBudgetExhausted)
            {
                // `UnitAIRobot.as:200-205` вЂ” `if(aiSpok == 0) { if(aiState > 1) replic("vse"); вЂ¦ }`.
                _controller.TryReplic(ReplicKind.Vse);

                SetState(EnemyAIState.Alert);
                return;
            }

            if (_isAirRobotFamily)
            {
                TickAirRobotCombatChase(tickIndex);
                return;
            }

            _familyState = 3;

            if (_blackboard.TargetUnit == null)
            {
                ChaseLastKnownPosition(tickIndex);
                return;
            }

            float dist = _blackboard.TargetDistance;
            float dx = _blackboard.TargetDeltaX;

            if (dx > 5f) ApplyFacing(1);
            else if (dx < -5f) ApplyFacing(-1);

            if (_kind == RobotKind.Roller)
            {
                // Charge straight at target to ram
                float dir = dx >= 0 ? 1f : -1f;
                MoveHorizontal(dir * _chaseSpeed);
            }
            else if (_kind == RobotKind.Vortex)
            {
                // Superseded by UpdateVortexSteering, which runs after base.SimTick and overwrites
                // whatever this arm commands. Kept rather than deleted because the state machine still
                // has to leave the vortex in a sane state on the ticks its own steering is skipped
                // (frozen), and because the oracle's chase decision is aiState == 1, not proximity.
                // Pull target toward vortex
                if (dist > 120f)
                {
                    float dir = dx >= 0 ? 1f : -1f;
                    MoveHorizontal(dir * _patrolSpeed);
                }
                else
                {
                    StopMovement();
                }
            }
            else if (_kind == RobotKind.Msp)
            {
                // Stationary turret-like
                StopMovement();
            }
            else
            {
                // Standard & Drone stand-off firing
                if (dist > _combatRangePixels * 0.7f)
                {
                    float dir = dx >= 0 ? 1f : -1f;
                    MoveHorizontal(dir * _chaseSpeed);
                }
                else if (dist < 100f)
                {
                    float dir = dx >= 0 ? -1f : 1f;
                    MoveHorizontal(dir * _patrolSpeed);
                }
                else
                {
                    StopMovement();
                }
            }

            if (IsTargetInAttackRange())
            {
                ExecuteAttackAction();
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.control()</c> state 2 (<c>UnitAIRobot.as:303-311, 373-481, 486-493</c>) вЂ”
        /// the searching arm. Movement follows the latched <c>aiNapr</c> at <c>runSpeed</c>, with the
        /// periodic <c>aiTCh % 15 == 1</c> block deciding drop-through, direction and facing, plus the
        /// same jump / wall-turn / Eqd teleport block states 3/4 run.
        ///
        /// <para>The port keeps the transition guards the shared state machine owns вЂ” promotion to
        /// <c>CombatChase</c> on a live sighting with budget, the heard-noise arrival clear, and the
        /// idle timeout вЂ” and swaps only the movement/traversal half for the oracle's state 2 shape.</para>
        /// </summary>
        private void TickAirRobotAlert(int tickIndex)
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight && !ChaseBudgetExhausted)
            {
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(100, 200);
            }

            Vector2 goalPx = Vector2.zero;
            bool hasGoal = false;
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

            float currentX = transform.position.x * 100f;
            bool atGoal = hasGoal && Mathf.Abs(goalPx.x - currentX) <= 20f;
            if (atGoal)
            {
                _blackboard.HasHeardNoise = false;
            }

            UpdateAirRobotTraversal(tickIndex);

            if (hasGoal && !atGoal)
            {
                MoveHorizontal(_aiNapr * _alertSpeed);
            }
            else
            {
                StopMovement();
            }

            if (_blackboard.AlertTimerTicks <= 0 && --_blackboard.StateTimerTicks <= 0)
            {
                SetState(EnemyAIState.Idle);
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.control()</c> states 2/3 (<c>UnitAIRobot.as:373-481</c>): the shared
        /// traversal body.
        ///
        /// <para><b>Five rules, in the oracle's order:</b> (1) the <c>aiTCh % 15 == 1</c> block sets
        /// <c>throu</c> when the target is more than 80 px below this unit's top, latches <c>aiNapr</c>
        /// toward a distant target 50 % of the time and turns the body toward a target beyond 40 px;
        /// (2) an Eqd in state 2 with no committed target and a charge teleports; (3) state 2 jumps
        /// when the target is above and the teleport cooldown is clear, and any grounded state jumps
        /// at half strength at a ledge it is about to walk off; (4) a wall collision drives the
        /// <c>aiTTurn</c> commitment вЂ” a jump each tick it does not rush, and a flip when it expires;
        /// (5) the jump request is handed to <see cref="TryRobotJump"/>.</para>
        /// </summary>
        private void UpdateAirRobotTraversal(int tickIndex)
        {
            if (_controller == null || transform == null) return;

            Vector2 feetPx = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            Vector2 celPx = GetCelPositionPixels();

            float heightPx = (_controller.Stats != null ? _controller.Stats.Height : 0.7f)
                             * TileQueryConstants.UnitToPixel;
            float celDX = celPx.x - feetPx.x;
            float celDY = RobotMovementRules.CelDy(feetPx.y, heightPx, celPx.y);

            _aiVNapr = RobotMovementRules.VerticalDirection(celDY);

            if (_aiTCh % RobotMovementRules.TraversalCadenceTicks == 1)
            {
                if (UnityEngine.Random.value < 0.9f)
                {
                    if (RobotMovementRules.ShouldDropThrough(celDY))
                    {
                        _dropThrough = true;
                    }
                }
                else
                {
                    _dropThrough = false;
                }

                if (UnityEngine.Random.value < 0.5f)
                {
                    if (celDX > 100f) _aiNapr = 1;
                    if (celDX < -100f) _aiNapr = -1;
                }

                if (celDX > 40f) ApplyFacing(1);
                if (celDX < -40f) ApplyFacing(-1);
            }

            if (_airFamily == RobotAirFamily.Eqd && _currentState == EnemyAIState.Alert &&
                _blackboard.TargetUnit == null && _tPort <= 0 && _kolPort > 0)
            {
                TryActPort(randomRoomOnly: false, tickIndex);
            }

            float jumpRequest = (_currentState == EnemyAIState.Alert && _aiVNapr < 0 && _tPort <= 0)
                ? 1f
                : 0f;

            if (RobotMovementRules.ShouldEdgeJump(
                    _controller.IsGrounded,
                    UnityEngine.Random.value,
                    _aiVNapr,
                    _aiNapr,
                    _controller.OverhangLeft,
                    _controller.OverhangRight))
            {
                jumpRequest = 0.5f;
            }

            int turnX = 0;
            bool hitCeiling = false;
            if (_motor != null)
            {
                if (_aiNapr < 0 && _motor.State.WallLeft) turnX = 1;
                else if (_aiNapr > 0 && _motor.State.WallRight) turnX = -1;
                hitCeiling = _motor.State.HitCeiling;
            }

            if (turnX != 0)
            {
                int resetTicks = UnityEngine.Random.Range(
                    RobotMovementRules.WallTurnResetMinTicks,
                    RobotMovementRules.WallTurnResetMinTicks + RobotMovementRules.WallTurnResetSpanTicks);

                RobotMovementRules.WallTurnResult turn = RobotMovementRules.StepWallTurn(
                    turnX, hitCeiling, _aiTTurn, UnityEngine.Random.value, resetTicks);

                _aiTTurn = turn.AiTTurn;
                if (turn.Jump) jumpRequest = 1f;

                if (turn.NewDirection != 0)
                {
                    _aiNapr = turn.NewDirection;
                    ApplyFacing(turn.NewDirection);
                }
            }

            if (jumpRequest > 0f)
            {
                TryRobotJump(jumpRequest);
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.jump()</c> and its four subclass overrides
        /// (<c>UnitAIRobot.as:575-581</c>, <c>UnitProtect.as:130-144</c>,
        /// <c>UnitSentinel.as:103-117</c>, <c>UnitGutsy.as:113-119</c>).
        ///
        /// <list type="bullet">
        /// <item><c>Protect</c>: grounded resets fuel to 90 (500 for hero tier 1), airborne burns one
        /// per call, then adds <c>jumpdy * force / 4</c> while below the jump cap and fuelled.</item>
        /// <item><c>Sentinel</c>: the same with a fixed 90 fuel recharge.</item>
        /// <item><c>Gutsy</c>: no fuel and no stay gate вЂ” quarter-force thrust whenever below the cap.</item>
        /// <item><c>Equd</c>/<c>Robobrain</c>: the inherited one-shot <c>dy = -jumpdy * force</c>.
        /// <c>UnitEqd.as:8</c>'s <c>jump_n</c> is declared and never read in the oracle; its field is
        /// still seeded for parity but its jump stays one-shot.</item>
        /// </list>
        /// </summary>
        protected virtual bool TryRobotJump(float force)
        {
            if (_controller == null || _controller.Stats == null) return false;

            float jumpForce = _controller.Stats.JumpForce;

            switch (_airFamily)
            {
                case RobotAirFamily.Protect:
                    _jumpFuel = RobotMovementRules.StepJumpFuel(
                        _jumpFuel,
                        _controller.IsGrounded,
                        RobotMovementRules.ProtectGroundFuelFor(_controller.HeroTier));
                    if (RobotMovementRules.CanApplyJetThrust(
                            _controller.VelocityPixelsPerFrame.y, jumpForce, _jumpFuel))
                    {
                        _controller.AddVelocityPixelsPerFrame(
                            new Vector2(0f, RobotMovementRules.JetThrust(jumpForce, force)));
                    }
                    return true;

                case RobotAirFamily.Sentinel:
                    _jumpFuel = RobotMovementRules.StepJumpFuel(
                        _jumpFuel,
                        _controller.IsGrounded,
                        RobotMovementRules.SentinelGroundFuel);
                    if (RobotMovementRules.CanApplyJetThrust(
                            _controller.VelocityPixelsPerFrame.y, jumpForce, _jumpFuel))
                    {
                        _controller.AddVelocityPixelsPerFrame(
                            new Vector2(0f, RobotMovementRules.JetThrust(jumpForce, force)));
                    }
                    return true;

                case RobotAirFamily.Gutsy:
                    if (RobotMovementRules.GutsyCanThrust(_controller.VelocityPixelsPerFrame.y, jumpForce))
                    {
                        _controller.AddVelocityPixelsPerFrame(
                            new Vector2(0f, RobotMovementRules.JetThrust(jumpForce, force)));
                    }
                    return true;

                case RobotAirFamily.Eqd:
                case RobotAirFamily.Robobrain:
                default:
                    if (_controller.IsGrounded && jumpForce > 0f)
                    {
                        JumpVertical(jumpForce * force);
                        return true;
                    }
                    return false;
            }
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.actPort</c> (<c>UnitAIRobot.as:496-573</c>) вЂ” the Eqd's teleport.
        /// Up to 20 candidates are rolled; the first one whose body box is free of solid tiles is
        /// taken. On success both teleport flashes are emitted (departure <c>tele</c> with the body's
        /// rx/ry/kol, arrival <c>teleport</c>), the body's velocity is cleared, levitation is
        /// cancelled (<c>levit = 0</c>), and a target in sight triggers the state 5 ambush pause with
        /// <c>aiSpok = 0</c> (<see cref="TryFindTargetAfterTeleport"/>).
        /// </summary>
        private bool TryActPort(bool randomRoomOnly, int tickIndex)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return false;
            if (!_isAirRobotFamily || _airFamily != RobotAirFamily.Eqd) return false;
            if (_controller == null || !_controller.IsAlive || IsReplicatedMirror) return false;
            if (_tileQuery == null || _tileQuery.Room == null) return false;
            if (_tPort > 0 || _kolPort <= 0) return false;

            RoomInstance room = _tileQuery.Room;
            float tile = TileQueryConstants.TileSize;
            float limitX = room.width * tile;
            float limitY = room.height * tile;

            Vector2 sizePx = _controller.SpriteSizePixels;
            float widthPx = sizePx.x > 0f ? sizePx.x : 40f;
            float heightPx = sizePx.y > 0f ? sizePx.y : 50f;

            Vector2 origin = _tileQuery.OriginPixel;
            ResolvePortTarget(out Vector2 targetWorldPx, out int targetFacing);

            Vector2 targetLocalPort = targetWorldPx - origin;
            Vector2 targetAs3 = RobotTeleportRules.PortToAs3Local(targetLocalPort, limitY);

            for (int attempt = 1; attempt <= RobotTeleportRules.MaxAttempts; attempt++)
            {
                Vector2 candidateAs3 = RobotTeleportRules.PickDestinationAs3(
                    attempt,
                    randomRoomOnly,
                    targetAs3,
                    targetFacing,
                    limitX,
                    limitY,
                    widthPx,
                    heightPx,
                    tile,
                    () => UnityEngine.Random.value);

                Vector2 candidateWorldPx =
                    RobotTeleportRules.As3ToPortLocal(candidateAs3, limitY) + origin;

                if (!CanRobotTeleportTo(candidateWorldPx, widthPx, heightPx)) continue;

                ExecutePortTeleport(candidateWorldPx, widthPx, heightPx, tickIndex);
                return true;
            }

            return false;
        }

        private void ResolvePortTarget(out Vector2 targetWorldPx, out int targetFacing)
        {
            UnitController target = _blackboard.TargetUnit;
            if (target == null)
            {
                target = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
            }

            if (target != null)
            {
                targetWorldPx = (Vector2)target.transform.position * TileQueryConstants.UnitToPixel;
                targetFacing = target.FacingDirection >= 0 ? 1 : -1;
                return;
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                targetWorldPx = _blackboard.LastKnownTargetPosition;
                targetFacing = _blackboard.FacingDirection >= 0 ? 1 : -1;
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                targetWorldPx = _blackboard.LastHeardNoisePosition;
                targetFacing = _blackboard.FacingDirection >= 0 ? 1 : -1;
                return;
            }

            targetWorldPx = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            targetFacing = _controller != null && _controller.FacingDirection < 0 ? -1 : 1;
        }

        private bool CanRobotTeleportTo(Vector2 worldPx, float widthPx, float heightPx)
        {
            float halfWidth = widthPx * 0.5f;

            if (_motor != null)
            {
                return _motor.CanTeleportTo(worldPx.x, worldPx.y, halfWidth, heightPx);
            }

            RoomInstance room = _tileQuery != null ? _tileQuery.Room : null;
            if (room == null) return false;

            Vector2 origin = _tileQuery.OriginPixel;
            var bounds = new Rect(worldPx.x - halfWidth, worldPx.y, widthPx, heightPx);

            // Same predicate as TilePhysicsController.CanTeleportTo: solid walls block, one-way
            // platforms are passed through (`collisionAll` with the robot's default `throu == false`
            // would collide with shelves, but the teleport is checked against solid tiles first and
            // the port's CanTeleportTo has always treated shelves as pass-through for landing).
            return !TileCollisionMath.CheckCollision(
                room, bounds, origin.x, origin.y,
                TileQueryConstants.PorogGrounded,
                isTransparent: false,
                canFallThroughPlatforms: true,
                velocityY: 0f);
        }

        private void ExecutePortTeleport(Vector2 destinationWorldPx, float widthPx, float heightPx, int tickIndex)
        {
            Vector2 oldFeetPx = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            Vector2 oldCentre = oldFeetPx + new Vector2(0f, heightPx * 0.5f);

            // AS3 Unit.teleport (:2804-2826): departure flash `tele` with the body box as its spread
            // and 30 particles, then `setPos`, then arrival `teleport`.
            _controller.EmitParticle("tele", oldCentre, new PFE.Systems.Particles.ParticleSpec
            {
                RX = widthPx,
                RY = heightPx,
                Kol = RobotTeleportRules.DepartureParticleCount,
            });

            if (_motor != null)
            {
                _motor.TeleportTo(destinationWorldPx.x, destinationWorldPx.y);
            }
            else
            {
                transform.position = destinationWorldPx * TileQueryConstants.PixelToUnit;
            }

            _controller.SetVelocityPixelsPerFrame(Vector2.zero);
            if (_controller.IsLevitated)
            {
                _controller.SetLevitated(false);
            }

            Vector2 newCentre = destinationWorldPx + new Vector2(0f, heightPx * 0.5f);
            _controller.EmitParticle("teleport", newCentre);
            RobotCtrl?.Sound?.Play("teleport", destinationWorldPx * TileQueryConstants.PixelToUnit);

            // Toggle the replicated teleport event so a client snaps and plays the same flashes.
            _replicatedEvents ^= SimUnitState.RobotEventTeleport;

            bool foundTarget = TryFindTargetAfterTeleport(tickIndex) && _blackboard.TargetUnit != null;

            if (foundTarget)
            {
                if (_currentState != EnemyAIState.Alert)
                {
                    SetState(EnemyAIState.Alert);
                }

                // `aiSpok = 0; aiState = 5; storona = celX > X ? 1 : -1; aiTCh =
                // floor(random*30)+20; t_port = floor(random*90+150);` (:557-562).
                _blackboard.AlertTimerTicks = 0;
                _familyState = 5;
                _portAmbush = true;

                Vector2 celPx = GetCelPositionPixels();
                ApplyFacing(celPx.x > destinationWorldPx.x ? 1 : -1);

                _aiTCh = RobotTeleportRules.AmbushPauseTicks(
                    UnityEngine.Random.Range(0, RobotTeleportRules.AmbushPauseSpanTicks));
                _tPort = RobotTeleportRules.CooldownAfterTeleport(
                    true, UnityEngine.Random.Range(0, RobotTeleportRules.CooldownRollSpan));
            }
            else
            {
                _tPort = RobotTeleportRules.CooldownAfterTeleport(
                    false, UnityEngine.Random.Range(0, RobotTeleportRules.CooldownRollSpan));
            }

            _kolPort--;
        }

        /// <summary>
        /// AS3 <c>if(findCel(true) &amp;&amp; Boolean(celUnit))</c> (<c>UnitAIRobot.as:556-563</c>). In
        /// a live room this forces a sensor sample on the new position, bypassing the ten-tick
        /// cadence but keeping the observation-meter gate; a headless fixture with no view registry
        /// keeps whatever target the blackboard already carries.
        /// </summary>
        private bool TryFindTargetAfterTeleport(int tickIndex)
        {
            if (_controller == null) return false;

            if (_controller.ViewRegistry == null)
            {
                return _blackboard.TargetUnit != null
                       && _blackboard.HasLineOfSight
                       && _blackboard.TargetUnit.IsAlive;
            }

            RefreshTargetCandidates(tickIndex);

            int interval = _sensors.RaycastThrottleInterval;
            int forcedTick = tickIndex;
            if (interval > 1)
            {
                forcedTick = (EnemySensors.RaycastPhase - _sensors.RaycastStagger) % interval;
                if (forcedTick < 0) forcedTick += interval;
            }

            _sensors.Evaluate(
                _blackboard,
                GetEyePositionPixels(),
                _blackboard.FacingDirection,
                _tileQuery,
                _targetCandidates,
                forcedTick,
                GetSightRayOriginPixels());

            return _blackboard.TargetUnit != null
                   && _blackboard.HasLineOfSight
                   && _blackboard.TargetUnit.IsAlive;
        }

        /// <summary>
        /// <c>if(Y &gt; loc.spaceY * World.tileY - 80) throu = false;</c> (<c>UnitAIRobot.as:486-489</c>),
        /// asserted every live tick so the drop-through level matches AS3's <c>throu</c> flag.
        /// </summary>
        private void UpdateAirRobotDropThrough()
        {
            if (_controller == null) return;

            if (_tileQuery != null && _tileQuery.Room != null)
            {
                float roomLocalFeetY = transform.position.y * TileQueryConstants.UnitToPixel
                                       - _tileQuery.OriginPixel.y;
                if (RobotMovementRules.IsNearRoomFloor(roomLocalFeetY))
                {
                    _dropThrough = false;
                }
            }

            SetDropThroughPlatforms(_dropThrough);
        }

        /// <summary>
        /// Mechanical footsteps вЂ” AS3 <c>UnitPon.sndStep</c> (<c>UnitPon.as:82-206</c>): <c>mat == 1</c>
        /// selects the <c>metalstep</c> pool, the frame-offset table per gait picks variant 1..4 and
        /// half the samples carry the <c>a</c> suffix. Only <c>UnitProtect</c> (<c>:84, :93</c>) and
        /// <c>UnitEqd</c> (<c>:70, :79, :84</c>) call it in <c>animate()</c>, so only those two
        /// families emit here. Volume is <c>footstepVol * stepVol = 0.1</c> over the 0.4 reference,
        /// the same 0.25 the player handler uses.
        /// </summary>
        private void UpdateRobotFootsteps()
        {
            if (!_isAirRobotFamily || _controller == null || !_controller.IsGrounded) return;
            if (_airFamily != RobotAirFamily.Protect && _airFamily != RobotAirFamily.Eqd) return;

            UnitAnimator animator = _animator;
            if (animator == null) return;

            string state = animator.StateName;
            int frame = animator.CurrentFrame;

            if (string.Equals(state, _lastFootstepState, StringComparison.Ordinal)
                && frame == _lastFootstepFrame)
            {
                return;
            }

            _lastFootstepState = state;
            _lastFootstepFrame = frame;

            int variant = RobotMovementRules.FootstepVariant(state, frame);
            if (variant <= 0) return;

            ISoundService sound = RobotCtrl != null ? RobotCtrl.Sound : null;
            if (sound == null) return;

            string suffix = UnityEngine.Random.value < 0.5f ? "a" : "";
            sound.Play("metalstep" + variant + suffix, (Vector2)transform.position, 0.25f);
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.control()</c> states 3/4 (<c>UnitAIRobot.as:224-244, 297-311,
        /// 433-493</c>): the robot walks straight at <c>celX</c> at <c>walkSpeed</c> and calls
        /// <c>attack()</c> every tick while <c>enemyAct &gt;= 3</c>. There is no stand-off band, no
        /// back-off, and losing <c>celUnit</c> does not skip the attack вЂ” <c>celX</c>/<c>celY</c>
        /// survive the sighting.
        /// </summary>
        private void TickAirRobotCombatChase(int tickIndex)
        {
            // State 3 (long chase) vs 4 (short chase) is re-rolled each `aiTCh` cycle (:224-244).
            if (_aiTCh <= 0)
            {
                _aiTCh = RerollAirRobotCombatState();
            }

            UpdateAirRobotTraversal(tickIndex);

            // `storona = celX > X ? 1 : -1` (:484) вЂ” the body faces the cel every state 3/4 tick,
            // independently of the latched `aiNapr` that drives the movement.
            Vector2 celPx = GetCelPositionPixels();
            float selfX = transform.position.x * TileQueryConstants.UnitToPixel;
            ApplyFacing(celPx.x > selfX ? 1 : -1);

            MoveHorizontal(_aiNapr * _chaseSpeed);   // walkSpeed (:303)

            // `if((aiState == 3 || aiState == 4) && World.w.enemyAct >= 3) attack();` (:490-493) вЂ”
            // no range gate: the subclass `attack()` applies its own boxes.
            if (EnemyActivity.Value >= EnemyActivity.Full)
            {
                ExecuteAttackAction();
            }
        }

        protected override bool IsTargetInAttackRange()
        {
            if (_blackboard.TargetUnit == null) return false;

            if (_isAirRobotFamily)
            {
                // UnitAIRobot.attack() carries its own ranges and never gates on detectionDistance.
                return true;
            }

            if (_kind == RobotKind.Vortex || _kind == RobotKind.Roller
                || _kind == RobotKind.Msp || _kind == RobotKind.SpriteBot)
            {
                // Each bespoke small robot's attack() carries its own contact/self-destruct window.
                return true;
            }

            return _blackboard.TargetDistance <= _combatRangePixels && _blackboard.HasLineOfSight;
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.attack()</c> (<c>UnitAIRobot.as:583-601</c>) вЂ” hold the trigger for this
        /// tick on the oracle's burst cadence, instead of fabricating one damage report per cooldown.
        /// </summary>
        /// <remarks>
        /// <para><b>What the oracle does, verbatim:</b></para>
        /// <code>
        /// if(aiAttackOch == 0 &amp;&amp; shok &lt;= 0 &amp;&amp; isrnd(0.1)) currentWeapon.attack();
        /// if(aiAttackOch &gt; 0) {
        ///    if(aiAttackT &lt;= 0) aiAttackT = Math.round((Math.random() * 0.4 + 0.8) * aiAttackOch);
        ///    if(aiAttackT &gt; aiAttackOch * 0.25) currentWeapon.attack();
        ///    --aiAttackT;
        /// }
        /// </code>
        /// <para>The port's equivalent of <c>currentWeapon.attack()</c> is
        /// <see cref="SetWeaponTrigger"/>, the same seam the ArmedShooter family uses: the weapon's own
        /// <c>t_attack</c> paces the individual rounds, so this method only decides whether the trigger
        /// is down <i>this</i> tick.</para>
        ///
        /// <para><b>The direct-damage body is kept as the unarmed fallback, not as the normal path.</b>
        /// It now runs only for a robot with no mount: the five contact robots (<c>spritebot</c>,
        /// <c>vortex</c>, <c>roller</c>, <c>roller2</c>, <c>msp</c>, whose rows author no
        /// <c>&lt;w&gt;</c>), a row whose candidates all failed the difficulty gate, or a bare test spawn
        /// with no weapon services. Deleting it would make those units harmless; leaving it as the
        /// primary path is what made every armed robot harmless <i>as a shooter</i> вЂ” a robobrain hit for
        /// its row's generic <c>damage</c> with no bolt, no flare and no report.</para>
        /// </remarks>
        protected override void ExecuteAttackAction()
        {
            if (_controller == null || !_controller.IsAlive) return;

            if (_kind == RobotKind.Roller)
            {
                ExecuteRollerAttack();
                return;
            }

            if (_kind == RobotKind.Vortex)
            {
                ExecuteVortexAttack();
                return;
            }

            if (_kind == RobotKind.Msp)
            {
                ExecuteMspAttack();
                return;
            }

            if (_kind == RobotKind.SpriteBot)
            {
                ExecuteSpriteBotAttack();
                return;
            }

            // The two subclasses that override `attack()` outright. Both are checked BEFORE the generic
            // path because they replace it rather than extend it вЂ” gutsy never runs the plain duty
            // cycle, and sentinel never runs a cadence at all.
            if (_secondaryKind == RobotSecondaryKind.Flamer)
            {
                ExecuteGutsyAttack();
                return;
            }

            if (_secondaryKind == RobotSecondaryKind.Rocket)
            {
                ExecuteSentinelAttack();
                return;
            }

            // No noise here. The oracle makes a robot audible exactly twice per shot cycle, and
            // neither happens at the decision point:
            //   * the SHOT  вЂ” `Weapon.as:1579` `owner.makeNoise(this.noise, true)`, from the
            //                 weapon's own `<snd noise>`, which `ProjectileSpawner.AnnounceShot`
            //                 already emits from the ShotPlan (see ShotCues.NoiseRadius);
            //   * the CRASH вЂ” `Unit.as:3284`, same value, when the round hits a wall.
            // The old `MakeNoise(250, true)` here ran BEFORE the cooldown gate, so it charged the
            // robot once per decision tick вЂ” noise with no shot behind it, at an invented radius.
            // grep for `makeNoise` across the oracle's units returns zero hits in any brain: the
            // complete caller set is movement/landing (Unit.as:3083-3099, :2360-2368), budilo
            // (:4276), the shot (Weapon.as:1581), the wall crash (:3284) and doors
            // (Interact.as:1312). An archetype-level fire noise is not in that set.

            RobotController robot = RobotCtrl;
            EnemyWeaponMount mount = robot != null ? robot.WeaponMount : null;

            if (mount != null)
            {
                float och = _burstCooldownTicks;

                if (och <= 0f)
                {
                    // "No cooldown" weapons fire on a flat 10% chance per tick вЂ” and this is the ONLY
                    // arm the oracle guards with `shok <= 0` (`UnitAIRobot.as:585`:
                    // `if(this.aiAttackOch == 0 && shok <= 0 && isrnd(0.1))`). The `aiAttackOch > 0`
                    // arm below carries no such test, so a stunned robot with a cadence weapon keeps
                    // firing in the original. Copying that asymmetry rather than "fixing" it: a robot
                    // runs at `aiAttackOch = 100` (`:26`) and never reaches this line at all, which is
                    // why the difference is invisible until a weapon authors `och='0'`.
                    if (_blackboard.ShockTimerTicks > 0) return;

                    if (UnityEngine.Random.value < 0.1f) SetWeaponTrigger(true);
                    return;
                }

                if (_attackTimer <= 0)
                {
                    _attackTimer = Mathf.RoundToInt((UnityEngine.Random.value * 0.4f + 0.8f) * och);
                }

                if (_attackTimer > och * 0.25f) SetWeaponTrigger(true);

                _attackTimer--;
                return;
            }

            // в”Ђв”Ђ Unarmed fallback в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // A robot with no mount can only hurt what its body overlaps вЂ” AS3's `attKorp` is an
            // AABB test, never a ranged report at the detection budget.
            if (_blackboard.TargetUnit == null) return;

            _controller.TryContactAttack(_blackboard.TargetUnit, 1f);
        }

        /// <summary>
        /// Hold or release the rolled weapon's trigger, aiming it at the target while it fires.
        ///
        /// <para><b>The aim is in Unity world units and must not be scaled.</b> <c>TargetDeltaX/Y</c>
        /// really are pixels, but they are the AI's range units; <c>WeaponHoldPointMath</c> and
        /// <c>RangedWeaponController</c> both resolve in world units, and a <c>* 100f</c> here is the
        /// documented cause of the alicorn's "fires at 45В° to the right" bug.</para>
        /// </summary>
        protected virtual void SetWeaponTrigger(bool firing)
        {
            RobotController robot = RobotCtrl;
            if (robot == null) return;

            EnemyWeaponMount mount = robot.WeaponMount;
            if (mount == null) return;

            if (firing)
            {
                if (_blackboard.TargetUnit != null)
                {
                    // `setCel`'s point, not the target's origin: `celY = Y - scY/2` (`Unit.as:4708`) is the
                    // middle of her body, and `transform.position` is her feet. The old form fired the
                    // flamethrower and the plasma bolt into the floor tile she stands on.
                    mount.SetAimTarget(EnemySensors.GetUnitAimWorld(_blackboard.TargetUnit));
                }
                else if (_blackboard.HasLastKnownTargetPosition)
                {
                    mount.SetAimTarget(ResolveAimWorldPoint());
                }
            }

            mount.SetFiring(firing);
        }

        /// <summary>
        /// Maintain <c>celX</c>/<c>celY</c> on the gun mounts every engaged tick вЂ” AS3 rewrites the
        /// unit's <c>cel</c> each <c>control()</c> frame (<c>UnitAIRobot.as:289-302, 482-485</c>) and
        /// every <c>Weapon.actions()</c> reads it. The port used to call <c>SetAimTarget</c> only on
        /// the ticks the trigger was held, so the barrel stopped tracking between bursts.
        /// </summary>
        private void UpdateWeaponAim()
        {
            RobotController robot = RobotCtrl;
            if (robot == null) return;

            if (_currentState != EnemyAIState.Alert &&
                _currentState != EnemyAIState.CombatChase &&
                _currentState != EnemyAIState.Attack)
            {
                return;
            }

            if (_blackboard.TargetUnit == null && !_blackboard.HasLastKnownTargetPosition &&
                !_blackboard.HasHeardNoise)
            {
                return;
            }

            Vector2 aimWorld = ResolveAimWorldPoint();

            EnemyWeaponMount primary = robot.WeaponMount;
            if (primary != null) primary.SetAimTarget(aimWorld);

            EnemyWeaponMount secondary = robot.SecondaryMount;
            if (secondary != null) secondary.SetAimTarget(aimWorld);
        }

        /// <summary>
        /// <c>UnitGutsy.attack()</c> (<c>UnitGutsy.as:121-146</c>) вЂ” the flamethrower is the weapon it
        /// fights with, and the plasma is only a long-range fallback.
        /// </summary>
        /// <remarks>
        /// <code>
        /// if(celDX &lt; 100 &amp;&amp; celDX &gt; -100 &amp;&amp; celDY &lt; 80 &amp;&amp; celDY &gt; -80 &amp;&amp; celUnit) attKorp(celUnit,1);
        /// if(celDX &lt; 300 &amp;&amp; celDX &gt; -300 &amp;&amp; celDY &lt; 300 &amp;&amp; celDY &gt; -300 || aiAttackT &gt; 0) {
        ///    if(aiAttackOch &gt; 0) {
        ///       if(aiAttackT &lt;= 0) aiAttackT = Math.round((random*0.4 + 0.8) * aiAttackOch);
        ///       if(aiAttackT &gt; aiAttackOch * 0.25) this.dopWeapon.attack();
        ///       --aiAttackT;
        ///    }
        /// }
        /// else if(isrnd(0.1)) currentWeapon.attack();
        /// </code>
        /// <para><b>Note what is NOT here:</b> the base class's <c>aiAttackOch == 0</c> arm. Gutsy's
        /// whole duty cycle is inside <c>if(aiAttackOch &gt; 0)</c>, so a gutsy with an <c>och</c> of 0
        /// simply never fires the flamethrower вЂ” it falls through to the 10 % plasma roll.</para>
        /// </remarks>
        protected virtual void ExecuteGutsyAttack()
        {
            Vector2 d = TargetDelta();

            // AS3 spells the null test out: `вЂ¦ && Boolean(celUnit)`. `TargetDelta()` is zero when there
            // is no target, and zero is inside every box, so omitting the test would make an unarmed
            // gutsy bite at the origin.
            if (_blackboard.TargetUnit != null && Mathf.Abs(d.x) < 100f && Mathf.Abs(d.y) < 80f)
            {
                _controller.TryContactAttack(_blackboard.TargetUnit, 1f);
            }

            float och = _burstCooldownTicks;
            bool inBox = Mathf.Abs(d.x) < 300f && Mathf.Abs(d.y) < 300f;

            // The oracle's shape, including the arm that does NOTHING: when `aiAttackOch == 0` the
            // outer `if` is still entered but its body is skipped, so the `else if` plasma roll is
            // unreachable while the target is inside the box. Folding `och > 0` into the outer
            // condition instead would let an `och`-less gutsy spray plasma at point-blank range.
            if (inBox || _attackTimer > 0)
            {
                if (och > 0f)
                {
                    if (_attackTimer <= 0)
                    {
                        _attackTimer = Mathf.RoundToInt((UnityEngine.Random.value * 0.4f + 0.8f) * och);
                    }

                    if (_attackTimer > och * 0.25f) SetSecondaryTrigger(true);

                    _attackTimer--;
                }

                return;
            }

            if (UnityEngine.Random.value < 0.1f) SetWeaponTrigger(true);
        }

        /// <summary>
        /// <c>UnitSentinel.attack()</c> (<c>UnitSentinel.as:119-130</c>) вЂ” the primary fires every
        /// frame and the rocket only when the target is outside 160Г—80.
        /// </summary>
        /// <remarks>
        /// <code>
        /// if(celDX &lt; 100 &amp;&amp; celDX &gt; -100 &amp;&amp; celDY &lt; 80 &amp;&amp; celDY &gt; -80 &amp;&amp; celUnit) attKorp(celUnit,1);
        /// currentWeapon.attack();
        /// if(celUnit &amp;&amp; !(celDX &lt; 160 &amp;&amp; celDX &gt; -160 &amp;&amp; celDY &lt; 80 &amp;&amp; celDY &gt; -80)) this.dopWeapon.attack();
        /// </code>
        /// <para><b><c>currentWeapon.attack()</c> with no cadence is correct, not a bug:</b> the weapon's
        /// own <c>rapid</c> paces the rounds, and holding the trigger every frame is exactly what the
        /// player's weapon does. A sentinel's gatling is therefore gated by its 2-frame <c>rapid</c>, not
        /// by the brain.</para>
        /// </remarks>
        protected virtual void ExecuteSentinelAttack()
        {
            Vector2 d = TargetDelta();

            if (_blackboard.TargetUnit != null && Mathf.Abs(d.x) < 100f && Mathf.Abs(d.y) < 80f)
            {
                _controller.TryContactAttack(_blackboard.TargetUnit, 1f);
            }

            SetWeaponTrigger(true);

            // `Boolean(celUnit) && !(вЂ¦)` вЂ” the rocket needs a target AND distance. Without the null
            // test, `TargetDelta()`'s zero vector reads as point-blank and the sentinel never launches.
            if (_blackboard.TargetUnit != null
                && !(Mathf.Abs(d.x) < 160f && Mathf.Abs(d.y) < 80f))
            {
                SetSecondaryTrigger(true);
            }
        }

        /// <summary>
        /// AS3 <c>celX - X, celY - Y</c> in pixels: the live target's delta when there is one, else
        /// the delta to the last-known point вЂ” <c>cel</c> survives a lost sighting
        /// (<c>UnitAIRobot.as:289-290</c>), so the range boxes in <c>attack()</c> keep working.
        /// </summary>
        private Vector2 TargetDelta()
        {
            if (_blackboard.TargetUnit != null)
            {
                return new Vector2(_blackboard.TargetDeltaX, _blackboard.TargetDeltaY);
            }

            if (_blackboard.HasLastKnownTargetPosition && _controller != null)
            {
                Vector2 selfPx = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel;
                return _blackboard.LastKnownTargetPosition - selfPx;
            }

            return Vector2.zero;
        }

        /// <summary>Hold or release the secondary weapon's trigger, aiming it while it fires.</summary>
        protected virtual void SetSecondaryTrigger(bool firing)
        {
            RobotController robot = RobotCtrl;
            if (robot == null) return;

            EnemyWeaponMount mount = robot.SecondaryMount;
            if (mount == null) return;

            if (firing)
            {
                if (_blackboard.TargetUnit != null)
                {
                    // Same point as the primary вЂ” the oracle's `celX`/`celY` is one field per unit, so
                    // `dopWeapon` and `currentWeapon` always read the same aim (`Unit.as:364`).
                    mount.SetAimTarget(EnemySensors.GetUnitAimWorld(_blackboard.TargetUnit));
                }
                else if (_blackboard.HasLastKnownTargetPosition)
                {
                    mount.SetAimTarget(ResolveAimWorldPoint());
                }
            }

            mount.SetFiring(firing);
        }

        /// <summary>
        /// Release last tick's secondary trigger, beside <see cref="SetWeaponTrigger"/>'s release.
        /// A robot with no secondary pays one null check.
        /// </summary>
        protected virtual void ReleaseSecondaryTrigger()
        {
            RobotCtrl?.SecondaryMount?.SetFiring(false);
        }

        // в”Ђв”Ђ IReplicatedUnitExtras (ROBOT-10) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        public void StampReplicatedExtras(ref SimUnitState state)
        {
            byte flags = 0;
            switch (_kind)
            {
                case RobotKind.Drone:
                    if (_droneAggressive) flags |= SimUnitState.RobotFlagDroneAggressive;
                    state.RobotState = (byte)Mathf.Clamp(_droneAiState, 0, 255);
                    state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(
                        DroneRules.VisualRotationDegrees(_droneBr, _controller != null && _controller.FacingDirection < 0 ? -1 : 1));
                    break;

                case RobotKind.SpriteBot:
                    if (_spriteBotHostile) flags |= SimUnitState.RobotFlagSpriteBotHostile;
                    state.RobotState = _spriteBotHostile ? (byte)1 : (byte)0;
                    break;

                case RobotKind.Roller:
                    if (_rollerFrame > 1) flags |= SimUnitState.RobotFlagRollerAggro;
                    state.RobotState = (byte)Mathf.Clamp(_rollerFrame, 0, 255);
                    state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(_rollerRotationDeg);
                    break;

                case RobotKind.Vortex:
                    state.RobotState = (byte)Mathf.Clamp(_vortexSteerState, 0, 255);
                    state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(
                        RobotSmallRobotRules.VortexVisualRotationDegrees(
                            _vortexSpinBr, _controller != null && _controller.FacingDirection < 0 ? -1 : 1));
                    break;

                case RobotKind.Msp:
                    state.RobotAux |= _mspFixed
                        ? SimUnitState.RobotAuxMspFixed
                        : (byte)0;
                    state.RobotAux |= !_isDormant
                        ? SimUnitState.RobotAuxMspAwake
                        : (byte)0;
                    state.RobotState = (byte)(((_mspCep & 0x07) << 4) | (_mspState & 0x0F));
                    break;
            }

            state.RobotFlags |= flags;
            state.RobotLamp = (byte)Mathf.Clamp(LampStateIndex, 0, 255);

            RobotController controller = RobotCtrl;
            TrackReplicatedShots(controller != null ? controller.WeaponMount : null,
                                 controller != null ? controller.SecondaryMount : null);
            state.RobotEvents = _replicatedEvents;
        }

        public void ApplyReplicatedExtras(in SimUnitState state)
        {
            if (_animator == null) _animator = GetComponentInChildren<UnitAnimator>(true);

            byte changed = _mirroredEventsInitialized
                ? (byte)(state.RobotEvents ^ _lastMirroredEvents)
                : (byte)0;
            _mirroredEventsInitialized = true;
            _lastMirroredEvents = state.RobotEvents;

            float angleDegrees = SimUnitState.DecodeRobotAngleDegrees(state.RobotAngle);

            switch (_kind)
            {
                case RobotKind.Drone:
                    _droneInitialized = true;
                    _droneAggressive = (state.RobotFlags & SimUnitState.RobotFlagDroneAggressive) != 0;
                    _droneAiState = state.RobotState;
                    if (_animator != null) _animator.SetVisualRotationDegrees(angleDegrees);
                    break;

                case RobotKind.SpriteBot:
                    _spriteBotHostile = (state.RobotFlags & SimUnitState.RobotFlagSpriteBotHostile) != 0;
                    _familyState = _spriteBotHostile ? 1 : 0;
                    if (_animator != null)
                    {
                        int cell = _spriteBotHostile
                            ? RobotSmallRobotRules.SpriteBotHostileCell
                            : RobotSmallRobotRules.SpriteBotCalmCell;
                        if (_animator.SheetCellCount > cell) _animator.SetForcedCell(cell);
                    }
                    break;

                case RobotKind.Roller:
                    int frame = state.RobotState & 0x0F;
                    if (frame < 1) frame = 1;
                    _rollerFrame = frame;
                    _familyState = frame > 1 ? 1 : 0;
                    _rollerRotationDeg = angleDegrees;
                    if (_animator != null)
                    {
                        if (_animator.SheetCellCount >= frame) _animator.SetForcedCell(frame - 1);
                        _animator.SetVisualRotationDegrees(angleDegrees);
                    }
                    break;

                case RobotKind.Vortex:
                    _vortexSteerState = state.RobotState;
                    _familyState = _vortexSteerState;
                    if (_animator != null) _animator.SetVisualRotationDegrees(angleDegrees);
                    break;

                case RobotKind.Msp:
                    _mspInitialized = true;
                    _mspMountResolved = true;
                    _mspCep = (state.RobotState >> 4) & 0x07;
                    _mspState = state.RobotState & 0x0F;
                    _mspFixed = (state.RobotAux & SimUnitState.RobotAuxMspFixed) != 0;
                    _isDormant = (state.RobotAux & SimUnitState.RobotAuxMspAwake) == 0;
                    _familyState = _mspState;
                    ApplyMspMountVisual();
                    break;
            }

            RobotCtrl?.ApplyReplicatedVariantVisual();

            if ((changed & SimUnitState.RobotEventTeleport) != 0) PlayMirroredTeleportCue(in state);
            if ((changed & SimUnitState.RobotEventMuzzle) != 0) PlayMirroredMuzzleCue();
            if ((changed & SimUnitState.RobotEventHit) != 0) PlayMirroredHitCue();
            if ((changed & SimUnitState.RobotEventVortexCut) != 0) PlayMirroredVortexCutCue();
        }

        public void ApplyMirroredDeath()
        {
            if (_controller == null) return;

            RobotController controller = RobotCtrl;
            controller?.WeaponMount?.SetHeldVisualVisible(false);
            controller?.SecondaryMount?.SetHeldVisualVisible(false);

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);

            if (_isAirRobotFamily)
            {
                bool sentinel = _secondaryKind == RobotSecondaryKind.Rocket;
                int metalParts = sentinel ? 12 : 4;
                for (int i = 0; i < metalParts; i++) _controller.EmitParticle("metal", centre);
                _controller.EmitParticle(sentinel ? "expl" : "miniexpl", centre);
                return;
            }

            bool plasmaRoller = _kind == RobotKind.Roller && RobotCtrl != null
                && RobotCtrl.Definition != null
                && RobotSmallRobotRules.IsRoller2(RobotCtrl.Definition.id);
            if (_kind == RobotKind.Msp || plasmaRoller)
            {
                for (int i = 0; i < 4; i++) _controller.EmitParticle("metal", centre);
                _controller.EmitParticle("expl", centre);
                return;
            }

            for (int i = 0; i < 4; i++) _controller.EmitParticle("metal", centre);
            _controller.EmitParticle("miniexpl", centre);
        }

        private void TrackReplicatedShots(EnemyWeaponMount primary, EnemyWeaponMount secondary)
        {
            int shots = (primary != null ? primary.ShotsFired : 0)
                + (secondary != null ? secondary.ShotsFired : 0);
            if (shots > _lastReplicatedShots)
            {
                _replicatedEvents ^= SimUnitState.RobotEventMuzzle;
            }
            _lastReplicatedShots = shots;
        }

        private void PlayMirroredMuzzleCue()
        {
            if (_controller == null) return;

            RobotController controller = RobotCtrl;
            EnemyWeaponMount mount = controller != null && controller.WeaponMount != null
                ? controller.WeaponMount
                : controller != null ? controller.SecondaryMount : null;
            string flare = mount != null && mount.Definition != null ? mount.Definition.muzzleFlareId : null;
            if (string.IsNullOrEmpty(flare)) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle(flare, centre);
        }

        private void PlayMirroredHitCue()
        {
            if (_controller == null) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle("iskr_bul", centre);
            RobotCtrl?.Sound?.Play("hit_metal", transform.position);
        }

        private void PlayMirroredVortexCutCue()
        {
            if (_controller == null) return;

            Vector2 feetPx = FeetPixels;
            int facing = _controller.FacingDirection >= 0 ? 1 : -1;
            _controller.EmitParticle(
                RobotSmallRobotRules.VortexCutSparkId,
                RobotSmallRobotRules.VortexCutSparkPosition(feetPx, facing),
                new ParticleSpec
                {
                    Kol = UnityEngine.Random.Range(
                        RobotSmallRobotRules.VortexCutSparkMin,
                        RobotSmallRobotRules.VortexCutSparkMaxExclusive),
                });
            RobotCtrl?.Sound?.Play(RobotSmallRobotRules.VortexCutSoundId, transform.position);
        }

        private void PlayMirroredTeleportCue(in SimUnitState state)
        {
            if (_controller == null) return;

            Vector2 size = _controller.SpriteSizePixels;
            float widthPx = size.x > 0f ? size.x : 40f;
            float heightPx = size.y > 0f ? size.y : 50f;

            Vector2 oldFeetPx = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            Vector2 oldCentre = oldFeetPx + new Vector2(0f, heightPx * 0.5f);
            _controller.EmitParticle("tele", oldCentre, new ParticleSpec
            {
                RX = widthPx,
                RY = heightPx,
                Kol = RobotTeleportRules.DepartureParticleCount,
            });

            Vector2 newWorldPx = WorldCoordinates.RoomLocalToWorld(
                new Vector2(state.Px, state.Py), _controller.Room);
            Vector2 newCentre = newWorldPx + new Vector2(0f, heightPx * 0.5f);
            _controller.EmitParticle("teleport", newCentre);
            RobotCtrl?.Sound?.Play("teleport", newCentre * TileQueryConstants.PixelToUnit);
        }

        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;

            if (!_controller.IsAlive)
            {
                return ResolveDeadAnimState();
            }

            if (_kind == RobotKind.Msp)
            {
                return RobotSmallRobotRules.MspAnimState(
                    _familyState, _controller.IsGrounded, _controller.IsLevitated);
            }

            if (_isDormant)
            {
                return "stay";
            }

            if (_kind == RobotKind.Drone)
            {
                return "fly";
            }

            if (_isAirRobotFamily)
            {
                return ResolveAirRobotAnimState();
            }

            if (_controller.IsGrounded)
            {
                float spd = CurrentHorizontalSpeedPixels();
                if (spd < 0.1f) return "stay";
                return _currentState == EnemyAIState.CombatChase && HasAnimState("run")
                    ? "run"
                    : "walk";
            }

            return "stay";
        }

        /// <summary>
        /// The robot family's death rows: dead &amp; grounded plays <c>"die"</c>; once that
        /// non-replaying clip stops, an archetype with a <c>"fall"</c> row steps to <c>"fall"</c>.
        /// Dead &amp; airborne plays <c>"death"</c> where the archetype authors that row, otherwise
        /// <c>"die"</c> (<c>UnitProtect.as:51-71</c>, <c>UnitEqd.as:37-57</c>,
        /// <c>UnitGutsy.as:77-87</c>, <c>UnitSentinel.as:74-80</c>, <c>UnitRobobrain.as:28-35</c>).
        /// </summary>
        private string ResolveDeadAnimState()
        {
            if (_controller.IsGrounded)
            {
                if (ShowingAnimState("fall")) return "fall";

                if (HasAnimState("fall") && ShowingAnimState("die") &&
                    _animator != null && _animator.IsStopped)
                {
                    return "fall";
                }

                return "die";
            }

            return HasAnimState("death") ? "death" : "die";
        }

        /// <summary>
        /// The five <c>extends UnitAIRobot</c> <c>animate()</c> bodies, ported per subclass:
        /// <list type="bullet">
        /// <item><c>UnitRobobrain.as:26-49</c> вЂ” aiState 0/4 "stay", else "walk".</item>
        /// <item><c>UnitProtect.as:47-122</c> вЂ” |dx| 0 stay, &lt;3 walk, else trot; airborne jump.</item>
        /// <item><c>UnitGutsy.as:74-102</c> вЂ” "stay" while alive.</item>
        /// <item><c>UnitSentinel.as:72-95</c> вЂ” grounded stay, airborne jump.</item>
        /// <item><c>UnitEqd.as:33-114</c> вЂ” |dx| 0 stay, &lt;4 walk, &gt;9 run, else trot; airborne jump.</item>
        /// </list>
        /// </summary>
        private string ResolveAirRobotAnimState()
        {
            switch (_airFamily)
            {
                case RobotAirFamily.Robobrain:
                    return (_familyState == 0 || _familyState == 4) ? "stay" : "walk";

                case RobotAirFamily.Gutsy:
                    return "stay";

                case RobotAirFamily.Sentinel:
                    if (_controller.IsGrounded) return "stay";
                    return HasAnimState("jump") ? "jump" : "stay";

                case RobotAirFamily.Protect:
                    if (!_controller.IsGrounded)
                    {
                        return HasAnimState("jump") ? "jump" : "stay";
                    }

                    float protectSpeed = CurrentHorizontalSpeedPixels();
                    if (protectSpeed <= StillSpeedEpsilon) return "stay";
                    return protectSpeed < 3f ? "walk" : "trot";

                case RobotAirFamily.Eqd:
                    if (!_controller.IsGrounded)
                    {
                        return HasAnimState("jump") ? "jump" : "stay";
                    }

                    float eqdSpeed = CurrentHorizontalSpeedPixels();
                    if (eqdSpeed <= StillSpeedEpsilon) return "stay";
                    if (eqdSpeed < 4f) return "walk";
                    return eqdSpeed > 9f && HasAnimState("run") ? "run" : "trot";
            }

            return "stay";
        }

        /// <summary>Below this the horizontal speed reads as AS3's <c>dx == 0</c> (standing).</summary>
        private const float StillSpeedEpsilon = 0.01f;

        private float CurrentHorizontalSpeedPixels()
        {
            return _controller != null ? Mathf.Abs(_controller.VelocityPixelsPerFrame.x) : 0f;
        }

        private bool HasAnimState(string as3Id)
        {
            UnitDefinition def = _controller != null ? _controller.Definition : null;
            return def != null && def.animations != null && def.animations.Get(as3Id).HasFrames;
        }
    }
}
