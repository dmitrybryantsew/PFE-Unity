using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Sim.Units;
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
    /// Which subclass <c>attack()</c> this robot runs — AS3 gives <c>UnitGutsy</c>
    /// (<c>:121-146</c>) and <c>UnitSentinel</c> (<c>:119-130</c>) their own overrides, and both differ
    /// from <c>UnitAIRobot.attack()</c> in more than the secondary weapon: gutsy fires the
    /// <i>flamethrower</i> on the duty cycle and the primary only at long range, and sentinel fires the
    /// primary <b>every frame</b> plus the rocket when the target is outside 160×80.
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
    /// Robot enemy brain — a high-fidelity port of AS3 <c>fe/unit/UnitAIRobot.as</c> and small robot classes
    /// (UnitDron, UnitGutsy, UnitProtect, UnitSentinel, UnitSpriteBot, UnitVortex, UnitRoller, UnitMsp).
    /// </summary>
    public class RobotBrain : EnemyBrain
    {
        [SerializeField] protected RobotKind _kind = RobotKind.Standard;

        /// <summary>
        /// Which <c>attack()</c> override this robot runs — resolved from the unit id beside
        /// <see cref="Kind"/> in <c>ApplyDefinitionTuning</c>. Defaults to
        /// <see cref="RobotSecondaryKind.None"/>, i.e. <c>UnitAIRobot.attack()</c>.
        /// </summary>
        [SerializeField] protected RobotSecondaryKind _secondaryKind = RobotSecondaryKind.None;
        /// <summary>
        /// Burst cadence in ticks — the robot family's <c>aiAttackOch</c> (<c>UnitAIRobot.as:31</c>,
        /// declared <c>100</c>).
        ///
        /// <para><b>A constant standing in for an unimported attribute, not a tuned value.</b> AS3 takes
        /// this from the unit's own <c>&lt;un och=…&gt;</c> node (the same read as the raider's,
        /// <c>UnitRaider.as:319-321</c>), and <c>UnitExtrasParser</c> deliberately imports only
        /// <c>res</c> from that node — see its remarks. Nothing should "balance" this number; closing the
        /// <c>&lt;un&gt;</c> import is what replaces it. No shipped robot row authors <c>och</c>, so 100
        /// is also what every robot in the game actually runs at.</para>
        ///
        /// <para>It used to be <c>40</c>, which was not the oracle's number and was not measured
        /// against anything — it was the interval between two fabricated damage reports.</para>
        /// </summary>
        [SerializeField] protected float _burstCooldownTicks = 100f;
        [SerializeField] protected float _combatRangePixels = 400f;

        /// <summary>
        /// AS3 <c>UnitAIRobot.aiDist</c> (<c>UnitAIRobot.as:28</c>, declared <c>1000</c>) — the commit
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
        /// shout back and wake the original shouter — a chain the oracle does not have.
        /// </summary>
        private bool _suppressAlarmShout;

        protected int _aiTCh;

        /// <summary>
        /// AS3 <c>aiAttackT</c> (<c>UnitAIRobot.as:29</c>, declared <c>80</c>) — the burst's own
        /// countdown. <c>attack()</c> re-arms it to <c>round((rand * 0.4 + 0.8) * och)</c> when it
        /// reaches 0 and fires while it is above <c>och * 0.25</c>, which is what makes the robot fire
        /// in bursts with a pause between them rather than at a flat interval.
        /// </summary>
        protected int _attackTimer = 80;

        protected int _familyState;
        protected bool _isDormant;

        // ── Self-steering state: SpriteBot and Vortex ─────────────────────────────────────────────
        //
        // `UnitSpriteBot.control()` (:99-175) and `UnitVortex.control()` (:101-193) REPLACE the base
        // `control()` outright — neither calls `super.control()` — so in the oracle these two units
        // never run the shared state machine at all. The port's state machine still runs (it is what
        // acquires targets, ticks the mounts and picks the animation), so their steering is applied
        // AFTER `base.SimTick` and overwrites whatever movement the state machine asked for. That is
        // the same seam `UpdateDroneHover` already uses.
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


        public RobotKind Kind { get => _kind; set => _kind = value; }
        public RobotSecondaryKind SecondaryKind { get => _secondaryKind; set => _secondaryKind = value; }
        public RobotAirFamily AirFamily => _airFamily;
        public int FamilyState => _familyState;

        /// <summary>
        /// This unit as a <see cref="RobotController"/> — the holder of the rolled weapon and its mount.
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
        /// <c>UnitAIRobot.as:452-461</c> — a robot walks doors open, on the same
        /// <c>pumpObj.lock == 0 &amp;&amp; active &amp;&amp; action == 1</c> gate as the raider. Note the
        /// oracle uses <c>== 0</c> here where the raider uses <c>&lt;= 0</c>; both are "unlocked", and
        /// the shared port test (<c>lockValue &gt; 0</c> refuses) is the weaker of the two, which can only
        /// ever open a door the robot would not have — never the reverse.
        /// </summary>
        protected override bool CanOpenDoors => true;

        protected override void Awake()
        {
            base.Awake();
            ApplyDefinitionTuning();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            ApplyDefinitionTuning();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyDefinitionTuning();
        }

        protected virtual void ApplyDefinitionTuning()
        {
            if (_controller == null || _controller.Definition == null) return;
            UnitDefinition def = _controller.Definition;

            // The kind the deleted leaf controllers used to stamp in their Awake — resolved from the
            // unit id the spawner composed, like every other class fact. See UnitArchetypeRules.
            _kind = UnitArchetypeRules.RobotKindFor(def.id);
            _secondaryKind = UnitArchetypeRules.RobotSecondaryKindFor(def.id);

            _airFamily = ResolveAirRobotFamily(def.id);
            _isAirRobotFamily = _airFamily != RobotAirFamily.None;

            float spd = def.moveSpeed > 0 ? def.moveSpeed : 2f;

            if (_isAirRobotFamily)
            {
                // AS3 ratios, read off each `extends UnitAIRobot` constructor:
                //   UnitRobobrain.as:16-18 — walk = maxSpeed, run = maxSpeed*2, sit = maxSpeed
                //   UnitProtect.as:21-23   — walk = maxSpeed, sit = maxSpeed,   run = maxSpeed*3
                //   UnitGutsy.as:23-25     — walk = maxSpeed, run = maxSpeed*2, sit = maxSpeed*0.8
                //   UnitSentinel.as:23-25  — walk = maxSpeed, sit = maxSpeed,   run = maxSpeed*2
                //   UnitEqd.as:15-17       — walk = maxSpeed, sit = maxSpeed*0.35, run = maxSpeed*2.5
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
            else
            {
                _patrolSpeed = spd;
                _chaseSpeed = _kind == RobotKind.Roller ? spd * 2.5f : spd * 1.8f;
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
        /// <i>itself</i> — the loop's first guard is <c>_loc2_ != this</c> (<c>:4279</c>); the old
        /// version had no such skip and kicked itself out of <c>CombatChase</c> back into
        /// <c>Alert</c>. (2) Only the shouter's own faction is reached
        /// (<c>_loc2_.fraction == this.fraction</c>) — the old version woke every robot in the
        /// radius, including enemy-faction ones. (3) Every same-faction unit is notified, not just
        /// <c>RobotController</c>s: turrets and other <c>EnemyBrain</c>s hear a robot's shout too.</para>
        ///
        /// <para><b>The distance gate has two arms</b> (<c>:4283-4293</c>): when both sides are
        /// robots the test is a plain <c>dist² &lt; radius²</c> (no <c>ear</c> factor — every small
        /// robot authors <c>ear='0'</c>, so the ear-scaled arm could never reach them), and
        /// otherwise it is <c>dist² &lt; radius² × receiver.ear²</c>. The robot arm hands over the
        /// shouter's <c>celX</c>/<c>celY</c> — the target or last-known point — with no noise; the
        /// ear-scaled arm hands over the shouter's position with the oracle's ±125 px jitter.</para>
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
            // (Unit.as:4276) — the unit's OWN run noise, not the 200 default. Robots author
            // `<vis noise='500'/>`, so the shout carries 600 px, not 240. Using the default here
            // made a robot's alarm call quieter than its own footsteps.
            _controller.MakeNoise(Mathf.RoundToInt(_controller.NoiseRun * AlarmNoiseMultiplier), true);

            // TODO(ROBOT-06): AS3 `UnitAIRobot.budilo` calls `loc.robocellActivate()` here — the
            // robot-cell spawn hook is reserved for Task 6.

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
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.alarma</c> (<c>UnitAIRobot.as:134-143</c>): only a robot caught
        /// <b>unaware</b> (<c>sost == 1 &amp;&amp; aiState &lt;= 1</c>) is roused — it sets
        /// <c>aiSpok = maxSpok + 10</c> (400 ticks), enters <c>aiState = 3</c> (<c>CombatChase</c>)
        /// and rolls <c>shok = floor(random * 15 + 5)</c>. <c>super.alarma</c> (<c>Unit.as:4262-4269</c>)
        /// writes the alarm point into <c>celX</c>/<c>celY</c> when there is no target.
        ///
        /// <para><c>SetState(CombatChase)</c> from <c>Idle</c>/<c>Patrol</c> already assigns the
        /// 5..19 stagger through <see cref="EnemyBrain.SetState"/>, so the draw is not repeated
        /// here. The bespoke small robots keep their own <c>alarma</c> overrides (Tasks 4–5).</para>
        /// </summary>
        public override void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
            if (!_isAirRobotFamily)
            {
                base.Alarma(sourceX, sourceY);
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
            if (!_isAirRobotFamily)
            {
                base.OnDamaged(amount, damageSourcePx);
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

            // `UnitAIRobot.damage()`'s own budilo() — one shout, then the silent alarma promotion.
            Budilo();

            _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            EnterCombatChaseWithoutShout();
        }

        /// <summary>
        /// The <c>UnitAIRobot</c> control loop's transition rules that the shared state machine
        /// cannot express:
        /// <list type="bullet">
        /// <item><c>ai="quiet"</c> pins a robot to its post — <see cref="UnitController.PlacementStaysPut"/>
        /// means <c>UnitAIRobot.as:204-211</c>'s <c>stroll = false</c>, so a Patrol transition is
        /// redirected to <c>Idle</c>.</item>
        /// <item><c>UnitAIRobot.as:218-223</c> — entering <c>CombatChase</c> from any non-combat state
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
                }

                if (previous == EnemyAIState.Alert)
                {
                    Budilo();
                }
            }
        }

        /// <summary>
        /// AS3 <c>if(World.w.enemyAct &gt; 1)</c> wraps the whole sensing cadence
        /// (<c>UnitAIRobot.as:246</c>). The port's <see cref="UpdatePerception"/> timers still run
        /// — they are outside the cadence in the oracle too — but no target is sampled below the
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
            // AS3 UnitAIRobot.control() (:145-160): the levitation panic sits before the freeze and
            // stun gates, so a lifted robot is roused even while the rest of the AI is frozen.
            UpdateLevitationPanic();

            // `if(aiTCh > 0) --aiTCh` sits AFTER the `enemyAct <= 0` freeze gate and the stun block
            // (:173-182), so a frozen (or stunned) robot's timer does not drain.
            if (_controller != null && _controller.IsAlive && !IsReplicatedMirror &&
                !EnemyActivity.IsFrozen && !_controller.IsStunned && _aiTCh > 0)
            {
                _aiTCh--;
            }

            // Release last tick's trigger before the state machine runs, exactly as the ArmedShooter
            // brain does and for the same reason: `EnemyWeaponMount` latches `_firing` until it is told
            // otherwise, so a robot that loses its target would keep shooting while it walks away.
            // `ExecuteAttackAction` re-arms this within the same tick, before `base.SimTick` ends in
            // `TickWeaponMounts`.
            SetWeaponTrigger(false);
            ReleaseSecondaryTrigger();

            base.SimTick(tickIndex);

            if (_kind == RobotKind.Drone && _controller != null && _controller.IsAlive)
            {
                UpdateDroneHover(tickIndex);
            }

            if (_controller != null && _controller.IsAlive)
            {
                // AS3 maintains `celX`/`celY` every control() frame (:289-302, :482-485) and every
                // Weapon.actions() reads it — so the barrel tracks between bursts, not only on the
                // ticks the trigger is held. A frozen AI keeps its last published `cel` (:173-178).
                if (!IsReplicatedMirror && !EnemyActivity.IsFrozen)
                {
                    UpdateWeaponAim();
                }

                // SpriteBot and Vortex steer themselves. Guarded on alive and on the same freeze the base
                // tick honours: both oracle routines open with `if(sost >= 3) return;` and
                // `if(World.w.enemyAct <= 0) return;`, so a corpse must not drift and a frozen enemy must
                // not wander.
                if (!EnemyActivity.IsFrozen)
                {
                    if (_kind == RobotKind.SpriteBot)
                    {
                        UpdateSpriteBotSteering();
                    }
                    else if (_kind == RobotKind.Vortex)
                    {
                        UpdateVortexSteering();
                    }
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
                // AS3 `if(aiState <= 1) { shok = 15; aiState = 3; this.budilo(); }` — note the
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
        /// if(aiSpok &gt;= maxSpok + 2 &amp;&amp; celDX² + celDY² &lt; aiDist²)
        ///    aiState = isrnd(0.3) ? 3 : 4;   // 30% long chase, 70% short chase
        /// else aiState = 3;
        /// aiTCh = aiState == 4 ? rand*10 + 10 : rand*100 + 100;
        /// </code>
        /// State 4 is the short-chase re-roll — both states are <see cref="EnemyAIState.CombatChase"/>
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

            return _controller != null
                ? (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                : Vector2.zero;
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
        /// AS3 <c>UnitSpriteBot.control()</c> (<c>UnitSpriteBot.as:96-176</c>) — the erratic 2-D
        /// wander that makes a spritebot dart instead of hover.
        ///
        /// <para><b>The shape.</b> A roll happens only when <c>aiTCh</c> expires; between rolls the
        /// unit coasts on the velocity that roll produced. Each roll picks a speed and a heading:</para>
        /// <list type="bullet">
        /// <item><description>with a target: <c>runSpeed * (rand*0.6 + 0.7)</c> — 0.7× to 1.3× run —
        /// and a re-roll every 20-69 ticks;</description></item>
        /// <item><description>without one: <c>walkSpeed * (rand + 0.5)</c> — 0.5× to 1.5× walk — and a
        /// re-roll every 30-179 ticks.</description></item>
        /// </list>
        ///
        /// <para><b>Then the heading, and the counter-intuitive part.</b> <c>aiRasst</c> is set to the
        /// distance to the target when there is one and to <b>0</b> when there is not, and the branch
        /// below tests <c>aiRasst &gt; 500</c>. So a spritebot only walks straight at its target when
        /// that target is <i>more than 500 px away</i>; inside 500 px it takes a <b>random heading</b>
        /// at run speed. That is the whole character of the unit — it orbits and jitters around the
        /// player rather than closing — and it is easy to "fix" by accident into a straight chase.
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

            if (_steerTimer > 0)
            {
                _steerTimer--;
            }
            else
            {
                if (hasTarget)
                {
                    _steerSpeed = _spriteRunSpeed * (UnityEngine.Random.value * 0.6f + 0.7f);
                    // AS3 `aiRasst = sqrt(celDX*celDX + celDY*celDY)` — derived from the same deltas
                    // the heading is normalised by, not read from a separate distance field. Deriving
                    // it here guarantees the vector below is unit length even if a cached distance and
                    // the deltas ever disagree.
                    _steerDistance = Mathf.Sqrt(
                        _blackboard.TargetDeltaX * _blackboard.TargetDeltaX +
                        _blackboard.TargetDeltaY * _blackboard.TargetDeltaY);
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
                    // celDX / celDY normalised by the distance. `TargetDeltaY` is up-positive, so the
                    // negation puts it back in AS3's down-positive frame.
                    _steerDx = _blackboard.TargetDeltaX / _steerDistance;
                    _steerDy = -_blackboard.TargetDeltaY / _steerDistance;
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
        /// AS3 <c>UnitSpriteBot.as:24-26</c> — <c>maxSpeed += Math.random()*2 - 1; walkSpeed =
        /// maxSpeed; runSpeed = maxSpeed * 1.5;</c>.
        ///
        /// <para><b>Rolled once per spawn, and that is load-bearing.</b> The ±1 px/frame jitter is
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
        /// AS3 <c>UnitVortex.control()</c> (<c>UnitVortex.as:101-193</c>) — the vortex wanders on a
        /// three-state <c>aiSpok</c> charge meter rather than on a sighting.
        ///
        /// <para><b>The meter, not the player, picks the state.</b> Every 100-199 ticks
        /// <c>aiState</c> is re-derived from <c>aiSpok</c>: <c>0</c> → idle (state 0), <c>&gt;=
        /// maxSpok</c> (30) → aggressive (state 1), anything between → spool (state 2). Only the
        /// aggressive state chases and only it attacks.</para>
        ///
        /// <para><b>What fills the meter.</b> Every 10th tick, if <c>findCel()</c> commits a target,
        /// <c>aiSpok</c> jumps to <c>maxSpok + 10</c> — i.e. one sighting pins it at aggressive for a
        /// long time. Without a target it bleeds one point per 10 ticks. That is why a vortex that has
        /// seen the player keeps charging after losing sight of them.</para>
        ///
        /// <para><b>Idle movement is a leap, not a nudge.</b> In state 0 the target cell is re-picked
        /// 400-700 px to one side and ±100 px vertically — half the time it instead picks its own
        /// mid-body and simply hangs there. The unit then <i>accelerates</i> toward it: the offset is
        /// clamped to <c>accel</c> (<c>accel/2</c> when idle) and accumulated into the velocity, so a
        /// vortex drifts and turns instead of snapping to a direction.</para>
        ///
        /// <para><b>Three oracle quirks kept as-is.</b> (1) The facing test is <c>storona = celX &gt; X
        /// ? 1 : -1</c> — it faces the <i>wander target</i>, not the player, so a charging vortex can
        /// visually face away from what it is about to hit. (2) <c>if(rasst2 &lt; 800*800) { }</c> at
        /// the top of <c>control()</c> is an empty block: the distance is computed and discarded.
        /// (3) <b><c>celX</c>/<c>celY</c> are assigned only inside <c>if(aiState == 0)</c></b>, so once
        /// a sighting pins the state to 1 the destination is <i>frozen at the last idle point</i> and
        /// the vortex keeps accelerating toward a stale coordinate. It never actually steers at the
        /// player — it only lands damage through <c>attKorp</c> when the player happens to be close.
        /// That reads like a bug and may be one, but it is what ships.</para>
        ///
        /// <para><b>Divergence, recorded.</b> The oracle writes <c>dx</c>/<c>dy</c> and damps them
        /// 0.95/frame in <c>forces()</c> once they exceed <c>maxSpeed</c>; the port's
        /// <c>SetDesired*Speed</c> assigns the velocity outright, so the physics brake never sees these
        /// values and the same <c>if(|v|² &gt; maxSpeed²) v *= 0.95</c> is applied here instead. The
        /// steady-state speed matches; the approach curve is shorter.</para>
        /// </summary>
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

            // One block, one condition, as in the oracle (`:151-166`): the meter update and the
            // acceleration impulse are the same event, and the velocity is nudged on one tick in ten
            // and coasts on the other nine.
            if (_vortexTimer % 10 == 1)
            {
                if (_blackboard.TargetUnit != null)   // findCel() committed
                {
                    _vortexSpok = VortexMaxSpok + 10;
                    _vortexSteerState = 1;
                }
                else if (_vortexSpok > 0)
                {
                    _vortexSpok--;
                }

                // Read AFTER the state update above, because the oracle's `norma(spd, aiState == 0 ?
                // accel/2 : accel)` is evaluated after its own `aiState = 1` assignment — a sighting
                // therefore accelerates at the full `accel` on the very tick it is made.
                float accel = (_controller.Stats != null ? _controller.Stats.Acceleration : 1.5f);
                float step = _vortexSteerState == 0 ? accel * 0.5f : accel;

                // AS3 `spd.x`/`spd.y` is a TRANSIENT offset, distinct from `dx`/`dy`, the unit's
                // accumulated velocity. Keeping them apart matters: this is an acceleration impulse,
                // not a new velocity.
                float spdX = _vortexCelX - selfX;
                float spdY = _vortexCelY - midY;
                ClampLength(ref spdX, ref spdY, step);   // AS3 `norma(spd, …)`

                // `dx += spd.x; dy += spd.y;`
                _vortexSpdX += spdX;
                _vortexSpdY += spdY;
            }

            // Also after the block: `maxSpeed = aiState == 0 ? walkSpeed : runSpeed` sits below it in
            // the oracle too, so the tick that promotes the vortex to aggressive already uses runSpeed.
            float maxSpeed = _vortexSteerState == 0 ? _vortexWalkSpeed : _vortexRunSpeed;

            // AS3 `UnitVortex.forces()` (:42-50) — the flyer arm damps only once the speed is OVER the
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

            ApplyFacing(_vortexCelX > selfX ? 1 : -1);

            MoveHorizontal(_vortexSpdX);
            SetVerticalSpeed(-_vortexSpdY);
        }

        /// <summary>AS3 <c>Obj.norma</c> (<c>Obj.as:248-256</c>) — clamp a vector to a maximum length.</summary>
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
        /// AS3 <c>UnitVortex.as:22-23</c> — <c>walkSpeed = maxSpeed; runSpeed = maxSpeed * 3;</c>.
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

        protected virtual void UpdateDroneHover(int tickIndex)
        {
            // Drone 2D altitude adjustment
            if (_blackboard.HasLastKnownTargetPosition)
            {
                float targetDy = _blackboard.TargetDeltaY;
                float desiredY = targetDy + 50f;
                if (desiredY > 15f) JumpVertical(2f);
                else if (desiredY < -15f) JumpVertical(-1.5f);
            }
            else
            {
                float wave = Mathf.Sin(tickIndex * 0.15f) * 1.2f;
                JumpVertical(wave);
            }
        }

        /// <summary>
        /// The robot's idle line — <c>if((aiState == 0 || aiState == 1) &amp;&amp; aiTCh % 30 == 1 &amp;&amp;
        /// isrnd(0.02)) replic("neutral");</c> (<c>UnitAIRobot.as:316-319</c>).
        /// </summary>
        /// <remarks>
        /// <para><b><c>_aiTCh % 30 == 1</c> is not a timer, it is a phase.</b> The oracle decrements
        /// <c>aiTCh</c> and re-rolls it in the state bodies, so the modulo lands on whatever tick the
        /// current value happens to hit — the roll is therefore not "every thirty ticks" but "on the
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

            // `UnitAIRobot.as:316-319` — `if((aiState == 0 || aiState == 1) && aiTCh % 30 == 1 &&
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
                // `UnitAIRobot.as:263-267` — `else { replic("ear"); aiSpok = maxSpok - 1; }`.
                _controller.TryReplic(ReplicKind.Ear);
                SetState(EnemyAIState.Alert);
                return;
            }

            StopMovement();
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
        /// (<c>UnitAIRobot.as:204-211</c>) — each calm cycle picks Idle or Patrol with an even coin,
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
                    // is the unit this brain has COMMITTED to — not merely "a target object exists".
                    // The port's `TargetUnit` can be a stale reference: `EnemySensors` keeps it while
                    // `HasLineOfSight` is true even after the observation meter has drained below the
                    // chase threshold (`EnemySensors.cs:758-772`). Promoting on `!= null` alone sent
                    // the unit into `CombatChase` only for it to bail straight back on
                    // `ChaseBudgetExhausted`, and it did so on a `_aiTCh` period — a slower version of
                    // the per-tick `Alert`/`CombatChase` ping-pong fixed in `EnemyBrain.TickAlert`.
                    // The `else` arm below is the oracle's `else { aiState = 1; }`, so a stale target
                    // demotes to patrol rather than freezing in the deciding state.
                    if (_blackboard.TargetUnit != null && !ChaseBudgetExhausted)
                    {
                        // `UnitAIRobot.as:185-189` — `if(celUnit) { replic("attack"); aiSpok = maxSpok + 10;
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
            base.TickAlert(tickIndex);
        }

        protected override void TickCombatChase(int tickIndex)
        {
            // The hunt ends on the awareness budget, not on the sighting — see
            // `EnemyBrain.ChaseBudgetExhausted`. Exiting on `TargetUnit == null` made every archetype
            // forget the player on the first obscured tick.
            if (ChaseBudgetExhausted)
            {
                // `UnitAIRobot.as:200-205` — `if(aiSpok == 0) { if(aiState > 1) replic("vse"); … }`.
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
        /// AS3 <c>UnitAIRobot.control()</c> states 3/4 (<c>UnitAIRobot.as:224-244, 297-311,
        /// 433-493</c>): the robot walks straight at <c>celX</c> at <c>walkSpeed</c> and calls
        /// <c>attack()</c> every tick while <c>enemyAct &gt;= 3</c>. There is no stand-off band, no
        /// back-off, and losing <c>celUnit</c> does not skip the attack — <c>celX</c>/<c>celY</c>
        /// survive the sighting.
        /// </summary>
        private void TickAirRobotCombatChase(int tickIndex)
        {
            // State 3 (long chase) vs 4 (short chase) is re-rolled each `aiTCh` cycle (:224-244).
            if (_aiTCh <= 0)
            {
                _aiTCh = RerollAirRobotCombatState();
            }

            if (_blackboard.TargetUnit == null)
            {
                ChaseLastKnownPosition(tickIndex);
            }
            else
            {
                // `storona = celX > X ? 1 : -1` (:484). `TargetDeltaX` is target centre minus the
                // eye, which has the same X as the unit's feet.
                int dir = _blackboard.TargetDeltaX > 0f ? 1 : -1;
                ApplyFacing(dir);
                MoveHorizontal(dir * _chaseSpeed);   // walkSpeed (:303)
            }

            // `if((aiState == 3 || aiState == 4) && World.w.enemyAct >= 3) attack();` (:490-493) —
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

            float dist = _blackboard.TargetDistance;

            if (_kind == RobotKind.Roller)
            {
                return dist <= 100f && Mathf.Abs(_blackboard.TargetDeltaY) <= 50f;
            }
            return dist <= _combatRangePixels && _blackboard.HasLineOfSight;
        }

        /// <summary>
        /// AS3 <c>UnitAIRobot.attack()</c> (<c>UnitAIRobot.as:583-601</c>) — hold the trigger for this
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
        /// primary path is what made every armed robot harmless <i>as a shooter</i> — a robobrain hit for
        /// its row's generic <c>damage</c> with no bolt, no flare and no report.</para>
        /// </remarks>
        protected override void ExecuteAttackAction()
        {
            if (_controller == null || !_controller.IsAlive) return;

            if (_kind == RobotKind.Roller)
            {
                // Contact ram attack — `UnitRoller.attack()` is a body hit, not a weapon.
                _controller.TryContactAttack(_blackboard.TargetUnit, 1.2f);
                return;
            }

            // The two subclasses that override `attack()` outright. Both are checked BEFORE the generic
            // path because they replace it rather than extend it — gutsy never runs the plain duty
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
            //   * the SHOT  — `Weapon.as:1579` `owner.makeNoise(this.noise, true)`, from the
            //                 weapon's own `<snd noise>`, which `ProjectileSpawner.AnnounceShot`
            //                 already emits from the ShotPlan (see ShotCues.NoiseRadius);
            //   * the CRASH — `Unit.as:3284`, same value, when the round hits a wall.
            // The old `MakeNoise(250, true)` here ran BEFORE the cooldown gate, so it charged the
            // robot once per decision tick — noise with no shot behind it, at an invented radius.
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
                    // "No cooldown" weapons fire on a flat 10% chance per tick — and this is the ONLY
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

            // ── Unarmed fallback ────────────────────────────────────────────────────────────────────
            // A chase of the last-known `cel` calls attack() even with `celUnit == null`
            // (`UnitAIRobot.as:490-493`), and an unarmed robot has nothing to fire at a position.
            if (_blackboard.TargetUnit == null) return;

            float baseDamage = _controller.Definition != null ? _controller.MeleeDamage : 12f;
            DamageType dType = _controller.Definition != null ? _controller.Definition.damageType : DamageType.Laser;

            Vector2 targetPos = (Vector2)_blackboard.TargetUnit.transform.position * 100f;

            var pending = PendingDamage.Direct(
                DamageContext.Contact(baseDamage, dType),
                _blackboard.TargetUnit,
                targetPos);

            if (_controller.DamageSystem != null)
            {
                _controller.DamageSystem.Report(pending);
            }
            else
            {
                _controller.TryContactAttack(_blackboard.TargetUnit, 1f);
            }
        }

        /// <summary>
        /// Hold or release the rolled weapon's trigger, aiming it at the target while it fires.
        ///
        /// <para><b>The aim is in Unity world units and must not be scaled.</b> <c>TargetDeltaX/Y</c>
        /// really are pixels, but they are the AI's range units; <c>WeaponHoldPointMath</c> and
        /// <c>RangedWeaponController</c> both resolve in world units, and a <c>* 100f</c> here is the
        /// documented cause of the alicorn's "fires at 45° to the right" bug.</para>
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
        /// Maintain <c>celX</c>/<c>celY</c> on the gun mounts every engaged tick — AS3 rewrites the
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
        /// <c>UnitGutsy.attack()</c> (<c>UnitGutsy.as:121-146</c>) — the flamethrower is the weapon it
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
        /// simply never fires the flamethrower — it falls through to the 10 % plasma roll.</para>
        /// </remarks>
        protected virtual void ExecuteGutsyAttack()
        {
            Vector2 d = TargetDelta();

            // AS3 spells the null test out: `… && Boolean(celUnit)`. `TargetDelta()` is zero when there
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
        /// <c>UnitSentinel.attack()</c> (<c>UnitSentinel.as:119-130</c>) — the primary fires every
        /// frame and the rocket only when the target is outside 160×80.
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

            // `Boolean(celUnit) && !(…)` — the rocket needs a target AND distance. Without the null
            // test, `TargetDelta()`'s zero vector reads as point-blank and the sentinel never launches.
            if (_blackboard.TargetUnit != null
                && !(Mathf.Abs(d.x) < 160f && Mathf.Abs(d.y) < 80f))
            {
                SetSecondaryTrigger(true);
            }
        }

        /// <summary>
        /// AS3 <c>celX - X, celY - Y</c> in pixels: the live target's delta when there is one, else
        /// the delta to the last-known point — <c>cel</c> survives a lost sighting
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
                    // Same point as the primary — the oracle's `celX`/`celY` is one field per unit, so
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

        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;

            if (!_controller.IsAlive)
            {
                return ResolveDeadAnimState();
            }

            if (_isDormant)
            {
                return "stay";
            }

            if (_kind == RobotKind.Drone)
            {
                return "fly";
            }

            if (_kind == RobotKind.Msp && _familyState == 4)
            {
                return "stay";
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
        /// <item><c>UnitRobobrain.as:26-49</c> — aiState 0/4 "stay", else "walk".</item>
        /// <item><c>UnitProtect.as:47-122</c> — |dx| 0 stay, &lt;3 walk, else trot; airborne jump.</item>
        /// <item><c>UnitGutsy.as:74-102</c> — "stay" while alive.</item>
        /// <item><c>UnitSentinel.as:72-95</c> — grounded stay, airborne jump.</item>
        /// <item><c>UnitEqd.as:33-114</c> — |dx| 0 stay, &lt;4 walk, &gt;9 run, else trot; airborne jump.</item>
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
