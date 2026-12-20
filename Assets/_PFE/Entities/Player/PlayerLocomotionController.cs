using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Entities.Player
{
    /// <summary>
    /// High-level player locomotion brain.
    /// Reads intent from PlayerController, applies movement rules, and drives the low-level motor.
    /// Queries ILocomotionAbilities for perk-modified capabilities (double jump, levitation, etc.).
    ///
    /// <para><b>It is also an <see cref="ISimTickable"/>, for one line of its work only: the swim
    /// impulse.</b> Everything else here is a <i>level</i> — a target speed, a gravity scale, a
    /// crouch flag — and a level is idempotent, so applying it once per Unity fixed step is
    /// harmless even when the motor steps on the sim clock instead. The swim is the exception:
    /// AS3 <i>adds</i> <c>plavdy</c> to <c>dy</c> every frame (<c>UnitPlayer.as:2804</c>), so the
    /// number of applications between two motor steps is the swim speed. At this project's
    /// <c>Fixed Timestep</c> of 0.02 (50 Hz) against a 30 Hz sim, <c>FixedUpdate</c> runs 1.67 times
    /// per step, which made the swim 1.67x too fast — terminal ~10 px/frame instead of 5.6 — and
    /// that is what made the water splash fire on every stroke of a surface bob, because the exit
    /// velocity then cleared AS3's ±5 px/frame splash gate
    /// (<see cref="PFE.Systems.Physics.SwimMath.SplashMinVerticalSpeedPixelsPerFrame"/>). See
    /// <see cref="SimTick"/>.</para>
    /// </summary>
    [DefaultExecutionOrder(-200)]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(UnitController))]
    [RequireComponent(typeof(TilePhysicsController))]
    public sealed class PlayerLocomotionController : MonoBehaviour, ISimTickable
    {
        private const float DefaultRunMultiplier = 2f;
        private const float DefaultSwimSpeedMultiplier = 0.75f;
        private const float DefaultCrouchSpeedMultiplier = 0.5f;
        private const float DefaultDashDurationSeconds = 0.14f;
        private const float DefaultDashCooldownSeconds = 0.4f;
        private const float DefaultDashSpeedMultiplier = 2.6f;
        private const float DefaultJumpCutGravityScale = 1.8f;
        private const float DefaultJumpHoldGravityScale = 0.75f;
        private const float DefaultFallGravityScale = 1.25f;
        private const float DefaultSwimGravityScale = 0.35f;
        private const float DefaultJumpBufferSeconds = 0.12f;
        private const float DefaultCoyoteTimeSeconds = 0.1f;
        private const float DefaultLevitationHorizontalSpeedMultiplier = 0.7f;
        // AS3: visualTele plays for 12 frames at 60fps = 0.2s; origin sparks last up to 0.5s.
        // We freeze the locomotion state for the appearance effect duration only.
        private const float DefaultTeleportFreezeDuration = 0.2f;

        [Header("Locomotion Tuning")]
        [SerializeField] internal bool canDash = true;
        [SerializeField] internal bool canCrouch = true;
        [SerializeField] internal float dashDurationSeconds = DefaultDashDurationSeconds;
        [SerializeField] internal float dashCooldownSeconds = DefaultDashCooldownSeconds;
        [SerializeField] internal float dashSpeedMultiplier = DefaultDashSpeedMultiplier;
        [SerializeField] internal float crouchSpeedMultiplier = DefaultCrouchSpeedMultiplier;
        [SerializeField] internal float swimSpeedMultiplier = DefaultSwimSpeedMultiplier;
        [SerializeField] internal float jumpBufferSeconds = DefaultJumpBufferSeconds;
        [SerializeField] internal float coyoteTimeSeconds = DefaultCoyoteTimeSeconds;
        [SerializeField] internal float jumpHoldGravityScale = DefaultJumpHoldGravityScale;
        [SerializeField] internal float jumpCutGravityScale = DefaultJumpCutGravityScale;
        [SerializeField] internal float fallGravityScale = DefaultFallGravityScale;
        [SerializeField] internal float swimGravityScale = DefaultSwimGravityScale;

        private IMovementMotor _motor;
        private UnitDefinition _definition;
        private ILocomotionAbilities _abilities;
        private UnitStats _unitStats;

        // The RPG model, so the locomotion tick can publish the precision state AS3 recomputes in
        // UnitPlayer.control(). Null when the player has no CharacterStats — the publish is skipped
        // rather than defaulted, so a model that is not there cannot silently report a multiplier.
        private PFE.Systems.RPG.CharacterStats _characterStats;

        // The locomotion state PublishPrecisionState last composed from, kept so
        // RefreshPrecisionState can re-evaluate the two providers after
        // PlayerWeaponLoadout.DriveSatsQueue() without re-deriving movement from the motor.
        // _hasPrecisionState guards a refresh arriving before the first movement tick.
        private MovementMotorState _lastPrecisionState;
        private bool _hasPrecisionState;

        /// <summary>
        /// AS3 <c>currentWeapon.massa</c> — the equipped weapon's mass, already divided by 50
        /// (<c>Weapon.as:715-721</c>), or <c>null</c> when nothing supplies one.
        /// </summary>
        /// <remarks>
        /// <para><b>A provider, not a reference, because locomotion does not own the weapon.</b> The
        /// weapon's facing is supplied the same way through <see cref="WeaponFacingDiffersProvider"/>
        /// (see <see cref="SuppressSituationalPrecisionProvider"/> for the S.A.T.S./lurk gate), so
        /// adding a weapon dependency here would create a second owner for one piece of state.
        /// <c>PlayerController</c> — which does own the loadout — wires these up for the local
        /// player, and <c>PfeRemoteBody</c> wires them for a host-simulated peer.</para>
        ///
        /// <para><b>Null means "no weapon", which is a real state</b> — unarmed, or a rig with no
        /// loadout — and it skips the penalty rather than treating it as mass 0. The two happen to
        /// behave identically through <see cref="PFE.Sim.Physics.HeavyWeaponSpeedMath.Apply"/>, but the
        /// distinction matters if the rule ever grows a term for "no weapon at all".</para>
        /// </remarks>
        public System.Func<float> WeaponMassProvider { get; set; }

        /// <summary>AS3 <c>sats.que.length != 0 || lurked</c> — skips all four situational precision terms.</summary>
        public System.Func<bool> SuppressSituationalPrecisionProvider { get; set; }

        /// <summary>AS3 <c>currentWeapon.storona != storona</c> — weapon faces opposite the body.</summary>
        public System.Func<bool> WeaponFacingDiffersProvider { get; set; }

        private Vector2 _moveInput;
        private bool _jumpHeld;
        private bool _runHeld;
        private bool _dashPressedBuffered;
        private bool _dropThroughPressedBuffered;
        private float _aimAngle;

        private float _jumpBufferTimer;
        private float _coyoteTimer;
        private float _dashCooldownTimer;
        private float _dashTimer;

        private bool _isCrouching;

        // AS3 `downp` (`UnitPlayer.as:2878-2881`) in seconds: how long Down has been held without a
        // gap. A hold DEBOUNCE — the crouch latches only after it passes
        // `CrouchStateMath.RequiredHoldSeconds`, which is 2 frames on solid ground and 6 on a one-way
        // shelf. That window is what lets a double-tap of Down mean "drop through" without also
        // crouching on the way down.
        private float _sitHeldSeconds;

        // One crouch, one chance to roll. AS3 gates the roll on `maxSpeed > walkSpeed * 1.6`, and
        // `maxSpeed` is only that large on the frame the crouch BEGINS (see CrouchStateMath), so this
        // is decided once, at the latch, and then carried by the snapshot until the crouch ends.
        private bool _crouchRoll;

        private int _airJumpCount;
        private bool _justDoubleJumped;
        private bool _wasGroundedLastFrame;
        private bool _justLanded;

        // Levitation state
        private bool _isLevitating;
        private float _levitationStartY;
        private float _levitationVerticalSpeed;

        // Wing flight — AS3 `isFly` (`UnitPlayer.as:2713`). Toggled by a double-jump press while
        // `ableFly` is set, i.e. while `potion_fly` (or an `ableFly` armour) is active. Not levitation:
        // levitation is the port's hold-jump hover with a mana cost, this is the oracle's toggle with
        // no cost and no ceiling.
        private bool _isFlying;
        private float _flightTime;

        // Teleport state (AS3: charge-based, hold Q to charge, release to execute at cursor)
        private bool _teleportHeld;
        private float _teleportChargeTimer;
        private float _teleportCooldownTimer;
        private float _teleportFreezeTimer;
        private bool _justTeleported;
        private Vector2 _cursorWorldPixels;

        /// <summary>
        /// The destination square (AS3 <c>vis.portCel</c>). Built lazily on the first frame of a charge
        /// that is long enough to show it, so a player that never teleports never pays for the art.
        /// Null when the art is missing — see <see cref="TeleportDestinationView.Attach"/>.
        /// </summary>
        private TeleportDestinationView _teleportMarker;
        private bool _teleportMarkerResolved;
        private PlayerTelekinesisController _telekinesis;

        private PlayerTelekinesisController Telekinesis =>
            _telekinesis != null ? _telekinesis : (_telekinesis = GetComponent<PlayerTelekinesisController>());

        // Telekinesis/teleport trace bookkeeping. Both exist only to keep the trace from flooding the
        // console: `TryConsumeTeleport` runs EVERY frame, so a per-frame line for the whole hold would
        // bury the one event worth seeing (did the charge ever reach portTime?).
        private bool _teleportChargeLoggedReady;
        private bool _teleportUnavailableLogged;

        private PlayerMovementSnapshot _currentSnapshot;

        public PlayerMovementSnapshot CurrentSnapshot => _currentSnapshot;

        public bool IsDashing => _dashTimer > 0f;
        public bool IsCrouching => _isCrouching;
        public bool IsLevitating => _isLevitating;

        /// <summary>
        /// AS3 <c>isFly</c> — wing flight is <b>on</b>. Distinct from
        /// <see cref="IsLevitating"/>: levitation is the port's hold-jump hover, this is the oracle's
        /// <c>potion_fly</c> toggle. Read by the character visual, which is what decides whether the
        /// <c>lwing</c>/<c>rwing</c> parts are drawn.
        /// </summary>
        public bool IsFlying => _isFlying;

        /// <summary>
        /// Force the flight state — the <c>alicornOff()</c> half of the armour
        /// (<c>UnitPlayer.as:3994</c>: <c>isFly = false</c>). Flight is otherwise toggled by the
        /// double-jump press, so a script that takes the armour away must also land the player;
        /// leaving the toggle set would keep them airborne with no <c>ableFly</c> to justify it, and
        /// <see cref="UpdateFlight"/> would only clear it on the next tick — a frame of free flight
        /// after the armour is gone.
        /// </summary>
        public void SetFlying(bool flying)
        {
            if (flying == _isFlying) return;

            if (flying) ToggleFlight();
            else EndFlight();
        }

        /// <summary>
        /// AS3 <c>ctr.keyRun</c> as a level — the run key itself, <b>not</b> the resolved
        /// <c>IsRunning</c> state.
        ///
        /// <para><b>Why the raw key and not the snapshot flag.</b> <c>ResolveRunningState</c> answers
        /// "is the player in the run gait", and it says no whenever the player is airborne
        /// (<c>!state.IsGrounded</c>). The two AS3 branches that read <c>keyRun</c> on the flight path
        /// — the Alicorn Armor's Shift boost (<c>UnitPlayer.as:2503</c>) and its mana drain
        /// (<c>:1333</c>) — are both only reachable <i>while flying</i>, i.e. exactly when the
        /// resolved flag is false. Reading the snapshot would therefore make both branches
        /// unreachable.</para>
        ///
        /// <para><c>runForever</c> is folded in for the same reason it is folded into
        /// <see cref="ResolveRunningState"/>: AS3's <c>runForever</c> panics the player into the run
        /// state without the key, so treating it as "not running" would exempt a panicking alicorn
        /// from the drain and hand it the boost for free.</para>
        /// </summary>
        public bool IsRunHeld => _runHeld || RunForced;

        /// <summary>
        /// The movement axis this controller was last driven with, in Unity convention (up is
        /// <b>+y</b>). Exposed so the Alicorn Armor's mana drain can ask the oracle's
        /// <c>keyLeft || keyRight || keyBeUp</c> (<c>UnitPlayer.as:1333</c>) — see
        /// <see cref="PFE.Systems.Physics.FlightMath.HasFlightDirection"/>.
        /// </summary>
        public Vector2 MoveInput => _moveInput;

        /// <summary>Teleport key level as last written by <see cref="SetTeleportHeld"/> (or by a
        /// network body's Drive). Read by <c>PlayerController</c> when it stamps the teleport flag
        /// into the tick command, so the command and the controller cannot disagree about whether
        /// the key is down.</summary>
        public bool IsTeleportHeld => _teleportHeld;

        /// <summary>The last teleport cursor in world pixels (AS3 <c>celX/celY</c>). Copied into the
        /// tick command with <see cref="IsTeleportHeld"/> so a host body charges toward the same
        /// point the local player aimed at. Zero until a camera first forwards one.</summary>
        public Vector2 CursorWorldPixels => _cursorWorldPixels;

        /// <summary>
        /// AS3's <c>levitup</c> — levitating and climbing. The mana block charges the higher
        /// <c>levitDManaUp + levitDMana</c> only in this state (<c>UnitPlayer.as:1311-1314</c>),
        /// and the full organ wound rather than a third of it (<c>:1323-1329</c>).
        /// </summary>
        public bool IsLevitatingUpward => _isLevitating && _levitationVerticalSpeed > 0f;

        public bool IsTeleporting => _teleportFreezeTimer > 0f;
        private bool CanSwim => _definition == null || _definition.canSwim;

        private void Awake()
        {
            _motor = GetComponent<IMovementMotor>();
            if (_motor == null)
            {
                Debug.LogError("[PlayerLocomotionController] No IMovementMotor implementation found on this GameObject.");
            }

            UnitController unitController = GetComponent<UnitController>();
            _definition = unitController != null ? unitController.Stats : null;

            _abilities = GetComponent<ILocomotionAbilities>();
            if (_abilities == null)
            {
                Debug.LogWarning("[PlayerLocomotionController] No ILocomotionAbilities found. Ability-based movement (double jump, levitation) disabled.");
            }
        }

        /// <summary>
        /// Provide UnitStats reference for mana queries. Called by PlayerController after stats are initialized.
        /// </summary>
        public void SetUnitStats(UnitStats stats)
        {
            _unitStats = stats;
        }

        /// <summary>
        /// Provide the RPG model so the player's <c>precMult</c> can be rebuilt each tick.
        /// Called by <c>PlayerController</c> alongside <see cref="SetUnitStats"/>.
        ///
        /// <para><b>Why the movement layer owns this.</b> AS3 computes the four situational precision
        /// terms inside <c>UnitPlayer.control()</c> (<c>UnitPlayer.as:1181-1200</c>) — the movement
        /// tick — and the weapon only ever reads the result. Keeping the publish here means the weapon
        /// controllers need no reference to locomotion, and the multiplier a shot carries is the one
        /// the player's actual state produced, not one re-derived (and possibly re-derived
        /// differently) at fire time.</para>
        /// </summary>
        public void SetCharacterStats(PFE.Systems.RPG.CharacterStats stats)
        {
            _characterStats = stats;
        }

        /// <summary>
        /// Publish the oracle's precision inputs for this tick.
        ///
        /// <para><b>Unit conversion is the trap.</b> AS3's <c>dx</c>/<c>dy</c> are in <b>pixels per
        /// AS3 frame</b>, and the thresholds (<c>&gt; 10</c>, <c>&lt; 1</c>) mean what they say only
        /// in that unit. <c>MovementMotorState.Velocity</c> is in Unity world units per second, where
        /// one world unit is one tile and one tile is <c>TileQueryConstants.UnitToPixel</c> = 100 px.
        /// The project's own documented idiom for a per-frame velocity is
        /// <c>px/frame × fps / 100 = units/s</c> (see <c>TileQueryConstants</c>), so the inverse is
        /// <c>units/s × 100 / fps = px/frame</c>. Passing raw world velocity would make every walk
        /// exceed the running threshold by ~3000× and permanently disable the stand-still bonus.</para>
        ///
        /// <para><b>The frame rate is the canonical 30, not the live tick rate.</b> AS3's <c>dx</c>
        /// is defined per AS3 frame, so the conversion must use the same unit definition the physics
        /// constants do — <c>SimClock.FramesPerSecond</c>. Using the live
        /// <c>TicksPerSecond</c> would change the meaning of the oracle's literal thresholds on a
        /// 60/90/120 Hz build, which is exactly what "nothing may derive from a different value"
        /// forbids.</para>
        ///
        /// <para><b>Weapon-facing and the S.A.T.S./lurk gate come from providers.</b> AS3's term is
        /// <c>currentWeapon.storona != storona</c>, and all four terms sit inside
        /// <c>sats.que.length == 0 &amp;&amp; !lurked</c>. The locomotion layer does not own the weapon,
        /// S.A.T.S. queue or lurk state, so <see cref="SuppressSituationalPrecisionProvider"/> and
        /// <see cref="WeaponFacingDiffersProvider"/> are wired by <c>PlayerController</c>, which owns
        /// all three. A null provider is the honest "not known here" value and keeps the term out of
        /// the multiplier rather than guessing it.</para>
        /// </summary>
        private void PublishPrecisionState(MovementMotorState state)
        {
            _lastPrecisionState = state;
            _hasPrecisionState = true;

            if (_characterStats == null)
                return;

            const float fps = PFE.Core.SimClock.FramesPerSecond;   // canonical 30, not the live rate
            float unitsToPixelsPerFrame = TileQueryConstants.UnitToPixel / fps;

            bool suppressSituational =
                SuppressSituationalPrecisionProvider != null && SuppressSituationalPrecisionProvider();
            bool weaponFacingDiffers =
                WeaponFacingDiffersProvider != null && WeaponFacingDiffersProvider();

            _characterStats.CurrentPrecisionState = new PFE.Systems.RPG.CharacterStats.PrecisionState(
                isGrounded:          state.IsGrounded,
                dx:                  state.Velocity.x * unitsToPixelsPerFrame,
                dy:                  state.Velocity.y * unitsToPixelsPerFrame,
                weaponFacingDiffers: weaponFacingDiffers,
                suppressSituational: suppressSituational);
        }

        /// <summary>
        /// Re-publish <see cref="PFE.Systems.RPG.CharacterStats.CurrentPrecisionState"/> from the
        /// tick's already-resolved locomotion state, re-evaluating the providers against state the
        /// weapon layer has just changed.
        ///
        /// <para><b>Why one tick needs a second publish.</b> This controller runs at execution order
        /// -200 and <c>PlayerWeaponLoadout</c> at -100, so the publish at the end of
        /// <see cref="FixedUpdate"/> reads <see cref="SuppressSituationalPrecisionProvider"/> and
        /// <see cref="WeaponFacingDiffersProvider"/> <i>before</i> the loadout's
        /// <c>DriveSatsQueue()</c> runs. On the tick that charges and pops the queue's last cell, AS3
        /// runs <c>sats.act()</c> first and only then evaluates <c>if (sats.que.length == 0 &amp;&amp;
        /// !lurked)</c> (<c>UnitPlayer.as:1133-1201</c>); without this refresh the suppression
        /// overhangs by one tick. The loadout invokes it immediately after <c>DriveSatsQueue()</c>,
        /// before the held weapon and the grenade slot tick, so every shot or throw on that tick
        /// carries the post-queue suppression and the freshly moved aim point. Movement inputs stay
        /// the ones this tick published — only the providers are re-read.</para>
        /// </summary>
        public void RefreshPrecisionState()
        {
            if (!_hasPrecisionState)
                return;

            PublishPrecisionState(_lastPrecisionState);
        }

        /// <summary>
        /// Set teleport key hold state. AS3: hold to charge, release to execute.
        /// </summary>
        public void SetTeleportHeld(bool held)
        {
            _teleportHeld = held;
        }

        /// <summary>
        /// Cancel any in-progress teleport charge and disarm the hold latch, without teleporting.
        /// Used when a successful telekinesis grab steals the shared Q key (AS3 clears
        /// <c>ctr.keyTele</c> on grab, <c>UnitPlayer.as:1832</c>), which drops the charge to zero
        /// for the rest of that held press until the key is released.
        /// </summary>
        public void CancelTeleportCharge()
        {
            _teleportHeld = false;
            _teleportChargeTimer = 0f;
            _teleportChargeLoggedReady = false;
            HideTeleportMarker();
        }

        /// <summary>
        /// Provide mouse cursor position in world pixel space for teleport targeting.
        /// AS3: World.w.celX / World.w.celY
        /// </summary>
        public void SetCursorWorldPixels(Vector2 cursorPixels)
        {
            _cursorWorldPixels = cursorPixels;
        }

        public void SetIntent(Vector2 moveInput, bool jumpHeld, bool runHeld, bool jumpPressed, bool dashPressed, bool dropThroughPressed, float aimAngle)
        {
            _moveInput = moveInput;
            _jumpHeld = jumpHeld;
            _runHeld = runHeld;
            _aimAngle = aimAngle;

            if (jumpPressed)
            {
                _jumpBufferTimer = jumpBufferSeconds;
            }

            if (dashPressed)
            {
                _dashPressedBuffered = true;
            }

            if (dropThroughPressed)
            {
                _dropThroughPressedBuffered = true;
            }
        }

        /// <summary>
        /// Consume one tick of intent as a <see cref="PFE.Core.Input.PlayerCommand"/> — the
        /// transport-ready form of <see cref="SetIntent(Vector2, bool, bool, bool, bool, bool, float)"/>.
        /// This is the seam a host (applying a received command) or a predicting client (replaying a
        /// buffered command) drives; the intent it carries is identical to the parameter-list form,
        /// so behaviour is unchanged — only the shape of the hand-off differs.
        /// </summary>
        public void SetIntent(in PFE.Core.Input.PlayerCommand command)
        {
            SetIntent(
                new Vector2(command.MoveXFloat, command.MoveYFloat),
                command.JumpHeld,
                command.RunHeld,
                command.JumpPressed,
                command.DashPressed,
                command.DropThroughPressed,
                command.AimAngle);
        }

        private void FixedUpdate()
        {
            if (_motor == null)
            {
                return;
            }

            float dt = Time.fixedDeltaTime;
            MovementMotorState state = _motor.State;

            // Track landing
            _justLanded = !_wasGroundedLastFrame && state.IsGrounded;

            UpdateTimers(state, dt);
            // AS3 `UnitPlayer.as:2839/2864/2931` — every ladder probe is guarded by `!this.noStairs`,
            // and `noStairs` is exactly the third overload tier (`Pers.as:2125`). A player carrying
            // too much cannot climb at all, which is the trap the weight system is built around.
            bool noStairs = _characterStats != null && _characterStats.noStairs;
            bool wantsToUseLadder = !state.IsInWater && !_isLevitating && !noStairs
                                    && Mathf.Abs(_moveInput.y) > 0.5f;
            _motor.SetLadderInput(_moveInput.y, wantsToUseLadder);

            // AS3 `isUp = this.ctr.keyBeUp` (`UnitPlayer.as:2944`). The same axis the ladder call above
            // receives, published separately because the oracle keeps them apart: Up is the ladder's
            // climb key AND the crouch's release key AND the mantle's key (`Unit.as:2108`), and which
            // of the three acts is decided by the geometry, not by the input.
            _motor.SetUpHeld(CrouchStateMath.UpHeld(_moveInput.y));

            UpdateCrouch(state, dt);

            // Levitation update (before gravity/speed resolve so state is current)
            UpdateLevitation(state, dt);

            // Wing flight: cancel conditions only. The state itself is toggled from the air-jump arm
            // of TryConsumeJump, which is where the oracle toggles it (`:2713`).
            UpdateFlight(state);

            float targetSpeed = ResolveTargetHorizontalSpeed(state);
            _motor.SetDesiredHorizontalSpeed(targetSpeed);

            // AS3 `_loc4_ = accel * pers.accelMult` (UnitPlayer.as:2456) — the overload tiers slow
            // the RAMP as well as the ceiling, which is why a 3.5 px/frame cap still feels heavy.
            // Flight halves it (`_loc4_ = 0.5 * accel`, `:2514`): the potion raises the ceiling by
            // 1.3 but makes the approach slower, which is what reads as drifting rather than running.
            float accelMult = _characterStats != null ? _characterStats.accelMult : 1f;
            _motor.SetAccelerationMultiplier(
                _isFlying ? accelMult * FlightMath.AccelMultiplierFor(AlicornBoostActive) : accelMult);
            _motor.SetCrouching(_isCrouching);

            // AS3 `UnitPlayer.as:2640` — `throu = (ctr.keyJump || !stay) && ctr.keySit || …`, which
            // is re-derived EVERY frame. The buffered double-tap below is the oracle's other arm
            // (`keyDubSit`, `:2917-2925`) and it is a one-off: it sets the flag and hands out a 10
            // px/frame push. On its own the port then falls for the pulse's 0.18 s and is caught by the
            // next surface down — on a diagonal staircase that is the tread one step below, so the
            // flight could not be dropped through. The level arm is what keeps `throu` true while the
            // unit is off the ground with Down held, which is how the original falls the whole way.
            _motor.SetDropThroughPlatforms(_dropThroughPressedBuffered
                || UnitDropThroughMath.PlayerShouldDropThrough(_jumpHeld, _moveInput.y, state.IsGrounded));
            _motor.SetGravityScale(ResolveGravityScale(state));

            // Apply levitation vertical speed
            if (_isLevitating)
            {
                float verticalSpeed = ResolveLevitationVerticalSpeed(state, dt);
                _motor.SetDesiredVerticalSpeed(verticalSpeed);
            }
            // Vertical swim control (AS3: `dy -= plavdy * speedPlavMult` — an IMPULSE, not a speed).
            // Only units with canSwim can actively swim; others sink normally.
            //
            // `!_simRegistered`: with the impulse on the sim clock (SimTick) this arm must stand down,
            // or the impulse is applied twice — once per fixed step AND once per step, which is the
            // 1.67x over-application this class comment describes. Unregistered (the legacy path,
            // where the motor steps per FixedUpdate) one call here is one call per step, so the
            // ratio is 1:1 and this arm is correct.
            else if (!_simRegistered && state.IsFullySubmerged && CanSwim)
            {
                ApplySwimImpulse();
            }
            else if (!_simRegistered && _isFlying)
            {
                ApplyFlightImpulse();
            }

            _justDoubleJumped = false;
            _justTeleported = false;
            TryConsumeJump(state);
            TryConsumeDash(state);
            TryConsumeTeleport(state);

            MovementMotorState latestState = _motor.State;
            PlayerLocomotionState locomotionState = ResolveLocomotionState(latestState);

            float normalizedMoveSpeed = ResolveNormalizedMoveSpeed(latestState);

            _currentSnapshot = new PlayerMovementSnapshot(
                locomotionState,
                latestState.Velocity,
                latestState.Position,
                latestState.IsGrounded,
                latestState.IsInWater,
                latestState.IsFullySubmerged,
                latestState.IsOnLadder,
                IsDashing,
                Crouching(latestState),
                ResolveRunningState(latestState),
                latestState.FacingDirection,
                _aimAngle,
                _justDoubleJumped,
                _justLanded,
                normalizedMoveSpeed,
                _isLevitating,
                _justTeleported,
                _crouchRoll);

            _wasGroundedLastFrame = latestState.IsGrounded;
            _dashPressedBuffered = false;
            _dropThroughPressedBuffered = false;

            // Last, so it sees the final state for this tick — the same ordering as AS3, where the
            // precision block runs at the end of control() after movement has resolved.
            PublishPrecisionState(latestState);
        }

        // ──────────────────────────────────────
        //  Crouch (AS3 `isSit`)
        // ──────────────────────────────────────

        /// <summary>
        /// AS3's <c>isSit</c> latch, once per fixed step.
        ///
        /// <para><b>Three separate things live in the oracle's one flag and this method keeps them
        /// separate.</b> (1) The <i>hold debounce</i> — <c>downp</c> — which decides when a held Down
        /// key becomes a crouch. (2) The <i>latch</i>, cleared only by Up or by leaving the ground.
        /// (3) The <i>entry speed</i>, which decides whether that crouch is a roll. Folding (1) or (3)
        /// back into the latch is what produced the shipped behaviour, where crouch was simply
        /// <c>move.y &lt; -0.5</c> and neither the crawl nor the roll was reachable.</para>
        ///
        /// <para><b>What this method does not own: the collision box.</b> <c>SetCrouching</c> asks; the
        /// motor decides, because a player under a low ceiling must stay low even after the latch
        /// clears (AS3's <c>unsit()</c> re-sits on <c>collisionAll()</c>,
        /// <c>Unit.as:2532-2538</c>). <see cref="Crouching"/> therefore ORs the two, and everything
        /// downstream — speed, locomotion state, animation — reads that instead of the latch.</para>
        /// </summary>
        private void UpdateCrouch(MovementMotorState state, float dt)
        {
            bool sitHeld = CrouchStateMath.SitHeld(_moveInput.y);
            bool upHeld = CrouchStateMath.UpHeld(_moveInput.y);

            _sitHeldSeconds = sitHeld ? _sitHeldSeconds + dt : 0f;

            if (!canCrouch)
            {
                ClearCrouch();
                return;
            }

            if (_isCrouching)
            {
                // `stay` for the release test is grounded-and-not-on-a-ladder: a ladder's Down
                // descends (AS3 `isLaz` arm), it does not crouch, so the two states are exclusive.
                if (CrouchStateMath.ShouldEndCrouch(upHeld, sitHeld, state.IsGrounded && !state.IsOnLadder))
                {
                    ClearCrouch();
                }

                return;
            }

            if (!CrouchStateMath.MayBeginCrouch(state.IsGrounded, state.IsInWater, state.IsOnLadder, RunForced))
            {
                return;
            }

            if (_sitHeldSeconds < CrouchStateMath.RequiredHoldSeconds(state.IsOnPlatform, PFE.Core.SimClock.FramesPerSecond))
            {
                return;
            }

            _isCrouching = true;
            _crouchRoll = CrouchStateMath.ShouldRoll(
                speedBeforeCrouch: ResolveSpeedIgnoringCrouch(state),
                walkSpeed: WalkSpeed,
                horizontalVelocity: state.Velocity.x,
                facingDirection: state.FacingDirection,
                horizontalInput: _moveInput.x,
                runHeld: _runHeld,
                runForced: RunForced);
        }

        private void ClearCrouch()
        {
            _isCrouching = false;
            _crouchRoll = false;
        }

        /// <summary>
        /// The crouch the <i>world</i> sees: the latch, or a collision box the motor is still holding
        /// low because standing up is blocked. See <see cref="UpdateCrouch"/>.
        /// </summary>
        private bool Crouching(MovementMotorState state)
        {
            return _isCrouching || state.IsCrouching;
        }

        /// <summary>
        /// AS3's <c>maxSpeed</c> on the frame a crouch begins — computed <i>before</i> <c>sit(true)</c>
        /// ran (<c>UnitPlayer.as:2457-2490</c> vs <c>:2859</c>), so with the crouch term absent. Only
        /// the run/walk distinction matters: the crouch already requires <c>stay</c>, no water, no
        /// ladder and no diagonal, which are the oracle's other overrides.
        /// </summary>
        private float ResolveSpeedIgnoringCrouch(MovementMotorState state)
        {
            float walkSpeed = WalkSpeed;

            if (state.IsOnLadder || state.IsInWater || _isLevitating)
            {
                return walkSpeed;
            }

            if (_runHeld || RunForced)
            {
                return _definition != null ? _definition.RunSpeed : walkSpeed * DefaultRunMultiplier;
            }

            return walkSpeed;
        }

        private float WalkSpeed => _definition != null ? _definition.WalkSpeed : 4f;

        private void UpdateTimers(MovementMotorState state, float dt)
        {
            if (state.IsGrounded)
            {
                _coyoteTimer = coyoteTimeSeconds;
                _airJumpCount = 0;
            }
            else
            {
                _coyoteTimer = Mathf.Max(0f, _coyoteTimer - dt);
            }

            _jumpBufferTimer = Mathf.Max(0f, _jumpBufferTimer - dt);
            _dashCooldownTimer = Mathf.Max(0f, _dashCooldownTimer - dt);
            _dashTimer = Mathf.Max(0f, _dashTimer - dt);
            _teleportCooldownTimer = Mathf.Max(0f, _teleportCooldownTimer - dt);
            _teleportFreezeTimer = Mathf.Max(0f, _teleportFreezeTimer - dt);
        }

        // ──────────────────────────────────────
        //  Levitation
        // ──────────────────────────────────────

        /// <summary>
        /// AS3 <c>loc.levitOn</c> (<c>Location.as:203</c>, parsed from
        /// <c>&lt;options levitoff="1"&gt;</c> at <c>:470-505</c>) — the <b>room's</b> permission for
        /// everything vertical.
        ///
        /// <para><b>This gates more than the hover.</b> In the oracle every air ability carries
        /// <c>loc.levitOn</c> in its own condition, not in a shared outer test:
        /// <c>:2655</c> arms the air jump only when <c>pers.isDJ &amp;&amp; jumpNumb &lt;= 1 &amp;&amp; loc.levitOn</c>
        /// (so without the flag <c>dJump</c> is never set, <c>:2672</c> zeroes <c>jumpp</c>, and the
        /// <c>jumpp &gt; 0</c> arm never runs — no jump <i>and</i> no flight); <c>:2713</c> and
        /// <c>:2760</c> toggle flight only with the flag; <c>:2770</c> hovers only with it; and
        /// <c>:667</c> (<c>if(!loc.levitOn &amp;&amp; isFly)</c>) forces an in-flight player down. A
        /// room that authors <c>levitoff</c> therefore takes the whole toolkit away, which is the
        /// point of the rooms that author it (<c>jump</c>, <c>lift</c>, <c>platform</c>,
        /// <c>tower1</c>, <c>tower2</c>, <c>sliv</c>, <c>zaput</c>, <c>sphera</c>, <c>labirint</c>).</para>
        ///
        /// <para><b>Not the dash.</b> <c>sp_kdash</c> has its own gate through
        /// <see cref="PFE.Systems.Magic.ISpellCaster.LevitationAllowed"/> (<c>Spell.cs:429</c>), because in the oracle
        /// the dash is a spell that consults <c>loc.levitOn</c> where it is cast. Folding the two
        /// together would move when a spell is refused.</para>
        ///
        /// <para>Read fresh from <see cref="TilePhysicsController.CurrentRoom"/> and never cached: the
        /// flag is per-room and the player crosses rooms without a respawn. It is a pure function of
        /// replicated room state, so host and client agree without a new replicated field — the same
        /// shape <c>portoff</c> uses at <c>:1424</c>.</para>
        /// </summary>
        private bool LevitationAllowed
        {
            get
            {
                PFE.Systems.Map.RoomInstance room = _motor != null ? _motor.CurrentRoom : null;
                return room == null || room.environment == null || !room.environment.levitationOff;
            }
        }

        /// <summary>
        /// AS3 <c>loc.sky</c> (<c>&lt;options sky="1"&gt;</c>, the Thunder Head arena) — the room
        /// where flight is not a toggle but the only way to be in the air (<c>Land.as:1267-1272</c>,
        /// <c>UnitPlayer.as:1607-1610</c>), and where the movement ceiling is multiplied
        /// (<c>:2463-2466</c>, <c>:2507-2510</c>).
        ///
        /// <para>Read fresh from <see cref="TilePhysicsController.CurrentRoom"/> for the same reason
        /// <see cref="LevitationAllowed"/> is: the flag is per-room and the player crosses rooms
        /// without a respawn. <c>hasSky</c> is the importer's <c>sky="1"</c> flag
        /// (<c>RoomEnvironment.hasSky</c>), the same value <c>RoomCollisionTileGrid.OpenSky</c>
        /// reads. Visual <c>backwall="sky"</c> is unrelated and never grants flight.</para>
        /// </summary>
        private bool InSkyRoom
        {
            get
            {
                PFE.Systems.Map.RoomInstance room = _motor != null ? _motor.CurrentRoom : null;
                return room != null && room.environment != null && room.environment.hasSky;
            }
        }

        private void UpdateLevitation(MovementMotorState state, float dt)
        {
            if (_isLevitating)
            {
                // Cancel conditions: released jump, grounded, in water, on ladder, dashing — and a
                // room that forbids levitation, which is the oracle's `:667` forcing `isFly` down on
                // entry. A player can cross into a `levitoff` room already hovering.
                if (!_jumpHeld || state.IsGrounded || state.IsInWater || state.IsOnLadder || IsDashing
                    || !LevitationAllowed)
                {
                    EndLevitation();
                    return;
                }

                // Affordability only — the drain is applied once per tick by PlayerManaTicker.
                if (!CanAffordLevitationTick(state))
                {
                    EndLevitation();
                    return;
                }
            }
            else
            {
                // Activation: hold jump while airborne + not grounded + not on ladder + not in water + not dashing
                // Only activate while falling (not during jump rise, to let normal jump complete first)
                if (_abilities != null && _abilities.CanLevitate
                    && LevitationAllowed
                    && _jumpHeld
                    && !state.IsGrounded
                    && !state.IsOnLadder
                    && !state.IsInWater
                    && !IsDashing
                    && state.Velocity.y <= 0.05f)
                {
                    if (HasManaForLevitation())
                    {
                        BeginLevitation(state);
                    }
                }
            }
        }

        private void BeginLevitation(MovementMotorState state)
        {
            _isLevitating = true;
            _levitationStartY = state.Position.y;
            _levitationVerticalSpeed = 0f;
        }

        private void EndLevitation()
        {
            _isLevitating = false;
            _levitationVerticalSpeed = 0f;
        }

        // ──────────────────────────────────────
        //  Wing flight (AS3 `isFly`)
        // ──────────────────────────────────────

        /// <summary>
        /// AS3 <c>isFly = !isFly; this.t_fly = 0; this.ctr.keyJump = false;</c>
        /// (<c>UnitPlayer.as:2713-2722</c>) — reached from the air-jump arm of
        /// <see cref="TryConsumeJump"/>.
        ///
        /// <para><b>Nothing is cleared on the way in or out.</b> The oracle keeps whatever <c>dy</c>
        /// the player already had; the <c>isFly</c> arm of <c>forces()</c> then damps it by 0.9 (or
        /// 0.96 with run held) every frame instead of accelerating it. Zeroing the velocity here
        /// would make the toggle read as a hard brake, which is not what it feels like.</para>
        ///
        /// <para><b><c>if(loc.sky) isFly = true;</c> is reproduced</b> (<c>:2716-2719</c>, and the
        /// entry half at <c>Land.as:1267-1272</c>): in a sky room the toggle can only ever end with
        /// flight ON — see <see cref="InSkyRoom"/>. The every-frame forcing lives in
        /// <see cref="UpdateFlight"/>.</para>
        ///
        /// <para><b>The oracle's second toggle arm is not reproduced, and it is unreachable in
        /// practice.</b> <c>:2760-2769</c> is <c>else if(ableFly &amp;&amp; loc.levitOn &amp;&amp; rat == 0)</c>,
        /// reached when the jump key is held with <c>jumpp</c> already spent to 0 — i.e. the
        /// no-double-jump fallback. <c>jumpp</c> only ever reaches 0 that way when <c>isDJ</c> is 0,
        /// and <c>isDJ</c> is granted by the <c>levitation</c> perk (<c>AllData.as:5327-5330</c>),
        /// which is the level-1 starting perk. So the arm exists for a character who has drunk
        /// <c>potion_rat</c> (<c>&lt;sk id='isDJ' v1='0'/&gt;</c>, <c>:6199</c>) <i>and</i>
        /// <c>potion_fly</c> at once — a combination whose only effect would be to let a rat-shaped
        /// player fly, which is the opposite of what the rat potion is for.</para>
        /// </summary>
        private void ToggleFlight()
        {
            _isFlying = !_isFlying;
            if (InSkyRoom)
            {
                _isFlying = true;
            }
            _flightTime = 0f;
        }

        private void EndFlight()
        {
            _isFlying = false;
            _flightTime = 0f;
        }

        /// <summary>
        /// The three ways flight ends without the player toggling it — and the one room that forces
        /// it back on.
        ///
        /// <para><b>A sky room</b> — <c>UnitPlayer.as:1607-1610</c> runs <c>if(loc.sky) isFly =
        /// true;</c> every frame, and <c>Land.as:1267-1272</c> sets the same on entry. The arena has
        /// no floor to stand on, so flight is not a toggle there and <c>ableFly</c> is never
        /// required; the <c>!LevitationAllowed</c> gate below still wins (no shipped room is both
        /// <c>sky</c> and <c>levitoff</c>).</para>
        ///
        /// <para><b>Water</b> — <c>isFly = false</c> is the first line of the oracle's submerged
        /// branch (<c>UnitPlayer.as:1364</c>), so a flyer who enters deep water is grounded for the
        /// duration.</para>
        ///
        /// <para><b>The room forbids levitation</b> — <c>:667</c>, <c>if(!loc.levitOn &amp;&amp; isFly)</c>.
        /// The oracle runs it on room entry; the port tests it every frame, which is strictly
        /// stronger and covers the same case (a player who flies across a room boundary). Without it
        /// a <c>potion_fly</c> holder could hover over the whole of <c>tower2</c>.</para>
        ///
        /// <para><b><c>ableFly</c> going away</b> — the potion's 120 seconds run out through
        /// <c>Pers.defaultParams</c> putting <c>ableFly</c> back to 0. The oracle has no such check
        /// because <c>isFly</c> there is only ever set while the stat is up; the port needs it
        /// explicitly, because nothing else would ever un-set a toggle whose granting effect has
        /// expired — the player would fly for the rest of the run.</para>
        /// </summary>
        private void UpdateFlight(MovementMotorState state)
        {
            // AS3 `UnitPlayer.as:1607-1610` — `if(loc.sky) isFly = true;`, every frame and
            // unconditionally. The entry half is `Land.as:1267-1272` (`gg.isFly = true`), but the
            // arena is entered through transitions that never run that line, so forcing the flag
            // here covers entry, the double-jump toggle and any other path that cleared it. Water
            // still wins (`:1364`): a submerged flyer is not flying.
            if (InSkyRoom && !state.IsFullySubmerged)
            {
                _isFlying = true;
            }

            if (!_isFlying)
            {
                return;
            }

            if (state.IsFullySubmerged)
            {
                EndFlight();
                return;
            }

            if (!LevitationAllowed)
            {
                EndFlight();
                return;
            }

            // A sky room never needs the `ableFly` grant: the oracle's `Land.as:1267` sets `isFly`
            // on entry with no potion, and `:1607` keeps it set. Without this the flight would end
            // the frame after it started in the arena, where the player carries no `potion_fly`.
            if (InSkyRoom)
            {
                return;
            }

            if (_characterStats == null || _characterStats.ableFly <= 0)
            {
                EndFlight();
            }
        }

        /// <summary>
        /// AS3 <c>:2825-2835</c> — while <c>isFly</c>, <c>keyBeUp</c> does <c>dy -= levidy</c> and
        /// <c>keySit</c> does <c>dy += levidy</c>, plus the hover bob at <c>:746-755</c>
        /// (<c>t_fly += 0.1; dy += sin(t_fly) / 5</c>).
        ///
        /// <para><b>An impulse per frame, like the swim.</b> Nothing here assigns a velocity, so the
        /// bob and the climb both integrate through the motor's own step — the same reason
        /// <see cref="ApplySwimImpulse"/> had to stop assigning one.</para>
        ///
        /// <para><b>The bob is unconditional.</b> The oracle's <c>electroDam</c> variant
        /// (<c>:747-751</c>, a stronger sideways wobble in an electrified room) is not reproduced:
        /// the port has no per-room <c>electroDam</c> on the player, and inventing one would be a
        /// second truth for a value that is not authored anywhere.</para>
        /// </summary>
        private void ApplyFlightImpulse()
        {
            float walkSpeed = _definition != null ? _definition.WalkSpeed : 4f;
            float levidy = FlightMath.VerticalImpulsePixelsPerFrame(walkSpeed);

            // AS3 `UnitPlayer.as:361-366` — the constructor doubles `levidy` while
            // `World.w.alicorn`, so the armour climbs twice as fast as the fly potion. Without this
            // the armour would fly, but "accelerate flight with [Shift]" would be a speed change with
            // no climb to go with it.
            if (_characterStats != null && _characterStats.IsAlicornForm)
            {
                levidy *= FlightMath.AlicornClimbMultiplier;
            }

            if (CrouchStateMath.UpHeld(_moveInput.y) || _jumpHeld)
            {
                _motor.AddVerticalImpulse(levidy);
            }
            else if (CrouchStateMath.SitHeld(_moveInput.y))
            {
                _motor.AddVerticalImpulse(-levidy);
            }

            // The phase advances by the canonical frames this step covers, exactly like the impulse
            // the motor scales by `RateFramesPerStep` — at 60 Hz sim a step is half a 30 Hz frame, so
            // the bob's frequency stays the oracle's 20π-frame period instead of doubling.
            float rateFrames = _motor is TilePhysicsController tileMotor
                ? tileMotor.CanonicalRateFramesPerStep
                : 1f;
            _flightTime = FlightMath.AdvanceFlightTime(_flightTime, rateFrames);
            _motor.AddVerticalImpulse(FlightMath.Bob(_flightTime));
        }

        private bool HasManaForLevitation()
        {
            // Through the interface, never `is PlayerLocomotionAbilities`: a network body wears a
            // different ILocomotionAbilities whose InfiniteMana is always true, and a concrete
            // pattern match would fall through to the null-stats refusal and ground it.
            if (_abilities != null && _abilities.InfiniteMana) return true;
            if (_unitStats == null) return false;
            return _unitStats.Mana.Value > 0f;
        }

        /// <summary>
        /// Whether levitation may continue this frame — a CHECK, not a charge.
        ///
        /// <para>The drain itself is applied by <see cref="PlayerManaTicker"/> →
        /// <see cref="PFE.Systems.RPG.CharacterStats.TickMana"/>, which is AS3's single per-frame
        /// block (<c>UnitPlayer.as:1302-1332</c>) and charges BOTH pools: the budget via
        /// <c>mana += dmana</c> and the organ via <c>manaDamage(...)</c>. This method used to
        /// subtract the cost itself, which would now double-charge the budget and — worse — would
        /// leave the organ wound out of the loop entirely.</para>
        ///
        /// <para>The cost is deliberately per-tick, with no <c>deltaTime</c>: AS3 charges once per
        /// frame and the sim's canonical rate is 30 Hz, so a per-second conversion here was the
        /// bug rather than the fix. The previous <c>cost *= dt</c> made levitation's cost depend on
        /// Unity's fixed-step setting.</para>
        /// </summary>
        private bool CanAffordLevitationTick(MovementMotorState state)
        {
            if (_abilities != null && _abilities.InfiniteMana) return true;
            if (_unitStats == null) return false;
            if (_abilities == null) return false;

            float cost = _abilities.LevitationManaCostPerTick;

            // Extra cost when ascending (AS3's `levitup` branch, UnitPlayer.as:1311-1314).
            if (state.Velocity.y > 0.05f)
            {
                cost += _abilities.LevitationManaCostUpward;
            }

            return _unitStats.Mana.Value >= cost;
        }

        private float ResolveLevitationVerticalSpeed(MovementMotorState state, float dt)
        {
            if (_abilities == null) return 0f;

            float accel = _abilities.LevitationAcceleration;
            float maxHeight = _abilities.LevitationMaxHeight;
            float verticalInput = _moveInput.y; // -1 to 1

            // Height cap: prevent ascending beyond max height from levitation start
            float currentHeight = state.Position.y - _levitationStartY;
            if (currentHeight >= maxHeight && verticalInput > 0f)
            {
                verticalInput = 0f;
            }

            // Ceiling: don't push upward when head is against a solid tile
            if (state.HitCeiling && verticalInput > 0f)
            {
                verticalInput = 0f;
            }

            // Match horizontal walk speed for consistent feel
            float walkSpeed = _definition != null ? _definition.WalkSpeed : 4f;
            float targetVerticalSpeed = verticalInput * walkSpeed;

            // Smooth acceleration toward target (same feel as horizontal movement)
            _levitationVerticalSpeed = Mathf.MoveTowards(
                _levitationVerticalSpeed,
                targetVerticalSpeed,
                accel * dt * 60f);

            return _levitationVerticalSpeed;
        }

        // ──────────────────────────────────────
        //  Swimming
        // ──────────────────────────────────────

        private SimLoop _simLoop;
        private bool _simRegistered;

        /// <summary>
        /// One impulse per AS3 frame, so it is applied once per <b>sim step</b> and never per
        /// <c>FixedUpdate</c> — see the class comment for why the difference is the swim speed.
        ///
        /// <para><see cref="SimTickOrder.Input"/> rather than <c>PlayerMotor</c>: the motor consumes
        /// the pending impulse inside its own step (20), so this has to run before it. That is also
        /// the oracle's order — <c>control()</c> reads the key and writes <c>dy</c>, then
        /// <c>run()</c> integrates.</para>
        /// </summary>
        public int TickOrder => SimTickOrder.Input;

        /// <summary>Puts the swim impulse on the sim clock. Safe to call twice.</summary>
        public void AttachSimulation(SimClock clock, SimLoop loop)
        {
            if (loop == null)
            {
                return;
            }

            _simLoop = loop;
            if (!_simRegistered)
            {
                _simLoop.Register(this);
                _simRegistered = true;
            }
        }

        public void SimTick(int tickIndex)
        {
            // `_isLevitating` is a level set in FixedUpdate; a levitating player does not swim
            // (`UnitPlayer.as:2804` is gated on isPlav, and levitation stands the swim down).
            if (_motor == null || _isLevitating)
            {
                return;
            }

            // Flight owns the vertical input while it is on: AS3's `isFly` arm of `control()`
            // (`:2825-2835`) is an `if(isFly)` that sits beside the swim arm, never inside it, and a
            // flyer is never submerged (water cancels flight, `:1364`). Returning here keeps the two
            // impulse sources mutually exclusive, which matters because both add to `dy`.
            if (_isFlying)
            {
                ApplyFlightImpulse();
                return;
            }

            // `isPlav`, not `inWater`: AS3 only accepts the swim keys while the 75% sample is wet.
            // Read from the motor, i.e. the state the last step left behind — the same value
            // FixedUpdate's `state.IsFullySubmerged` sees.
            //
            // `_moveInput`/`_jumpHeld` are the frame-boundary snapshot FixedUpdate fills in, which is
            // exactly what `ISimTickable` asks a tick to read: a level gathered once per frame, not a
            // value sampled inside the tick. At most one fixed step of latency, and the oracle has
            // the same one — `control()` reads the key state the frame handler last wrote.
            MovementMotorState state = _motor.State;
            if (!state.IsFullySubmerged || !CanSwim)
            {
                return;
            }

            ApplySwimImpulse();
        }

        private void OnDestroy()
        {
            if (_simLoop != null && _simRegistered)
            {
                _simLoop.Unregister(this);
                _simRegistered = false;
            }
        }

        /// <summary>
        /// AS3's swim control: an <b>impulse added to <c>dy</c> every frame</b>, not a target speed.
        ///
        /// <para><c>UnitPlayer.as:2804-2807</c> is <c>if(isPlav &amp;&amp; keyBeUp &amp;&amp; !keyJump)
        /// dy -= plavdy * pers.speedPlavMult</c>, and <c>:2700-2703</c> is the same impulse for
        /// <c>keyJump</c> while <c>isPlav</c> — which is why a swimmer's jump key does not jump, it
        /// swims. <c>:2873</c> adds half of it downward for <c>keySit</c>. The water's
        /// <c>dy *= 0.8</c> (<c>Unit.as:1931</c>, the motor's drag) is what turns the impulse into a
        /// terminal speed; see <see cref="PFE.Systems.Physics.SwimMath"/> for the arithmetic and for
        /// why the old assigned-speed form could not carry the unit out of the water.</para>
        ///
        /// <para><b>One impulse per frame, not two.</b> The up-key and jump arms are mutually
        /// exclusive in the oracle (<c>keyBeUp &amp;&amp; !keyJump</c>), so holding both must not swim
        /// at twice the speed — hence the early return rather than two calls.</para>
        /// </summary>
        private void ApplySwimImpulse()
        {
            float walkSpeed = _definition != null ? _definition.WalkSpeed : 4f;

            // `pers.speedPlavMult` multiplies BOTH the up and the down impulse in the oracle
            // (`:2702`, `:2806`, `:2873`), which is why it is read once here rather than per arm.
            // `potion_swim` doubles it, so the potion makes a stroke climb twice as fast as well as
            // swim twice as fast horizontally — one stat, three products.
            float mult = _characterStats != null ? _characterStats.speedPlavMult : 1f;

            if (CrouchStateMath.UpHeld(_moveInput.y) || _jumpHeld)
            {
                _motor.AddVerticalImpulse(SwimMath.UpImpulsePixelsPerFrame(walkSpeed) * mult);
                return;
            }

            if (CrouchStateMath.SitHeld(_moveInput.y))
            {
                _motor.AddVerticalImpulse(-SwimMath.DownImpulsePixelsPerFrame(walkSpeed) * mult);
            }
        }

        // ──────────────────────────────────────
        //  Horizontal speed
        // ──────────────────────────────────────

        private float ResolveTargetHorizontalSpeed(MovementMotorState state)
        {
            if (IsTeleporting)
            {
                return 0f;
            }

            if (state.IsOnLadder)
            {
                return 0f;
            }

            ResolveWalkAndRun(out float walkSpeed, out float runSpeed);
            float speed = walkSpeed;

            if (_isFlying)
            {
                // AS3 `UnitPlayer.as:2456-2516` — the movement block is a LADDER that picks a
                // ceiling, and the `isFly` arm then MULTIPLIES that pick by 1.3 (`:2500-2502`); it
                // does not reset to walking speed. The run term (`:2472-2474` `if(isRun && stay)
                // maxSpeed = runSpeed`) is therefore still live while flight is on: a grounded flyer
                // holding Shift runs at `runSpeed * 1.3`. The port used to assign `walkSpeed * 1.3`
                // here outright, which silently dropped the run key for as long as `_isFlying` was
                // set (the double-jump toggle, a potion, the Alicorn Armour, a sky room) — the
                // "can't sprint any more" report once the flight fix let the flag engage.
                //
                // `:2463-2466` `if(loc.sky) maxSpeed *= 3;` runs BEFORE the run assignment, so a
                // grounded runner in a sky room gets `runSpeed` (not x3) and an airborne flyer gets
                // `walkSpeed * 3`; both orderings live in FlightMath.FlyingCeiling. Crouch sits
                // after run in the ladder (`:2476-2478`) and overwrites it; water cannot reach this
                // branch because a submerged flyer's flight is ended in UpdateFlight.
                bool flyingGroundedRun = (_runHeld || RunForced) && state.IsGrounded;
                bool flyingCrouched = Crouching(state);
                speed = flyingCrouched
                    ? walkSpeed * Mathf.Clamp(crouchSpeedMultiplier, 0.1f, 1f) * FlightMath.SpeedMultiplier
                    : FlightMath.FlyingCeiling(
                        walkSpeed,
                        runSpeed,
                        running: (_runHeld || RunForced) && state.IsGrounded,
                        inSky: InSkyRoom);

                // AS3 `UnitPlayer.as:2488-2491` runs BEFORE `if(isFly)` (`:2500-2516`):
                //   - Normal airborne cruising (`!flyingGroundedRun && !InSkyRoom`) has `maxSpeed == walkSpeed`
                //     at `:2488`, so heavy weapons do NOT slow it (the `1.3` multiply comes later).
                //   - Grounded running (`flyingGroundedRun && runSpeed > walkSpeed`) and sky-room non-boost
                //     cruising (`!flyingGroundedRun && InSkyRoom`) exceed `walkSpeed` at `:2488`, so they DO
                //     take the penalty (multiplication commutes with `FlightMath.SpeedMultiplier`).
                //   - `AlicornBoostActive` below overwrites `speed` outright (`:2506`), so heavy Alicorn
                //     weapons (`a_expl`, `a_fire`, `a_energ`) never slow the Alicorn flight boost.
                if (!flyingCrouched && WeaponMassProvider != null && (flyingGroundedRun ? runSpeed > walkSpeed : InSkyRoom))
                {
                    float bigGunsSlow = _characterStats != null ? _characterStats.bigGunsSlow : 0;
                    speed = PFE.Sim.Physics.HeavyWeaponSpeedMath.Apply(
                        speed, walkSpeed, WeaponMassProvider(), bigGunsSlow);
                }

                // `:2503-2511` — the Alicorn Armor's Shift boost REPLACES that ceiling with
                // `runSpeed * pers.alicornFlyMult`, and needs more than 20 mana. The boost's own
                // `if(loc.sky) maxSpeed *= 2` is its own term: the ladder's terms are overwritten,
                // not compounded (`maxSpeed = runSpeed * …` is an assignment).
                if (AlicornBoostActive)
                {
                    ResolveWalkAndRun(out _, out float flyRunSpeed);
                    speed = FlightMath.AlicornFlySpeed(flyRunSpeed, _characterStats.alicornFlyMult)
                        * (InSkyRoom ? FlightMath.SkyBoostMultiplier : 1f);
                }
            }
            else if (_isLevitating)
            {
                speed *= DefaultLevitationHorizontalSpeedMultiplier;
            }
            else if (Crouching(state))
            {
                speed *= Mathf.Clamp(crouchSpeedMultiplier, 0.1f, 1f);
            }
            else if (state.IsInWater)
            {
                // AS3 `:2484-2487` — `maxSpeed = plavSpeed * pers.speedPlavMult`. `swimSpeedMultiplier`
                // is this port's stand-in for the ratio `plavSpeed / walkSpeed` (the oracle's own
                // `plavSpeed` is a setSpeeds product the port does not model separately), so the
                // stat multiplies the result. `potion_swim`'s ×2 therefore doubles the swim speed and
                // leaves every other movement mode alone.
                float plavMult = _characterStats != null ? _characterStats.speedPlavMult : 1f;
                speed *= Mathf.Clamp(swimSpeedMultiplier, 0.1f, 1f) * plavMult;
            }
            else if (_runHeld || RunForced)
            {
                speed = runSpeed;
            }

            // AS3 `UnitPlayer.as:2488-2490` — a heavy weapon costs you speed while running, and the
            // `bigsize` perk removes the penalty (`Pers.bigGunsSlow` 1 -> 0). It sits AFTER the
            // run/crouch/swim ladder and BEFORE `if(isFly)` (handled inside the flying branch above
            // so normal flight cruising and the Alicorn boost are not penalized).
            if (!_isFlying && WeaponMassProvider != null)
            {
                float bigGunsSlow = _characterStats != null ? _characterStats.bigGunsSlow : 0;
                speed = PFE.Sim.Physics.HeavyWeaponSpeedMath.Apply(
                    speed, walkSpeed, WeaponMassProvider(), bigGunsSlow);
            }

            // Apply ability multiplier
            if (_abilities != null)
            {
                // MoveSpeedMultiplier already folds `allSpeedMult` in (that is ILocomotionAbilities'
                // published contract, pinned by StatBlockBridgeTests), and the setSpeeds chain above
                // has just applied allSpeedMult to the walk speed and clamped the result. What is
                // left for this line to apply is the inspector's TEST KNOB alone, so the shared
                // factor is divided back out rather than applied twice.
                float allSpeedMult = _characterStats != null ? _characterStats.allSpeedMult : 1f;
                speed *= allSpeedMult > 0f ? _abilities.MoveSpeedMultiplier / allSpeedMult : 1f;
            }

            return _moveInput.x * speed;
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.setSpeeds()</c> (<c>UnitPlayer.as:523-536</c>) — the two speeds the
        /// movement block then picks between, with the carry-weight ceiling applied.
        ///
        /// <code>
        /// walkSpeed = osnSpeed * pers.allSpeedMult;
        /// if(walkSpeed &gt; pers.maxSpeed) walkSpeed = pers.maxSpeed;
        /// runSpeed  = walkSpeed * pers.runSpeedMult;
        /// if(runSpeed  &gt; pers.maxSpeed) runSpeed  = pers.maxSpeed;
        /// </code>
        ///
        /// <para><b>The clamp is on BOTH, and the run is derived from the clamped walk.</b> That
        /// ordering is what makes the overload tiers absolute: at two steps <c>maxSpeed</c> is 3.5, so
        /// a 4 px/frame walk becomes 3.5 and a 2× run is also 3.5 — the player cannot outrun the
        /// penalty by holding the run key. Clamping only the walk would leave the run at 8.</para>
        ///
        /// <para><b><c>runSpeedMult</c> replaces the row's <c>@run</c>.</b> The oracle overwrites
        /// <c>runSpeed</c> here on every recompute, so a family row's <c>run</c> attribute never
        /// reaches the player's run speed; the port used to read <c>UnitDefinition.RunSpeed</c>
        /// instead, which made the <c>potion_speed</c> perk's multiplier inert.</para>
        ///
        /// <para><b>No <c>CharacterStats</c> keeps the old shape.</b> A test rig or an NPC-shaped
        /// motor has no Pers to read, so the row's own two speeds are used unchanged — the same
        /// answer the port gave before this chain existed.</para>
        /// </summary>
        private void ResolveWalkAndRun(out float walkSpeed, out float runSpeed)
        {
            float baseWalk = _definition != null ? _definition.WalkSpeed : 4f;

            if (_characterStats == null)
            {
                walkSpeed = baseWalk;
                runSpeed = _definition != null ? _definition.RunSpeed : baseWalk * DefaultRunMultiplier;
                return;
            }

            float maxSpeed = _characterStats.maxSpeed;
            walkSpeed = Mathf.Min(baseWalk * _characterStats.allSpeedMult, maxSpeed);
            runSpeed = Mathf.Min(walkSpeed * _characterStats.runSpeedMult, maxSpeed);
        }

        /// <summary>
        /// AS3 <c>runForever &gt; 0</c> — the <c>horror</c> effect's forced run
        /// (<c>AllData.as:5963</c> → <c>UnitPlayer.as:2467</c>).
        ///
        /// <para><b>It substitutes for the run key, and nothing else.</b> The oracle is
        /// <c>isRun = (possRun || stam &gt; 200) &amp;&amp; ctr.keyRun || runForever &gt; 0</c>, so the
        /// forced term sits exactly where the key sits — which is why this is folded in beside
        /// <c>_runHeld</c> rather than short-circuiting the speed. The port maps the run key to
        /// <c>IsDashing</c> (see <c>PlayerController</c>), so the substitution lands in the same
        /// place.</para>
        /// </summary>
        private bool RunForced => _characterStats != null && _characterStats.runForever > 0;

        /// <summary>
        /// AS3 <c>World.w.alicorn &amp;&amp; this.ctr.keyRun &amp;&amp; mana &gt; 20</c> (<c>UnitPlayer.as:2503</c>)
        /// — the Alicorn Armor's Shift boost. It raises the flying ceiling
        /// (<see cref="ResolveTargetHorizontalSpeed"/>) and restores the full acceleration ramp
        /// (<c>_loc4_ = accel</c>, <c>:2505</c>; see <c>FixedUpdate</c>), which is why both read
        /// this one predicate. <c>_runHeld</c> is the port's run key (AS3 <c>ctr.keyRun</c>); the
        /// mana floor is read from the budget the drain charges.
        /// </summary>
        private bool AlicornBoostActive =>
            _characterStats != null && _characterStats.IsAlicornForm
            && FlightMath.AlicornBoostActive(
                alicorn: true,
                runHeld: _runHeld || RunForced,
                mana: _unitStats != null ? _unitStats.Mana.Value : 0f);

        // ──────────────────────────────────────
        //  Gravity
        // ──────────────────────────────────────

        private float ResolveGravityScale(MovementMotorState state)
        {
            if (IsTeleporting)
            {
                return 0f;
            }

            if (state.IsOnLadder)
            {
                return 0f;
            }

            // AS3's `isFly` arm of `forces()` (`UnitPlayer.as:734-756`) never reaches the gravity
            // line: flying is damped, not accelerated, so the vertical integrates free. This is the
            // whole of "the potion lets you fly" as far as gravity is concerned.
            if (_isFlying)
            {
                return 0f;
            }

            if (state.IsInWater)
            {
                // AS3 `Unit.as:1929` — `dy += World.ddy * this.ddyPlav`, i.e. the swim gravity is the
                // world's gravity scaled by the unit's own `ddyPlav`. `swimGravityScale` is this
                // motor's static stand-in for that product, so the stat multiplies it: the default 1
                // leaves today's behaviour untouched, and `potion_swim`'s ×0 removes gravity outright
                // (a swimmer who rises and stays risen rather than bobbing back down).
                float ddyPlav = _characterStats != null ? _characterStats.ddyPlav : 1f;
                return swimGravityScale * ddyPlav;
            }

            if (IsDashing)
            {
                return 0.6f;
            }

            if (_isLevitating)
            {
                return 0f;
            }

            if (!state.IsGrounded)
            {
                if (state.Velocity.y > 0.05f)
                {
                    return _jumpHeld ? jumpHoldGravityScale : jumpCutGravityScale;
                }

                return fallGravityScale;
            }

            return 1f;
        }

        // ──────────────────────────────────────
        //  Jump
        // ──────────────────────────────────────

        private void TryConsumeJump(MovementMotorState state)
        {
            if (_jumpBufferTimer <= 0f)
            {
                return;
            }

            // No jumping out of levitation — releasing jump ends it, re-pressing shouldn't re-jump
            if (_isLevitating)
            {
                return;
            }

            // Fully submerged swimmers: can't normal-jump, the swim impulse handles upward movement.
            // AS3 has the same shape — while `isPlav`, the jump key takes the `dy -= plavdy` arm
            // (`UnitPlayer.as:2700`) and never reaches the `jumpp > 0` jump arm, so a swimmer cannot
            // jump and `jumpp` is never even charged (it is only set while `stay`). Holding the key
            // still swims up, through `_jumpHeld` in ApplySwimImpulse.
            // Wading (IsInWater but not fully submerged) still allows jumping out of water.
            // Non-swimmers can still attempt to jump while submerged.
            if (state.IsFullySubmerged && CanSwim)
            {
                _jumpBufferTimer = 0f;
                return;
            }

            // AS3 `dy = -jumpdy * pers.jumpMult` (UnitPlayer.as:2755). Both halves matter:
            //
            //  * `jumpdy` is the UNIT's field, and for the player `Pers.defaultParams()` writes 12
            //    over whatever the family row said (Pers.as:849). The port read the row instead
            //    (`UnitDefinition.JumpForce`, 15 for the pony), which both disagreed with the
            //    oracle's own default and left the `jump` perk's `+2` per rank with nothing to add
            //    to. The CharacterStats value is the one the perk raises.
            //  * `jumpMult` is the carry-weight term: 1 normally, 0.5 at two overload steps and 0 at
            //    three (Pers.as:2126-2132), so an overloaded player cannot jump at all.
            float baseJumpForce = _characterStats != null
                ? _characterStats.jumpdy
                : (_definition != null ? _definition.JumpForce : 15f);
            float jumpMult = _characterStats != null ? _characterStats.jumpMult : 1f;
            float jumpForceMultiplier = _abilities != null ? _abilities.JumpForceMultiplier : 1f;

            if (state.IsOnLadder)
            {
                _motor.Jump(baseJumpForce * jumpMult);
                _jumpBufferTimer = 0f;
                _coyoteTimer = 0f;
                return;
            }

            // Ground jump (includes coyote time)
            bool canUseGroundJump = state.IsGrounded || _coyoteTimer > 0f;
            if (canUseGroundJump)
            {
                _motor.Jump(baseJumpForce * jumpForceMultiplier * jumpMult);
                _jumpBufferTimer = 0f;
                _coyoteTimer = 0f;
                return;
            }

            // Air jump (double jump)
            //
            // AS3 `:2655` — `else if(!stay && !this.ctr.keyJump && this.pers.isDJ
            // && this.jumpNumb <= 1 && loc.levitOn) { this.jumpp = this.maxdjumpp; this.dJump = true; }`.
            // The room's permission is in the SAME condition as the perk, so without it `dJump` is
            // never set: `:2672` then zeroes `jumpp` and the `jumpp > 0` arm below never runs. That
            // is why this one gate also disables the flight toggle inside the block — in the oracle
            // the toggle sits under `if(dJump)`, and `dJump` cannot be true here.
            if (_abilities != null && _abilities.CanDoubleJump && LevitationAllowed)
            {
                int maxAirJumps = _abilities.MaxJumpCount - 1; // MaxJumpCount includes ground jump
                if (_airJumpCount < maxAirJumps)
                {
                    // AS3 `:2713` — `if(this.dJump && this.pers.ableFly && loc.levitOn)
                    // { isFly = !isFly; t_fly = 0; ctr.keyJump = false; }`. The fly potion does not
                    // ADD a third jump: it turns the double-jump press into a flight toggle. The
                    // oracle's `dJump` term is exactly this branch (the air jump is armed), so the
                    // only extra condition is `ableFly` — and water, which cancels flight (`:1364`).
                    if (FlightMath.TogglesFlight(_characterStats != null ? _characterStats.ableFly : 0,
                                                 state.IsFullySubmerged))
                    {
                        ToggleFlight();
                        _jumpBufferTimer = 0f;
                        return;
                    }

                    // AS3 `dy = -this.djumpdy * this.pers.jumpMult` (UnitPlayer.as:2725) — the double
                    // jump has its OWN impulse (6, Pers.as:850), not a ratio of the first one. The
                    // ratio stays as the fallback for a rig with no CharacterStats, which is what the
                    // port used unconditionally before this.
                    float airJumpRatio = _abilities.AirJumpForceRatio;
                    float airJumpForce = _characterStats != null
                        ? _characterStats.djumpdy * jumpForceMultiplier * jumpMult
                        : baseJumpForce * jumpForceMultiplier * airJumpRatio;
                    _motor.Jump(airJumpForce);
                    _airJumpCount++;
                    _jumpBufferTimer = 0f;
                    _justDoubleJumped = true;
                }
            }
        }

        // ──────────────────────────────────────
        //  Dash
        // ──────────────────────────────────────

        private void TryConsumeDash(MovementMotorState state)
        {
            if (!_dashPressedBuffered || !canDash || _dashCooldownTimer > 0f || IsDashing)
            {
                return;
            }

            if (!state.IsGrounded || state.IsOnLadder)
            {
                return;
            }

            // AS3 `UnitPlayer.as:2592`/`:2615` — the dash condition carries `!isSit`. It was
            // unreachable while the crouch was a key level (you could not be crouched and double-tap a
            // direction at the same time); with the latch it is a real input, so the gate has to exist.
            if (Crouching(state))
            {
                return;
            }

            // AS3 `… && this.pers.speedShtr <= 0 …` in both dash arms — ANY carry-weight penalty
            // takes the dash away, not just the overload tier. The dash is the one movement verb the
            // weight system removes before it removes walking.
            if (_characterStats != null && _characterStats.speedShtr > 0)
            {
                return;
            }

            float directionX = Mathf.Abs(_moveInput.x) > 0.1f ? Mathf.Sign(_moveInput.x) : state.FacingDirection;
            Vector2 dashDirection = new Vector2(directionX, 0f);
            if (dashDirection.sqrMagnitude <= 0f)
            {
                dashDirection = Vector2.right;
            }

            // The oracle dashes at `this.dash`, a unit field, so the run-speed chain does not feed it
            // — but the CEILING still applies, because `setSpeeds` already clamped `runSpeed` and the
            // dash is derived from the same movement numbers. Using the resolved run speed keeps the
            // dash from outrunning an overload the player is standing in.
            ResolveWalkAndRun(out _, out float runSpeed);
            float dashSpeed = runSpeed * dashSpeedMultiplier;
            _motor.Dash(dashDirection, dashSpeed, dashDurationSeconds);
            _dashTimer = dashDurationSeconds;
            _dashCooldownTimer = dashCooldownSeconds;
        }

        // ──────────────────────────────────────
        //  Teleport
        // ──────────────────────────────────────

        /// <summary>
        /// AS3 teleport: hold Q to charge (portTime frames), release to blink to mouse cursor.
        /// No range limit — can teleport anywhere on the revealed map if the destination is clear.
        /// Target is snapped to tile grid (AS3: Math.round(celX / tileX) * tileX).
        /// </summary>
        private void TryConsumeTeleport(MovementMotorState state)
        {
            if (_abilities == null || !_abilities.CanTeleport)
            {
                if (TelekinesisTrace.Enabled && !_teleportUnavailableLogged)
                {
                    _teleportUnavailableLogged = true;
                    TelekinesisTrace.Log(
                        $"[6] teleport DISABLED: _abilities={(_abilities == null ? "NULL" : "present")}, " +
                        $"CanTeleport={(_abilities != null && _abilities.CanTeleport)}. Q can never teleport in this state.");
                }
                HideTeleportMarker();
                return;
            }
            if (IsTeleporting)
            {
                HideTeleportMarker();
                return;
            }

            // There is deliberately NO held-object gate here. AS3's teleport path is checkPort()
            // (UnitPlayer.as:1690), which tests mana, loc.sky, tile visibility >= 0.8 and
            // collisionUnit — nothing about teleObj — and actPort() does not drop the held prop
            // either. An earlier version of this method refused to charge while IsHoldingObject,
            // which meant that as soon as grabbing worked, holding Q silently stopped teleporting.
            // That gate was invented, not ported.

            if (_teleportHeld)
            {
                // Accumulate charge while key is held (AS3: t_port++)
                // Only charge if cooldown is done and preconditions met
                if (_teleportCooldownTimer > 0f || IsDashing || state.IsOnLadder)
                {
                    if (_teleportChargeTimer > 0f)
                    {
                        TelekinesisTrace.Log(
                            $"teleport charge RESET: cooldown={_teleportCooldownTimer:F2}s dashing={IsDashing} onLadder={state.IsOnLadder}");
                    }
                    _teleportChargeTimer = 0f;
                    HideTeleportMarker();
                    return;
                }

                // Mana pre-check (don't charge if we can't afford it)
                if (!HasManaForTeleport())
                {
                    if (_teleportChargeTimer > 0f)
                    {
                        TelekinesisTrace.Log("teleport charge RESET: not enough mana");
                    }
                    _teleportChargeTimer = 0f;
                    HideTeleportMarker();
                    return;
                }

                _teleportChargeTimer += Time.fixedDeltaTime;

                // GUI.as:1977 — the destination square is drawn from the 15th frame of the charge on,
                // in one of three frames chosen by checkPort() (GUI.as:1536-1551).
                UpdateTeleportMarker();

                // Log the crossing only. Whether the charge REACHES portTime is the whole question;
                // a line per frame for the duration of the hold would bury it.
                if (!_teleportChargeLoggedReady &&
                    _teleportChargeTimer >= _abilities.TeleportChargeTimeSeconds)
                {
                    _teleportChargeLoggedReady = true;
                    TelekinesisTrace.Log(
                        $"teleport charge REACHED portTime ({_teleportChargeTimer:F2}s >= " +
                        $"{_abilities.TeleportChargeTimeSeconds:F2}s) -- releasing Q now will teleport");
                }
                return;
            }

            // Key was released — check if charge is sufficient.
            // NOTE this branch runs every frame while Q is up, so nothing below may log unless a charge
            // was actually in progress.
            float chargedTime = _teleportChargeTimer;
            _teleportChargeTimer = 0f;
            _teleportChargeLoggedReady = false;
            HideTeleportMarker();
            bool hadCharge = chargedTime > 0f;

            if (chargedTime < _abilities.TeleportChargeTimeSeconds)
            {
                if (hadCharge)
                {
                    TelekinesisTrace.Log(
                        $"teleport REFUSED: charge too short ({chargedTime:F2}s < " +
                        $"{_abilities.TeleportChargeTimeSeconds:F2}s) -- hold Q longer");
                }
                return;
            }

            // AS3 `loc.portOn` — the ROOM's teleport restriction (`<options portoff="1">`,
            // Location.as:487-490), read in the cast's own condition:
            //   `if(t_port >= pers.portTime && pers.portPoss && pers.spellsPoss && loc.portOn) actPort()`
            //   (UnitPlayer.as:2168), and again at the top of `actPort` itself (:1629).
            //
            // Deliberately NOT at the top of this method with the ability gate. AS3 lets the charge
            // run — `t_port++` has no portOn test (:2162-2166) and the destination square is drawn from
            // frame 15 — and only the release is refused. Gating the charge would change when the
            // marker appears, which is a visible difference in a room whose whole point is that the
            // spell does not work there.
            PFE.Systems.Map.RoomInstance teleportRoom = _motor != null ? _motor.CurrentRoom : null;
            if (teleportRoom != null && teleportRoom.environment != null &&
                teleportRoom.environment.teleportOff)
            {
                TelekinesisTrace.Log(
                    $"teleport REFUSED: room '{teleportRoom.id}' authors portoff, so teleportation is " +
                    "disabled here (UnitPlayer.as:2168)");
                return;
            }

            if (_teleportCooldownTimer > 0f)
            {
                TelekinesisTrace.Log($"teleport REFUSED: cooldown {_teleportCooldownTimer:F2}s remaining");
                return;
            }
            if (IsDashing || state.IsOnLadder)
            {
                TelekinesisTrace.Log($"teleport REFUSED: dashing={IsDashing} onLadder={state.IsOnLadder}");
                return;
            }
            if (!HasManaForTeleport())
            {
                TelekinesisTrace.Log("teleport REFUSED: not enough mana");
                return;
            }

            TelekinesisTrace.Log(
                $"teleport RELEASED with a valid charge ({chargedTime:F2}s) -- cursor=({_cursorWorldPixels.x:F1},{_cursorWorldPixels.y:F1})px");

            // Snap the cursor to the destination cell. AS3: UnitPlayer.as:1641-1642 —
            //   _loc1_ = Math.round(celX / tileX) * tileX;
            //   _loc2_ = Math.round(celY / tileY + 1) * tileY - 1;
            // The y expression is NOT portable as written: AS3's y grows downward, so "+ tileY - 1"
            // puts the feet one pixel above the destination cell's BOTTOM seam. Copied into this y-up
            // motor it evaluates to `round(y/tile)*tile + tile - 1`, one whole cell ABOVE the cursor —
            // every indoor destination landed inside the ceiling, CanTeleportTo refused it, and
            // teleporting looked broken in every room with a roof while still working under open sky.
            // See PlayerTeleportTargetMath for the derivation.
            PlayerTeleportTargetMath.Target target =
                PlayerTeleportTargetMath.Resolve(_cursorWorldPixels, WorldConstants.TILE_SIZE);
            float targetX = target.FeetPixelX;
            float targetY = target.FeetPixelY;

            ResolveTeleportProbe(out float hw, out float hh);

            // TODO: Visibility check — tile.visi >= 0.8 (UnitPlayer.as:1701). The port has no per-tile
            // visibility: fog is a render-pass shader over the backdrop, and nothing writes an AS3-style
            // `Tile.visi` back to the tile data. Outdoors the oracle skips the test anyway (`loc.sky`),
            // and indoors the port currently allows the teleport on collision alone. Not invented here.
            if (!_motor.CanTeleportTo(targetX, targetY, hw, hh))
            {
                TelekinesisTrace.Log(
                    $"teleport REFUSED: destination ({targetX:F0},{targetY:F0}) is not clear " +
                    $"(CanTeleportTo false; probe half-extents {hw:F1}x{hh:F1})");
                return;
            }

            // `manaSpell` drops the held telekinetic target (`UnitPlayer.as:1710-1719`, reached from
            // `UnitPlayer.as:1646`), so teleporting always releases what is being carried.
            // (The Q-charge itself is only suppressed on a successful GRAB, not while holding — AS3
            // clears `keyTele` at grab time, `:1832`, and leaves it set on the drop branch `:1749-1753`.)

            // Execute teleport
            _motor.TeleportTo(targetX, targetY);

            Telekinesis?.Drop("teleport");

            TelekinesisTrace.Log($"teleport EXECUTED to ({targetX:F0},{targetY:F0})");

            // Drain mana — the BUDGET pool (AS3 Unit.mana, 1000), not the mana organ.
            // TeleportManaCost already folds in allDManaMult (AS3's `portMana * allDManaMult`).
            if (_abilities == null || !_abilities.InfiniteMana)
            {
                _unitStats.Mana.Value -= _abilities.TeleportManaCost;
            }

            // End levitation if active
            if (_isLevitating)
            {
                EndLevitation();
            }

            _teleportCooldownTimer = _abilities.TeleportCooldownSeconds;
            _teleportFreezeTimer = DefaultTeleportFreezeDuration;
            _justTeleported = true;
        }

        /// <summary>
        /// AS3's teleport affordability test — <c>UnitPlayer.as:1633</c>:
        /// <c>mana &lt; pers.portMana * pers.allDManaMult &amp;&amp; mana &lt; maxmana * 0.99</c>.
        ///
        /// <para>Note the <c>&amp;&amp;</c>: the refusal needs BOTH conditions, so a pool at or above
        /// 99% of its ceiling teleports regardless of cost. That looks like a bug and probably is
        /// one, but it is the oracle. It is routed through
        /// <see cref="PFE.Systems.RPG.CharacterStats.CanAffordMagicMana"/> so the rule lives in one
        /// place — duplicating it here is how the two copies would drift.</para>
        /// </summary>
        private bool HasManaForTeleport()
        {
            if (_abilities != null && _abilities.InfiniteMana) return true;
            if (_unitStats == null) return false;

            float cost = _abilities.TeleportManaCost;

            if (_abilities is PlayerLocomotionAbilities stats && stats.CharacterStats != null)
            {
                return stats.CharacterStats.CanAffordMagicMana(cost);
            }

            // No organs reachable. UnitStats carries the BUDGET, so the same rule still applies --
            // including the 99% bypass, which a bare `>= cost` here would have dropped. Routed
            // through the shared static rather than re-written, so the two cannot drift.
            return PFE.Systems.RPG.CharacterStats.CanAffordMagic(
                _unitStats.Mana.Value, _unitStats.MaxMana.Value, cost);
        }

        /// <summary>
        /// The AABB the oracle's <c>loc.collisionUnit(x, y, stayX, stayY)</c> tests at the destination
        /// (<c>Location.as:2342-2366</c>): half-width <c>stayX / 2</c> and full height <c>stayY</c>,
        /// standing ON the given point.
        ///
        /// <para><b>The height is not doubled.</b> <c>CanTeleportTo</c> used to build its rect as
        /// <c>(x - hw, y, 2hw, 2hh)</c>, i.e. twice the body height, so any solid within two body
        /// heights above the feet refused the teleport — which indoors is the ceiling, the whole point.
        /// Combined with the mis-mirrored y snap (see <see cref="PlayerTeleportTargetMath"/>) that made
        /// every indoor teleport fail while outdoor ones still worked.</para>
        /// </summary>
        private void ResolveTeleportProbe(out float halfWidth, out float halfHeight)
        {
            halfWidth = 15f;
            halfHeight = 25f;

            if (_motor is TilePhysicsController tilePhysics)
            {
                halfWidth = tilePhysics.CollisionWidth * 0.5f;
                halfHeight = tilePhysics.CollisionHeight;
            }
        }

        /// <summary>
        /// <c>gg.checkPort()</c> (<c>UnitPlayer.as:1690-1706</c>) as the marker needs it: mana, and the
        /// destination clear of solid geometry. The oracle's third term, <c>tile.visi &gt;= 0.8</c>, has
        /// no counterpart in this port — there is no per-tile visibility value to read — and the sky
        /// branch (<c>loc.sky</c>) exists only to skip it, so both are absent rather than faked.
        /// </summary>
        private bool IsTeleportDestinationAllowed(PlayerTeleportTargetMath.Target target)
        {
            if (!HasManaForTeleport())
            {
                return false;
            }

            ResolveTeleportProbe(out float hw, out float hh);
            return _motor.CanTeleportTo(target.FeetPixelX, target.FeetPixelY, hw, hh);
        }

        /// <summary>
        /// Draw or hide the destination square for the current charge — the port of
        /// <c>GUI.step</c>'s <c>if(gg.t_port &gt; 15) showPortCel();</c> (<c>GUI.as:1977</c>) and
        /// <c>showPortCel</c> itself (<c>:1531-1552</c>).
        /// </summary>
        private void UpdateTeleportMarker()
        {
            float chargeTime = _abilities != null ? _abilities.TeleportChargeTimeSeconds : 0f;
            if (!PlayerTeleportTargetMath.ShouldShowMarker(_teleportChargeTimer, chargeTime))
            {
                HideTeleportMarker();
                return;
            }

            if (!_teleportMarkerResolved)
            {
                _teleportMarkerResolved = true;
                _teleportMarker = TeleportDestinationView.Attach(gameObject);
            }

            if (_teleportMarker == null)
            {
                return;
            }

            PlayerTeleportTargetMath.Target target =
                PlayerTeleportTargetMath.Resolve(_cursorWorldPixels, WorldConstants.TILE_SIZE);

            bool allowed = IsTeleportDestinationAllowed(target);
            bool complete = _teleportChargeTimer >= chargeTime;
            int frame = PlayerTeleportTargetMath.ResolveMarkerFrame(allowed, complete);

            _teleportMarker.Show(frame, target.CellRectPixels(WorldConstants.TILE_SIZE));
        }

        private void HideTeleportMarker()
        {
            if (_teleportMarker != null)
            {
                _teleportMarker.Hide();
            }
        }

        // ──────────────────────────────────────
        //  State resolution
        // ──────────────────────────────────────

        private PlayerLocomotionState ResolveLocomotionState(MovementMotorState state)
        {
            if (IsTeleporting)
            {
                return PlayerLocomotionState.Teleporting;
            }

            if (IsDashing)
            {
                return PlayerLocomotionState.Dash;
            }

            if (state.IsOnLadder)
            {
                return PlayerLocomotionState.Ladder;
            }

            if (state.IsInWater)
            {
                return PlayerLocomotionState.Swim;
            }

            if (_isLevitating)
            {
                return PlayerLocomotionState.Levitate;
            }

            if (Crouching(state))
            {
                return PlayerLocomotionState.Crouched;
            }

            if (!state.IsGrounded)
            {
                return state.Velocity.y > 0.05f
                    ? PlayerLocomotionState.JumpRise
                    : PlayerLocomotionState.Fall;
            }

            return PlayerLocomotionState.Grounded;
        }

        private bool ResolveRunningState(MovementMotorState state)
        {
            bool forced = RunForced;
            if (!(_runHeld || forced))
            {
                return false;
            }

            if (Crouching(state) || !state.IsGrounded || state.IsOnLadder || state.IsInWater)
            {
                return false;
            }

            // The movement requirement is the port's, not the oracle's: AS3's `isRun` has no such term.
            // It exists because `IsRunning` drives the locomotion animation here. A forced run skips it
            // on purpose — AS3 refuses the sit/stay transition while `runForever > 0` (`:2839`), so a
            // panicking player is in the run state even standing still. Dropping the requirement for
            // the key path instead would make an idle player animate as running.
            return forced || Mathf.Abs(_moveInput.x) > 0.1f;
        }

        private float ResolveNormalizedMoveSpeed(MovementMotorState state)
        {
            if (state.IsOnLadder || state.IsInWater) return 0f;

            float walkSpeed = _definition != null ? _definition.WalkSpeed : 4f;
            if (walkSpeed <= 0f) return 0f;

            float horizontalSpeed = Mathf.Abs(state.Velocity.x);
            return horizontalSpeed / walkSpeed;
        }
    }
}
