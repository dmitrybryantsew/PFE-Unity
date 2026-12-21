using UnityEngine;
using PFE.Core;
using PFE.Sim.State;
using PFE.Sim.Units;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Entities.Units;

namespace PFE.Systems.Physics
{
    /// <summary>
    /// Tile-based physics controller for player/unit movement.
    /// Replaces Unity Rigidbody2D collision with direct tile grid queries.
    ///
    /// This solves the core problem: your rooms use TileData[,] arrays for collision,
    /// but your UnitController uses Rigidbody2D + Unity colliders.
    /// This component reads tiles directly from RoomInstance, matching AS3 behavior.
    ///
    /// From AS3 Unit.as:
    ///   - run() applies velocity + gravity each frame
    ///   - collisionTile() checks against tile grid
    ///   - stay flag = grounded
    ///   - dx/dy = velocity
    ///   - brake = friction
    ///   - grav = gravity multiplier
    ///
    /// Usage: Add this component to your Player GameObject.
    ///        Call SetRoom() when entering a new room.
    ///        This replaces Rigidbody2D physics entirely.
    /// </summary>
    /// <summary>
    /// P0-1: exactly one motor per GameObject. Two instances both write
    /// <c>transform.position</c> every tick while only the first receives input,
    /// which desyncs dx/dy, currentRoom and the rendered position.
    /// See docs/Roadmap/01_P0_CRITICAL_DEFECT_FIXES.md (Defect 1).
    /// </summary>
    [DefaultExecutionOrder(-150)]
    [DisallowMultipleComponent]
    public class TilePhysicsController : MonoBehaviour, IMovementMotor, PFE.Core.ISimTickable
    {
        /// <summary>
        /// P1: runs after input is gathered and before everything downstream, so entities move
        /// against a settled room and triggers/damage see final positions.
        ///
        /// <para><b>Two slots, because there are two kinds of owner.</b> The player's motor keeps
        /// <see cref="PFE.Core.SimTickOrder.PlayerMotor"/> (the player moves first). A motor driving a
        /// <i>spawned unit</i> reports <see cref="PFE.Core.SimTickOrder.UnitMotor"/> instead, so
        /// "player, then units" is structural rather than a tie-break on registration order. See
        /// <see cref="MarkUnitOwned"/>.</para>
        /// </summary>
        public int TickOrder => unitOwned
            ? PFE.Core.SimTickOrder.UnitMotor
            : PFE.Core.SimTickOrder.PlayerMotor;

        /// <summary>
        /// Declares this motor the owner of a <b>spawned unit's</b> step rather than the player's, which
        /// moves it from <see cref="PFE.Core.SimTickOrder.PlayerMotor"/> to
        /// <see cref="PFE.Core.SimTickOrder.UnitMotor"/>.
        ///
        /// <para><b>Set by <c>RoomUnitSpawner</c>, which is the layer that knows it is building an NPC.</b>
        /// Safe to call at any point before the first tick: <see cref="PFE.Core.SimLoop"/> resolves the
        /// order lazily (<c>EnsureOrder</c>), so a value set after <c>AddComponent</c> but before
        /// <c>AttachSimulation</c> is honoured. A motor that is never marked keeps the player's slot,
        /// which is what every existing motor does.</para>
        /// </summary>
        public void MarkUnitOwned()
        {
            unitOwned = true;
        }

        /// <summary>
        /// Whether this motor may change rooms when it reaches a room boundary.
        ///
        /// <para><b>Player-only, matching AS3.</b> <c>Unit.outLoc</c> (<c>Unit.as:1882</c>) — the base
        /// every regular unit inherits — <b>returns <c>false</c></b> and never calls
        /// <c>land.gotoLoc</c>, so a unit that walks off the edge is <i>clamped</i> by the caller's
        /// <c>X = scX / 2</c> branch. Only <c>UnitPlayer.outLoc</c> (<c>UnitPlayer.as:540</c>) overrides
        /// it and transitions. <see cref="MarkUnitOwned"/> is the port's "this is an NPC, not the
        /// player" marker, so a unit-owned motor clamps instead of dragging a room swap along with it.</para>
        ///
        /// <para><b>Why this is a property rather than an inline test.</b> The bug it fixes was silent
        /// and severe: a regular unit crossing the edge handed its own GameObject to
        /// <c>RoomTransitionManager</c>, which re-rendered the room, flipped <c>landMap.currentRoom</c>,
        /// snapped the camera and moved the unit — while the player was left standing in the old room's
        /// coordinates (reported as "map graphics fully disappear while I am in the middle of the room").
        /// Naming the rule makes it assertable in both directions, the same way <see cref="TickOrder"/>
        /// is. See <c>.workbuddy-ai/memory/2026-10-11.md</c>.</para>
        /// </summary>
        public bool MayChangeRoomAtBoundary => !unitOwned;

        /// <summary>
        /// One authoritative simulation step. Identical work to the legacy FixedUpdate body; only the
        /// <i>driver</i> and the per-step scaling change. See <see cref="SimDriven"/>.
        /// </summary>
        public void SimTick(int tickIndex)
        {
            // One unit's motor, one sim tick. `calls / calls(sim.tick)` is the number of MOTOR-DRIVEN
            // units in the world, and `total / calls` is what one unit costs per tick. Multiply by
            // SimClock.MaxCatchupTicks (5) and you have the per-frame motor budget — which is the
            // first number to compare against the 364 ms frame.
            using (PFE.Core.Profiling.PfeProfiler.Region("motor.tick",
                "physics: one unit's motor for one sim tick. calls/calls(sim.tick) == motor-driven unit count."))
            {
                StepMotor();
            }
        }

        /// <summary>
        /// Hands this motor to the fixed-step simulation. After this the motor is driven by
        /// <see cref="PFE.Core.SimLoop"/> at the configured tick rate and
        /// <see cref="FixedUpdate"/> stands down.
        ///
        /// <para>Called by MapBridge, which already resolves the player's motor in order to connect
        /// it to the room. <b>Not</b> called means the legacy FixedUpdate path, which is the default,
        /// so this is a one-flag A/B rather than a silent behaviour change.</para>
        /// </summary>
        public void AttachSimulation(PFE.Core.SimClock clock, PFE.Core.SimLoop loop)
        {
            if (clock == null || loop == null)
            {
                Debug.LogWarning(
                    "[PFE] AttachSimulation called with a null clock or loop; staying on the " +
                    "legacy FixedUpdate path.", this);
                return;
            }

            simClock = clock;
            simLoop = loop;
            simAttached = true;
            RegisterSimDrive();
        }

        /// <summary>
        /// Registers this motor with the batch motor lane when the loop carries one (thread J,
        /// Phase 2) <b>and the motor is unit-owned</b>, else directly with the loop — the fixture
        /// fallback documented on <see cref="PFE.Core.SimLoop.UnitDrives"/>. The player-owned motor
        /// always registers directly: it ticks at <see cref="PFE.Core.SimTickOrder.PlayerMotor"/> and
        /// there is exactly one of it, so a lane would buy nothing and would pin its order.
        /// </summary>
        private void RegisterSimDrive()
        {
            MotorWorld store = MotorStore;
            if (store != null)
            {
                EnsureMotorSlot(store);
            }

            UnitDriveLanes drives = simLoop.UnitDrives;
            if (drives != null && unitOwned)
            {
                drives.Motors.Register(this);
            }
            else
            {
                simLoop.Register(this);
            }
        }

        /// <summary>The unregister half of <see cref="RegisterSimDrive"/> — same lane-or-loop choice,
        /// so a motor that joined the lane leaves through the lane. Also the slot release: the
        /// motor record outlives no motor.</summary>
        private void UnregisterSimDrive()
        {
            ReleaseMotorSlot();
            UnitDriveLanes drives = simLoop.UnitDrives;
            if (drives != null && unitOwned)
            {
                drives.Motors.Unregister(this);
            }
            else
            {
                simLoop.Unregister(this);
            }
        }

        /// <summary>
        /// True when a client's mirror owns this motor's unit: the host's record says where the body
        /// is and which way it faces, so this motor must not integrate a second copy of either.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the unit's own mirror flag was not enough.</b> <c>UnitController</c> already
        /// stands its step down for a mirror — <c>FixedUpdate</c> and <c>SimTick</c> both return
        /// early — but both of those return <i>before</i> the flag is even read when the unit has a
        /// motor, because a motored unit is owned by the motor and not by the unit's step. So the
        /// mirror flag reached the unit, the unit deferred to the motor, and the motor knew nothing
        /// about it. The motor is a THIRD driver, beside the unit's step and the brain's AI, and it
        /// was the only one still running on a client.</para>
        ///
        /// <para><b>What it costs when it runs.</b> Step 8 writes
        /// <c>scale.x = Mathf.Abs(scale.x) * facingDirection</c> on every step with no gate at all,
        /// so it rewrites the facing that <c>ApplyMirroredState</c> just set from the snapshot. The
        /// host says left, the motor says right, the next snapshot says left: the sprite flips twice
        /// per snapshot interval and the reported symptom is "client NPCs flicker left and right
        /// repeatedly". It also calls <c>SyncUnityPosition</c>, which writes the position the mirror
        /// just wrote.</para>
        ///
        /// <para><b>Why unregister as well as gate.</b> Exactly the shape <c>EnemyBrain</c> uses:
        /// leaving the drive lane is the one seam every driver must pass through to be called at
        /// all, and the check inside <see cref="StepMotor"/> is the second line of defence that
        /// survives a re-enable. <c>OnEnable</c> re-registers across a pooling or room-streaming
        /// cycle, so without that second check a mirrored unit that was hidden and shown again would
        /// quietly come back to life — the same hole, one hide/show later.</para>
        /// </remarks>
        [PFE.Core.LocalOnly(Note = "A client-side execution mode; never replicated")]
        private bool replicatedMirror;

        /// <summary>Whether a client mirror owns this motor. See <see cref="SetReplicatedMirror"/>.</summary>
        public bool IsReplicatedMirror => replicatedMirror;

        /// <summary>
        /// Stop (or resume) being the authority for this unit's movement and facing. Idempotent and
        /// symmetric, so the transition can be made from either side any number of times.
        /// </summary>
        public void SetReplicatedMirror(bool mirrored)
        {
            if (replicatedMirror == mirrored) return;
            replicatedMirror = mirrored;

            if (!simAttached || simLoop == null) return;
            if (mirrored) UnregisterSimDrive();
            else RegisterSimDrive();
        }

        private void OnEnable()
        {
            // Re-register across a disable/enable cycle (pooling, room streaming) so the motor does
            // not silently stop ticking. Register is idempotent. A MIRRORED motor is the exception:
            // re-registering it would undo SetReplicatedMirror on the next hide/show round trip, and
            // room streaming hides units routinely.
            if (simAttached && simLoop != null && !replicatedMirror)
            {
                RegisterSimDrive();
            }
        }

        private void OnDestroy()
        {
            if (simAttached && simLoop != null)
            {
                UnregisterSimDrive();
            }
        }

        [Header("Unit Dimensions (pixels, matching AS3)")]
        [Tooltip("Width of collision box in pixels (scX in AS3)")]
        [LocalOnly(Note = "Content constant (§10 body dims); never replicated per tick")]
        [SerializeField] internal float collisionWidth = 30f;

        [Tooltip("Height of collision box in pixels (scY in AS3)")]
        [LocalOnly(Note = "Content constant (§10 body dims); never replicated per tick")]
        [SerializeField] internal float collisionHeight = 50f;

        [Tooltip("Crouched collision height in pixels. If <= 0, it is derived from UnitDefinition.sitHeight or a standing-height multiplier.")]
        [LocalOnly(Note = "Content constant (§10 body dims); never replicated per tick")]
        [SerializeField] internal float crouchedCollisionHeight = 0f;

        [Tooltip("Offset from this transform to the collider feet position, in pixels. Negative Y moves the collider down.")]
        [LocalOnly(Note = "Content constant; prefab wiring, never replicated")]
        [SerializeField] internal Vector2 colliderOffsetPixels = Vector2.zero;

        [Header("Movement (matching AS3 Unit properties)")]
        [Tooltip("Horizontal acceleration (accel in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float acceleration = 2.0f;

        /// <summary>
        /// The runtime multiplier on <see cref="acceleration"/> — AS3 <c>pers.accelMult</c>
        /// (<c>UnitPlayer.as:2456</c>), published through
        /// <see cref="IMovementMotor.SetAccelerationMultiplier"/>. 1 unless a carry-weight tier or a
        /// stat row moves it, so the serialized rate stays the content constant.
        /// </summary>
        [LocalOnly(Note = "Derived stat, republished every step; never replicated")]
        internal float accelerationMultiplier = 1f;

        [Tooltip("Maximum horizontal speed (pixels/frame, maxdx in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float maxSpeedX = 8f;

        [Tooltip("Maximum vertical speed (pixels/frame, maxdy in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float maxSpeedY = 20f;

        // Jump force is deliberately NOT owned by this motor. The live constant is
        // PlayerLocomotionController.baseJumpForce (sourced from UnitDefinition.jumpForce,
        // AS3 jumpdy) and is handed to the motor through IMovementMotor.Jump().
        // A [SerializeField] float jumpForce = 10f lived here; it was never read anywhere
        // (only assigned), which raised CS0414. Removed rather than wired up, because wiring
        // it up would silently change jump height. If the motor should own jumpdy instead,
        // that is a design decision for the physics rewrite, not a warning cleanup.

        [Tooltip("Ground friction (brake in AS3, 0-1)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float groundFriction = 0.7f;

        [Tooltip("Air friction")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float airFriction = 0.95f;

        [Tooltip("Gravity multiplier (grav in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float gravityMult = 1.0f;

        [Header("Physics Constants")]
        [Tooltip("Global gravity (World.ddy in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float globalGravity = 1.0f;

        [Tooltip("Platform pass-through threshold (porog in AS3)")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float platformThreshold = TileQueryConstants.PorogGrounded;

        [Tooltip("Maximum distance a single collision sub-step is allowed to move before movement is subdivided.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float maxSubStepDistance = 9f;

        [Tooltip("Maximum vertical step-up height in pixels when grounded and walking into a low obstacle.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float stepUpThreshold = 10f;

        [Tooltip("Step-up height while grounded and holding a walk key — AS3 UnitPlayer porog = 20, i.e. half a tile. " +
                 "The player's standing value is 0, so a stationary player is stopped by any ledge at all.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float stepUpThresholdWalking = TileQueryConstants.PlayerPorogWalk;

        [Tooltip("Step-up height while grounded and not walking — AS3 UnitPlayer porog = 0.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float stepUpThresholdIdle = TileQueryConstants.PlayerPorogGrounded;

        [Tooltip("Reduced step-up threshold while airborne or rising.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float stepUpThresholdWhileAirborne = 4f;

        [Tooltip("How long platform collisions stay disabled after a drop-through request.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float platformDropDurationSeconds = 0.18f;

        [Header("Ladder Movement")]
        [Tooltip("Vertical climb speed in pixels/frame while attached to a ladder.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float ladderClimbSpeed = 5f;

        [Tooltip("Horizontal half-width in pixels used for ladder-specific collision probes.")]
        [LocalOnly(Note = "Content constant; never replicated")]
        [SerializeField] internal float ladderProbeHalfWidth = 6f;

        /// <summary>
        /// AS3's <c>checkStairs()</c> probe offset: <c>Y - 1</c> in the oracle's Y-down space, i.e.
        /// <b>one pixel above the feet</b>. Not a tuning knob — it is the literal argument in
        /// <c>UnitPlayer.as:2933</c>, and the cell it lands in is the only cell the climb-up test
        /// reads. See <see cref="TryGetLadderContactForCurrentIntent"/>.
        /// </summary>
        private const float LadderProbeAboveFeetPixels = 1f;

        /// <summary>
        /// AS3's <c>checkStairs(2)</c> probe offset: <c>Y + 2</c>, i.e. <b>two pixels below the
        /// feet</b> (<c>UnitPlayer.as:2841,2866</c>). Two pixels rather than one so that a unit
        /// standing exactly on a cell boundary still probes the cell it is about to descend into.
        /// </summary>
        private const float LadderProbeBelowFeetPixels = 2f;

        /// <summary>
        /// AS3's sideways descend probe: <c>checkStairs(2, ±20 * storona)</c>
        /// (<c>UnitPlayer.as:2847,2853</c>) — <b>20 pixels to one side</b> of the body centre, then two
        /// pixels below the feet.
        ///
        /// <para><b>Why 20 and not "the neighbouring tile".</b> The oracle computes
        /// <c>Math.floor((X + param2) / Tile.tileX)</c>, so the offset is measured from the body centre
        /// and only lands in the adjacent cell when the centre is on that half of the cell. Writing
        /// "probe the adjacent tile" instead would let a unit standing dead-centre reach a staircase it
        /// could not reach in the original.</para>
        ///
        /// <para><b>This is the only way to start a descent from a one-way ledge.</b> See
        /// <see cref="UpdateLadderState"/> — the own-column probe reads the ledge the unit is standing
        /// on, which is a wall or a shelf, never a staircase.</para>
        /// </summary>
        private const float LadderSideProbePixels = 20f;

        /// <summary>
        /// Phase 1.5 (F-02), Phase 2 (thread J): <b>the live truth of this motor's tick state.</b>
        ///
        /// <para>The 22 members below are forwarding properties onto the motor record —
        /// <c>StepMotor()</c> and the entire movement / tile-collision / water / ladder / dash /
        /// boundary / prop-sweep arithmetic still reads and writes exactly the same names — no
        /// expression was rewritten. Phase 1.5 made the record a pure <c>PFE.Sim.State</c> value
        /// type rather than 22 private MonoBehaviour fields; Phase 2 moved the record's storage
        /// into <see cref="PFE.Sim.Units.MotorWorld"/> (thread J's store), so this class is a
        /// projector twice over: <see cref="SyncUnityPosition"/> applies <c>Px/Py</c> to the
        /// Transform, and <see cref="MotorState"/> exposes the record to a snapshot or a host
        /// correction.</para>
        ///
        /// <para><b>Where the bytes sit.</b> The record lives in the store slot
        /// <see cref="_motorHandle"/> names when the loop carries a store, and in the
        /// <see cref="_localMotor"/> fallback otherwise — every offline fixture's situation. Both
        /// paths start at <see cref="SimMotorState.Default"/> (the old <c>facingDirection = 1</c>
        /// and <c>gravityScale = 1f</c> initializers, now the record's own factory), so the two
        /// storages are indistinguishable through the property surface. The record is deliberately
        /// not <c>[SerializeField]</c>: Unity's serializer cannot represent its
        /// <c>ulong EntityHash</c>, and every shipped prefab held the default values for the ten
        /// former <c>[SerializeField]</c> state fields anyway, so dropping their serialization
        /// changes no authored data.</para>
        /// </summary>
        [LocalOnly(Note = "MotorWorld slot handle; names host-local sim storage, never replicated")]
        private MotorHandle _motorHandle;

        /// <summary>
        /// The fallback copy of the motor record for a motor whose loop carries no
        /// <see cref="PFE.Sim.Units.MotorWorld"/> — every offline fixture's situation. Initialised
        /// to the same <see cref="SimMotorState.Default"/> a fresh world slot starts at, so the two
        /// storage paths are indistinguishable through the property surface.
        /// </summary>
        [LocalOnly(Note = "Fixture fallback store for the motor domain; see PFE.Core.SimLoop.MotorWorld")]
        private SimMotorState _localMotor = SimMotorState.Default;

        /// <summary>
        /// The read/write view of this motor's record — the store slot when one is injected, the
        /// local fallback otherwise. <b>Borrowed, not stored:</b> callers hold the ref for one
        /// mutation block and re-acquire it on the next access, so nothing can hold a ref past a
        /// release.
        /// </summary>
        private ref SimMotorState MotorData
        {
            get
            {
                MotorWorld store = MotorStore;
                if (store == null)
                {
                    return ref _localMotor;
                }

                EnsureMotorSlot(store);
                return ref store.Access(_motorHandle);
            }
        }

        /// <summary>The store this motor's slot lives in — the same seam the drive lanes travel on,
        /// so a motor and its state are always in the same place. Named <c>MotorStore</c> rather
        /// than <c>MotorWorld</c> because the latter is now the type.</summary>
        private MotorWorld MotorStore => simLoop != null ? simLoop.MotorWorld : null;

        /// <summary>Idempotent acquire of the motor slot. Called from drive registration so the
        /// slot exists before the first tick, and defensively from the data accessor so a motor
        /// that reached the store without going through registration still lands in a slot.</summary>
        /// <remarks>
        /// <b>The slot is seeded from the fallback copy, not left at zero.</b> Everything written
        /// before the simulation attaches goes into <c>_localMotor</c>, because <see cref="MotorStore"/>
        /// is null until <c>AttachSimulation</c> sets <c>simLoop</c>. <c>MapBridge.SpawnPlayer</c> is
        /// exactly that order — <c>SetPixelPosition(spawn)</c> and then <c>AttachSimulation</c> — so an
        /// empty slot discarded the spawn and the player started at (0,0): the room's bottom-left
        /// corner, inside the wall. Measured 2026-12-06: the transform never left (0.0000, 0.0000)
        /// for a 2700-frame run while the injected input read 1.000, and the recorded frame showed the
        /// player embedded in the corner geometry.
        /// </remarks>
        private void EnsureMotorSlot(MotorWorld store)
        {
            if (!_motorHandle.IsValid)
            {
                _motorHandle = store.Acquire();

                // Copy after the acquire: Acquire hands back a cleared record, and the position it
                // must start from is whatever the motor was last told before the loop existed.
                ref SimMotorState seeded = ref store.Access(_motorHandle);
                seeded = _localMotor;
            }
        }

        /// <summary>The release half of <see cref="EnsureMotorSlot"/> — called from drive
        /// unregistration. A motor whose loop is already gone never had a slot in the only world
        /// that matters, and the fallback copy needs no cleanup.</summary>
        private void ReleaseMotorSlot()
        {
            MotorWorld store = MotorStore;
            if (store != null && _motorHandle.IsValid)
            {
                store.Release(ref _motorHandle);
            }
        }

        /// <summary>The live Sim record. Read-only projection of the truth; a host correction writes
        /// through <see cref="ApplyMotorState"/>.</summary>
        public SimMotorState MotorState => MotorData;

        /// <summary>Replace the live record (host correction / snapshot restore) and re-project it.</summary>
        public void ApplyMotorState(in SimMotorState state)
        {
            HostWriteGuard.CheckRestore();
            ref SimMotorState motor = ref MotorData;
            motor = state;
            SyncUnityPosition();
        }

        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isGrounded { get => MotorData.IsGrounded; set => MotorData.IsGrounded = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isOnPlatform { get => MotorData.IsOnPlatform; set => MotorData.IsOnPlatform = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isInWater { get => MotorData.IsInWater; set => MotorData.IsInWater = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isFullySubmerged { get => MotorData.IsFullySubmerged; set => MotorData.IsFullySubmerged = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isOnLadder { get => MotorData.IsOnLadder; set => MotorData.IsOnLadder = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool isCrouching { get => MotorData.IsCrouching; set => MotorData.IsCrouching = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool hitCeiling { get => MotorData.HitCeiling; set => MotorData.HitCeiling = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool wallLeft { get => MotorData.WallLeft; set => MotorData.WallLeft = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private bool wallRight { get => MotorData.WallRight; set => MotorData.WallRight = value; }
        [ClientPredicted(Note = "Live motor state; own entity predicted, host-corrected (F-02)")]
        private int facingDirection { get => MotorData.FacingDirection; set => MotorData.FacingDirection = value; }

        // Velocity in pixel space (matching AS3 dx/dy)
        [ClientPredicted(Note = "Live motor velocity; own entity predicted, host-corrected (F-02)")]
        private float dx { get => MotorData.Vx; set => MotorData.Vx = value; }
        [ClientPredicted(Note = "Live motor velocity; own entity predicted, host-corrected (F-02)")]
        private float dy { get => MotorData.Vy; set => MotorData.Vy = value; }

        // Vertical impulse waiting for the next step, in pixels per canonical 30 Hz frame.
        [ClientPredicted(Note = "Tick-relevant pending impulse; part of SimMotorState (F-02)")]
        private float pendingVerticalImpulse { get => MotorData.PendingVerticalImpulse; set => MotorData.PendingVerticalImpulse = value; }

        /// <summary>
        /// This unit's velocity in AS3's own units — <b>pixels per 30 Hz frame</b>, i.e. exactly
        /// <c>dx</c>/<c>dy</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The seam exists because the velocity does not live in the same place for both
        /// kinds of unit.</b> A unit with a motor keeps its velocity here, in px/frame; a unit without
        /// one keeps it in <c>UnitController._velocity</c>, in Unity units per second. Anything that
        /// has to do AS3 arithmetic on a unit's velocity — the prop-impact exchange is the first —
        /// would otherwise have to know which, and getting it wrong is a silent 0.3× or 3.33× rather
        /// than a compile error. <c>UnitController.As3VelocityPixelsPerFrame</c> is the one place that
        /// choice is made.</para>
        ///
        /// <para>Read and written rather than exposed as two methods so a caller that swaps the
        /// velocity can read the old one and write the new one without a second accessor.</para>
        /// </remarks>
        public Vector2 VelocityPixelsPerFrame
        {
            get => new Vector2(dx, dy);
            set
            {
                dx = value.x;
                dy = value.y;
            }
        }

        // Collider feet position in world pixel space.
        [ClientPredicted(Note = "Live motor position; own entity predicted, host-corrected (F-02)")]
        private float posX { get => MotorData.Px; set => MotorData.Px = value; }
        [ClientPredicted(Note = "Live motor position; own entity predicted, host-corrected (F-02)")]
        private float posY { get => MotorData.Py; set => MotorData.Py = value; }

        // Room reference
        [LocalOnly(Note = "Wiring reference; a Unity-side object, never replicated")]
        private RoomInstance currentRoom;
        [LocalOnly(Note = "Wiring reference; derived from currentRoom, never replicated")]
        private ITileQueryService tileQueryService;

        // Room's world pixel position (for converting between world and room-local coordinates)
        [LocalOnly(Note = "Derived from currentRoom placement; recomputed on SetRoom, never replicated")]
        private float roomWorldPixelX;
        [LocalOnly(Note = "Derived from currentRoom placement; recomputed on SetRoom, never replicated")]
        private float roomWorldPixelY;

        // ── Prop support (AS3 Unit.checkShelf / stayOsn / osndx / osndy) ─────────────────────────
        //
        // The player's motor resolves its own step, so it asks the event form of the shelf question
        // ("does this step cross a prop's top edge") rather than the state form UnitController uses.
        // See RoomObjectPhysicsLayer.TryFindPropCrossedThisStep for why the two cannot be the same
        // test.

        /// <summary>
        /// How far the support under the feet moved last tick, in room-local pixels — AS3
        /// <c>osndx</c>/<c>osndy</c> (<c>Unit.as:248</c>, <c>:250</c>), read from the support's
        /// <c>cdx</c>/<c>cdy</c> (<c>:2022-2023</c>). Zero when there is no support, or when it moved
        /// further than <see cref="UnitCheckShelfMath.SupportFollowMaxDeltaPixels"/> in one tick.
        ///
        /// <para><b>Only the displacement is kept, not the prop.</b> AS3 also stores the support itself
        /// (<c>stayOsn</c>) and clears it every step, but nothing in this port reads it: the carry comes
        /// from this vector, and the landing push is applied at the moment of landing. A field written
        /// and never read is a decoy, and this port already has four.</para>
        /// </summary>
        [ClientPredicted(Note = "Tick-relevant support carry (AS3 osndx/osndy); part of SimMotorState (F-02)")]
        private Vector2 supportCarryPixels
        {
            get => new Vector2(MotorData.SupportCarryX, MotorData.SupportCarryY);
            set { MotorData.SupportCarryX = value.x; MotorData.SupportCarryY = value.y; }
        }

        /// <summary>
        /// The <see cref="UnitController"/> on the same object, resolved on first use. The motor is a
        /// separate component and <c>Awake</c> ordering between the two is not guaranteed, so this is
        /// lazy rather than cached in <c>Awake</c>. Used for the unit's AS3-scale mass in the landing
        /// momentum split (<c>Unit.as:2736</c>), and by <c>ResolveCrouchedCollisionHeight</c>.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; lazily resolved component, never replicated")]
        private UnitController unitController;
        [LocalOnly(Note = "Derived cache; guards lazy resolution, never replicated")]
        private bool resolvedUnitController;

        private UnitController Unit
        {
            get
            {
                if (!resolvedUnitController)
                {
                    unitController = GetComponent<UnitController>();
                    resolvedUnitController = true;
                }

                return unitController;
            }
        }

        /// <summary>
        /// Whether the unit this motor drives is pinned — AS3 <c>Unit.fixed</c>, read through
        /// <c>UnitController.IsFixed</c>.
        ///
        /// <para><b>Read through the unit rather than the definition, because for the training dummy
        /// it is a property of the <i>placement</i>.</b> <c>TrainingDummyController.IsFixed</c> ORs its
        /// own <c>fix</c> attribute on top of the definition field, and the Camp's five dummies share
        /// one <c>&lt;unit id='training'&gt;</c> row — three pinned, two free. A definition-level read
        /// could only pin all five or none.</para>
        ///
        /// <para>False for a motor with no <see cref="UnitController"/> on the object, which is the
        /// player-prefab-less test case; a motor with nothing to move is not a pinned unit.</para>
        /// </summary>
        private bool IsFixed => Unit != null && Unit.IsFixed;

        // Legacy input state
        [ClientPredicted(Note = "Per-tick intent cache fed from PlayerCommand; predicted (F-03)")]
        private float inputX;
        [ClientPredicted(Note = "Per-tick intent cache fed from PlayerCommand; predicted (F-03)")] // For falling through platforms
        private bool inputDown;

        // Motor command state
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private float desiredHorizontalSpeed;
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private float desiredVerticalSpeed;
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private bool hasDesiredVerticalSpeed;
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private float ladderInputY;
        [ClientPredicted(Note = "Tick-relevant gravity scale; part of SimMotorState (F-02)")]
        private float gravityScale { get => MotorData.GravityScale; set => MotorData.GravityScale = value; }
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private bool wantsToCrouch;
        [ClientPredicted(Note = "Per-tick intent fed from PlayerCommand; predicted (F-03)")]
        private bool wantsToUseLadder;

        /// <summary>
        /// AS3 <c>ctr.keyBeUp</c>, published by the player brain. Read only by the mantle
        /// (<c>TrySqueezeUp</c>); it is a level and not an edge, because the oracle's
        /// <c>isUp</c> is re-assigned every frame (<c>UnitPlayer.as:2944</c>).
        /// </summary>
        [ClientPredicted(Note = "Per-tick intent level (AS3 keyBeUp); predicted (F-03)")]
        private bool upHeld;
        [ClientPredicted(Note = "Tick-relevant ladder latch; part of SimMotorState (F-02)")]
        private int activeLadderDirection { get => MotorData.ActiveLadderDirection; set => MotorData.ActiveLadderDirection = value; }
        [ClientPredicted(Note = "Tick-relevant ladder latch; part of SimMotorState (F-02)")]
        private float activeLadderSnapX { get => MotorData.ActiveLadderSnapX; set => MotorData.ActiveLadderSnapX = value; }
        [ClientPredicted(Note = "Tick-relevant dash timer; part of SimMotorState (F-02)")]
        private float dashTimer { get => MotorData.DashTimer; set => MotorData.DashTimer = value; }
        [ClientPredicted(Note = "Tick-relevant platform-drop timer; part of SimMotorState (F-02)")]
        private float platformDropTimer { get => MotorData.PlatformDropTimer; set => MotorData.PlatformDropTimer = value; }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) as a <b>level</b> the owning brain holds — the
        /// motor-side twin of <c>UnitController._dropThroughPlatforms</c>.
        ///
        /// <para><b>Why a second field rather than reusing <see cref="platformDropTimer"/>.</b> That timer
        /// is a <i>pulse</i> for a momentary input: the player's down double-tap is set for one frame, so
        /// the motor has to keep the platform disabled long enough for the unit to actually leave it
        /// (<c>platformDropDurationSeconds</c>). The zombie's condition is <i>sustained</i> — it is true
        /// for as long as the target stays below — and re-arming a 0.18 s timer every tick would work by
        /// accident while making the flag's lifetime a tuning value. The oracle's <c>throu</c> is a level,
        /// so the enemy path gets a level.</para>
        /// </summary>
        [ClientPredicted(Note = "Per-tick intent level (AS3 throu); predicted (F-03)")]
        private bool dropThroughPlatforms;

        [ClientPredicted(Note = "Tick-relevant dash velocity; part of SimMotorState (F-02)")]
        private Vector2 dashVelocity
        {
            get => new Vector2(MotorData.DashVelocityX, MotorData.DashVelocityY);
            set { MotorData.DashVelocityX = value.x; MotorData.DashVelocityY = value.y; }
        }
        [LocalOnly(Note = "Derived content constant; cached from collisionHeight, never replicated")]
        private float standingCollisionHeight;
        [LocalOnly(Note = "Derived content constant; resolved from definition, never replicated")]
        private float resolvedCrouchedCollisionHeight;

        // ── Simulation driving (P1) ──────────────────────────────────────────
        // The motor is driven either by SimLoop at the configured tick rate ("sim-driven"), or by
        // Unity's FixedUpdate ("legacy"). Legacy stays the default so the migration can be A/B'd on
        // one flag — see PfeDebugSettings.SimTickMotor. With the flag off, every expression below
        // evaluates to exactly what it did before, so the legacy path is unchanged by construction.
        [LocalOnly(Note = "Wiring reference; injected via AttachSimulation, never replicated")]
        private PFE.Core.SimClock simClock;
        [LocalOnly(Note = "Wiring reference; injected via AttachSimulation, never replicated")]
        private PFE.Core.SimLoop simLoop;
        [LocalOnly(Note = "Derived cache; whether AttachSimulation ran, never replicated")]
        private bool simAttached;

        /// <summary>
        /// True when this motor owns a spawned unit's step rather than the player's. Only affects
        /// <see cref="TickOrder"/>; see <see cref="MarkUnitOwned"/>.
        /// </summary>
        [LocalOnly(Note = "Wiring flag; set by RoomUnitSpawner before first tick, never replicated")]
        private bool unitOwned;

        /// <summary>True when SimLoop owns the step and FixedUpdate must stand down.</summary>
        private bool SimDriven => simAttached && simClock != null;

        /// <summary>
        /// Canonical 30 Hz frames of <b>position</b> advanced by a single step.
        ///
        /// <para>Legacy: <c>Time.fixedDeltaTime * 60f</c>, i.e. 1.2 at the default 50 Hz FixedUpdate.
        /// That is the 2x-too-fast bug — 1.2 px per step at 50 steps/s is 60 px/s, against AS3's
        /// 30 px/s. It is preserved verbatim here so the legacy path is bit-identical.</para>
        ///
        /// <para>Sim: <see cref="PFE.Core.SimClock.StepScale"/> = 30/rate, so exactly 1.0 at 30 Hz
        /// (one step is one AS3 frame) and 0.5 at 60 Hz.</para>
        /// </summary>
        private float PositionFramesPerStep => TilePhysicsStepMath.PositionFramesPerStep(
            SimDriven,
            UnityEngine.Time.fixedDeltaTime,
            simClock != null ? simClock.StepScale : 1f);

        /// <summary>
        /// Canonical 30 Hz frames of <b>rate accumulation</b> (gravity, acceleration, friction decay)
        /// applied by a single step.
        ///
        /// <para>Legacy: exactly <c>1f</c>. Today these are applied once per FixedUpdate with no
        /// scaling at all, so at 50 Hz gravity accumulates 50 times a second instead of 30 — 1.67x too
        /// strong, on top of the 2x velocity error above. The two do not cancel. Again preserved
        /// verbatim so the A/B measures a real difference rather than a mixed one.</para>
        ///
        /// <para>Sim: <see cref="PFE.Core.SimClock.StepScale"/>. Semi-implicit Euler with a smaller
        /// step is not the same trajectory as AS3's h=1, but it is the correct fixed-step form: rates
        /// advance proportionally to the time the step covers.</para>
        /// </summary>
        private float RateFramesPerStep => TilePhysicsStepMath.RateFramesPerStep(
            SimDriven,
            simClock != null ? simClock.StepScale : 1f);

        /// <summary>
        /// Public read of <see cref="RateFramesPerStep"/> for a locomotion brain that has to advance
        /// a per-frame <b>phase</b> — the flight bob's <c>t_fly += 0.1</c> — by the same number of
        /// canonical frames the motor scales the matching impulse by. <see cref="IMovementMotor"/>
        /// carries no rate accessor; a rig that is not this motor is one frame per step.
        /// </summary>
        public float CanonicalRateFramesPerStep => RateFramesPerStep;

        /// <summary>
        /// Wall-clock seconds covered by a single step. Timers stored in seconds
        /// (<c>dashTimer</c>, <c>platformDropTimer</c>) decrement by this so their duration stops
        /// depending on the tick rate.
        /// </summary>
        private float StepSeconds => TilePhysicsStepMath.StepSeconds(
            SimDriven,
            UnityEngine.Time.fixedDeltaTime,
            simClock != null ? simClock.SimDt : 0f);

        /// <summary>
        /// Re-expresses a per-canonical-frame multiplicative decay over this step's frames.
        ///
        /// <para>AS3 applies <c>dx *= brake</c> exactly once per 30 Hz frame. Applying it once per
        /// step at a different tick rate would decay too fast (or too slow), because the number of
        /// steps per second changed. Over <c>h</c> frames the correct factor is <c>brake^h</c>.</para>
        ///
        /// <para>Returns the factor untouched when <c>h == 1</c>, which is always true on the legacy
        /// path — so legacy behaviour is unchanged by construction.</para>
        /// </summary>
        private float DecayOverStep(float perFrameFactor)
        {
            return TilePhysicsStepMath.DecayOverStep(perFrameFactor, RateFramesPerStep);
        }

        // Conversion: pixels to Unity units
        // Your WorldCoordinates uses 100 pixels = 1 Unity unit
        private const float PIX_TO_UNIT = 0.01f;
        private const float UNIT_TO_PIX = 100f;

        // A transient probe result, not Sim state: a LadderContact is computed fresh inside a step and
        // discarded, so it is never replicated. Marked [LocalOnly] per-field so the Phase 1.1 lint
        // (which scans every field declaration in this file) sees the classification explicitly.
        private readonly struct LadderContact
        {
            [LocalOnly(Note = "Transient probe result, not Sim state")]
            public readonly Vector2Int TileCoord;
            [LocalOnly(Note = "Transient probe result, not Sim state")]
            public readonly int Direction;
            [LocalOnly(Note = "Transient probe result, not Sim state")]
            public readonly float SnapX;

            public LadderContact(Vector2Int tileCoord, int direction, float snapX)
            {
                TileCoord = tileCoord;
                Direction = direction;
                SnapX = snapX;
            }
        }

        // Properties
        public float CollisionWidth => collisionWidth;
        public float CollisionHeight => collisionHeight;

        /// <summary>
        /// The authored crouch height, 0 when this motor has none and
        /// <c>ResolveCrouchedCollisionHeight</c> derives one. Exposed beside the two standing
        /// dimensions because a fixture has to be able to tell "the definition sized the crouch" from
        /// "the prefab's serialized value survived", and those two are the same number whenever the
        /// prefab happens to agree.
        /// </summary>
        public float CrouchedCollisionHeight => crouchedCollisionHeight;

        public bool IsGrounded => isGrounded;
        public bool IsOnPlatform => isOnPlatform;
        public bool IsInWater => isInWater;
        public bool IsFullySubmerged => isFullySubmerged;
        public bool IsOnLadder => isOnLadder;
        public bool IsCrouching => isCrouching;
        public bool HitCeiling => hitCeiling;
        public bool WallLeft => wallLeft;
        public bool WallRight => wallRight;
        public int FacingDirection => facingDirection;

        /// <summary>
        /// Explicitly synchronize the motor's facing direction (e.g. from room placement or NPC turn)
        /// so step 8 does not overwrite <c>transform.localScale.x</c> back to the default +1 on the
        /// next tick.
        /// </summary>
        public void SetFacingDirection(int direction)
        {
            if (direction == 0) return;
            facingDirection = direction < 0 ? -1 : 1;
            Vector3 scale = transform.localScale;
            scale.x = Mathf.Abs(scale.x) * facingDirection;
            transform.localScale = scale;
        }
        public float VelocityX => dx;
        public float VelocityY => dy;
        public Vector2 PixelPosition => new Vector2(MotorData.Px, MotorData.Py);
        public RoomInstance CurrentRoom => currentRoom;
        public ITileQueryService TileQuery => tileQueryService;
        public Vector2 ColliderOffsetPixels => colliderOffsetPixels;
        public MovementMotorState State => new MovementMotorState(
            isGrounded,
            isInWater,
            isFullySubmerged,
            isOnLadder,
            isCrouching,
            hitCeiling,
            wallLeft,
            wallRight,
            new Vector2(dx, dy),
            new Vector2(posX, posY),
            facingDirection,
            isOnPlatform);

        /// <summary>
        /// Set the current room for tile collision queries.
        /// Call this whenever the player enters a new room.
        /// </summary>
        public void SetRoom(RoomInstance room)
        {
            currentRoom = room;
            if (room != null)
            {
                // Calculate room's world pixel position
                // This accounts for land position and border offset
                int borderOffsetTiles = room.borderOffset;
                roomWorldPixelX = WorldCoordinates.RoomOriginPixelX(room.landPosition.x, borderOffsetTiles);
                roomWorldPixelY = WorldCoordinates.RoomOriginPixelY(room.landPosition.y, borderOffsetTiles);

                // UnifiedTileQueryService is the only implementation. A dual-run shadow used to be
                // selectable here (GridTileQuery behind TileQueryDivergenceLogger); it was removed
                // because both sides forwarded to the same reconciled TileCollisionMath, so it could
                // no longer represent pre-P2 behaviour and reported zero divergences while looking
                // healthy. See docs/Roadmap/LLP2D_IMPLEMENTATION_GUIDE.md section 4.3 and decision L4.
                tileQueryService = new UnifiedTileQueryService(room);
            }
            else
            {
                tileQueryService = null;
                roomWorldPixelX = 0;
                roomWorldPixelY = 0;
            }
        }

        /// <summary>
        /// Size this motor's collision box from a unit's definition, in pixels.
        ///
        /// <para><b>Needed because the motor's defaults are the player's, and a spawned unit is built
        /// from data rather than a prefab.</b> <c>RoomUnitSpawner</c> sizes the unit's
        /// <c>BoxCollider2D</c> from <c>UnitDefinition.Width</c>/<c>Height</c> (AS3 <c>scX</c>/<c>scY</c>,
        /// <c>Unit.as:1875-1876</c>); a motor left on the serialized 30×50 would resolve tile collision
        /// against a box that is not the unit's, which reads as "it clips into walls" rather than as a
        /// configuration gap. Both dimensions are ignored when non-positive so a definition with no
        /// authored size keeps the serialized default.</para>
        ///
        /// <para><b>Both parameters are PIXELS, and the caller must convert.</b>
        /// <c>UnitDefinition.Width</c>/<c>Height</c> are world units (the field tooltip: "55px = 0.55
        /// units"; <c>XMLConverter</c> stores <c>sX / 100f</c>) because the <c>BoxCollider2D</c> wants
        /// them that way. This method wants the other convention — the values go straight into
        /// <see cref="TileCollisionMath.CheckTileCollisionAt"/>, which divides by
        /// <c>WorldConstants.TILE_SIZE</c> to reach tile coordinates. The call site scales by
        /// <c>1f / TileQueryConstants.PixelToUnit</c>. Handing over the raw world value instead is a
        /// silent 100x error: <c>zombie0</c> gets a 0.55×0.70 px box instead of 55×70, so the motor
        /// collides against a point while the <c>BoxCollider2D</c> — and the box the collider debug
        /// overlay draws — is the right size. Nothing throws; the unit just ignores walls.</para>
        ///
        /// <para><b><paramref name="crouchedHeightPixels"/> is optional and 0 means "leave it".</b>
        /// AS3's crouch height is authored data (<c>sitY</c>, defaulting to <c>stayY / 2</c>,
        /// <c>Unit.as:1037-1044</c>) that replaces <c>scY</c> while crouching (<c>:2519-2520</c>). It was
        /// the last field a prefab could still shadow: <c>ResolveCrouchedCollisionHeight</c> prefers this
        /// serialized value over <c>UnitDefinition.sitHeight</c>, so a prefab carrying a stale
        /// <c>crouchedCollisionHeight</c> crouched to that number no matter what the definition said —
        /// exactly the split this whole class of bug is made of. Callers that have no definition keep
        /// the serialized value, which is why the parameter defaults to 0 rather than to the height.</para>
        /// </summary>
        public void ConfigureCollisionSize(float widthPixels, float heightPixels, float crouchedHeightPixels = 0f)
        {
            if (widthPixels > 0f)
            {
                collisionWidth = widthPixels;
            }

            if (heightPixels > 0f)
            {
                collisionHeight = heightPixels;
            }

            // Kept in step with the standing height so UpdateColliderProfile's crouch round-trip has a
            // valid reference even if Start() has not run yet.
            standingCollisionHeight = collisionHeight;

            if (crouchedHeightPixels > 0f)
            {
                crouchedCollisionHeight = crouchedHeightPixels;
            }
        }

        /// <summary>
        /// Set movement input (call from PlayerController or InputReader).
        /// </summary>
        public void SetInput(float horizontal, bool jump, bool down = false)
        {
            inputX = horizontal;
            if (down && !inputDown)
            {
                StartPlatformDropThrough();
            }
            inputDown = down;
            desiredHorizontalSpeed = horizontal * maxSpeedX;
        }

        /// <summary>
        /// Add external force (knockback, explosions).
        /// From AS3: Unit.forces()
        /// </summary>
        public void AddForce(float forceX, float forceY)
        {
            dx += forceX;
            dy += forceY;
        }

        /// <summary>
        /// A vertical impulse in pixels per canonical 30 Hz frame, held until the next step consumes
        /// it. Accumulated rather than overwritten so two callers in one tick add up; the step is the
        /// only place that knows how many canonical frames it covers, so the scaling happens there
        /// (see <see cref="IMovementMotor.AddVerticalImpulse"/> for why that matters).
        /// </summary>
        public void AddVerticalImpulse(float impulsePixelsPerFrame)
        {
            pendingVerticalImpulse += impulsePixelsPerFrame;
        }

        public void AddForce(Vector2 force)
        {
            AddForce(force.x, force.y);
        }

        public void SetDesiredHorizontalSpeed(float speed)
        {
            desiredHorizontalSpeed = speed;
        }

        /// <summary>
        /// AS3 <c>accel * pers.accelMult</c> (<c>UnitPlayer.as:2456</c>) — the ramp multiplier. A
        /// non-positive value collapses to 0 (the body does not accelerate at all) rather than being
        /// applied as a negative rate, which would shove it backwards. The rules never produce one:
        /// the smallest tier is 0.1 and the overloaded tier reaches its ceiling through
        /// <see cref="SetDesiredHorizontalSpeed"/> instead.
        /// </summary>
        public void SetAccelerationMultiplier(float multiplier)
        {
            accelerationMultiplier = multiplier > 0f ? multiplier : 0f;
        }

        public void SetDesiredVerticalSpeed(float speed)
        {
            desiredVerticalSpeed = speed;
            hasDesiredVerticalSpeed = true;
        }

        public void SetLadderInput(float verticalInput, bool wantsToClimb)
        {
            ladderInputY = Mathf.Clamp(verticalInput, -1f, 1f);
            wantsToUseLadder = wantsToClimb;
        }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) — stop treating one-way platforms as ground.
        ///
        /// <para><b>Two callers with two shapes, deliberately.</b> The player's locomotion controller calls
        /// this with a one-frame buffer, so the pulse (<see cref="StartPlatformDropThrough"/>, which also
        /// breaks contact with a 1 px nudge) is what makes a double-tap actually leave the catwalk. A brain
        /// calls it every tick its condition holds, which the stored level covers on its own — the nudge
        /// only fires while there is something to drop off (see <see cref="StartPlatformDropThrough"/>).
        /// </para>
        /// </summary>
        public void SetDropThroughPlatforms(bool shouldDrop)
        {
            // ── Rising edge only, and that is the whole difference between the two callers. ─────────
            //
            // The pulse exists to BREAK AN EXISTING CONTACT with a one-way surface, which is a one-off
            // act, not a state. Re-arming it on every call would turn the 0.18 s pulse into a second,
            // permanent level, and it would keep `canFallThrough` true for `platformDropDuration` after
            // the level itself dropped back to false — a zombie whose target stops being below would
            // keep ignoring catwalks for another fifth of a second.
            //
            // Invisible for the player, load-bearing for a brain. The player's flag is cleared at the end
            // of the very tick it is set (`PlayerLocomotionController.cs:324`), so it is already a single
            // rising edge and this changes nothing for it. A brain asserts its condition on every tick it
            // holds — that is the oracle's shape — so without the edge test the pulse would never expire.
            bool risingEdge = shouldDrop && !dropThroughPlatforms;
            dropThroughPlatforms = shouldDrop;

            if (risingEdge)
            {
                StartPlatformDropThrough();
            }
        }

        public void SetCrouching(bool isCrouchingRequested)
        {
            wantsToCrouch = isCrouchingRequested;
        }

        /// <summary>
        /// AS3 <c>ctr.keyBeUp</c> as a level, for the mantle at <c>Unit.as:2108-2118</c> /
        /// <c>:2185-2195</c>. See <see cref="IMovementMotor.SetUpHeld"/> for why this is not the
        /// ladder axis.
        /// </summary>
        public void SetUpHeld(bool upHeldRequested)
        {
            upHeld = upHeldRequested;
        }

        public void Jump(float force)
        {
            isOnLadder = false;
            dy = force;
            isGrounded = false;
            isOnPlatform = false;
        }

        public void Dash(Vector2 direction, float speed, float duration)
        {
            Vector2 dashDirection = direction.sqrMagnitude > 0.001f
                ? direction.normalized
                : new Vector2(facingDirection, 0f);
            dashVelocity = dashDirection * Mathf.Max(0f, speed);
            dashTimer = Mathf.Max(0f, duration);
            dx = dashVelocity.x;
            dy = dashVelocity.y;
            isOnLadder = false;
            isGrounded = false;
        }

        public void SetGravityScale(float scale)
        {
            gravityScale = Mathf.Max(0f, scale);
        }

        /// <summary>
        /// <c>sp_kdash</c>'s impulse — AS3 <c>cast_kdash</c> (<c>Spell.as:360-368</c>).
        ///
        /// <code>
        /// this.owner.levit = 0;
        /// this.owner.dx += _loc4_.x;
        /// this.owner.dy += _loc4_.y;
        /// this.gg.kdash_t = _loc6_;
        /// this.gg.t_levitfilter = 20;
        /// </code>
        ///
        /// <para><b>Separate from <see cref="Dash"/> because the two dashes are different
        /// operations.</b> The player's own dodge (<c>dash_t</c>) is a <i>floor</i> on horizontal speed —
        /// <c>if(dx &lt; this.dash) dx = this.dash;</c> plus <c>dy += dash_dy</c>
        /// (<c>UnitPlayer.as:2592-2604</c>) — while a spell dash is a plain <b>vector add</b> in both
        /// axes. <see cref="Dash"/> assigns <c>dx/dy</c>, which is already a divergence for the dodge;
        /// routing the spell through it as well made the spell overwrite a fall's velocity with its own,
        /// so a dash cast mid-jump stopped the jump dead. This method adds.</para>
        ///
        /// <para><b>It cancels levitation, and that is the oracle's own line, not tidying.</b>
        /// <c>levit = 0</c> is what makes <c>sp_kdash</c> the way out of a levitation field: without it
        /// <c>forces()</c>'s <c>if(levit)</c> arm keeps damping both axes by 0.8 every frame and the
        /// dash is eaten in three ticks.</para>
        ///
        /// <para><b>Drop-through is armed through <see cref="platformDropTimer"/>, not a new field.</b>
        /// AS3 ORs the counter into <c>throu</c> (<c>UnitPlayer.as:2640</c>: <c>… || this.kdash_t &gt;
        /// 3</c>), and the port's <c>CanFallThroughPlatformsNow</c> already consults that timer. Arming
        /// it for <c>n - 3</c> frames reproduces the window exactly, needs no second counter, and — the
        /// reason it matters — needs no change to <c>SimMotorState</c>, whose field order is a wire
        /// format.</para>
        ///
        /// <para><b>Not modelled:</b> <c>t_levitfilter = 20</c>. That counter only drives the
        /// levitation blur filter's alpha and <c>f_levit</c> (<c>UnitPlayer.as:4656-4678</c>); the port
        /// has no levitation filter, so a field here would have no reader.</para>
        /// </summary>
        /// <param name="impulsePixelsPerFrame">AS3 <c>_loc4_</c> after <c>norma()</c> — the impulse in
        /// px per 30 Hz frame, added to the current velocity.</param>
        /// <param name="duration">AS3 <c>kdash_t</c> in seconds.</param>
        /// <param name="dropThroughSeconds">The part of the dash that grants <c>throu</c>.</param>
        public void SpellDash(Vector2 impulsePixelsPerFrame, float duration, float dropThroughSeconds)
        {
            // `dx += _loc4_.x; dy += _loc4_.y;` — added to what the body already has, then held
            // constant for the dash by ApplyHorizontalMovement's re-pin, which is the oracle's
            // "the kdash arm skips the whole else-chain, so nothing damps dx/dy".
            dashVelocity = new Vector2(dx + impulsePixelsPerFrame.x, dy + impulsePixelsPerFrame.y);
            dashTimer = Mathf.Max(0f, duration);

            // `throu = … || this.kdash_t > 3`
            platformDropTimer = Mathf.Max(platformDropTimer, Mathf.Max(0f, dropThroughSeconds));

            // `this.owner.levit = 0`
            Unit?.SetLevitated(false);

            isOnLadder = false;
            isGrounded = false;
        }

        /// <summary>
        /// Check whether a teleport destination is free of solid geometry.
        ///
        /// <para><b>The rect is the body, not twice the body.</b> <c>halfHeight</c> is the standing
        /// collision height and the box stands ON the point: <c>[y, y + halfHeight]</c>, which is what
        /// the oracle tests — <c>loc.collisionUnit(x, y, stayX, stayY)</c> builds
        /// <c>[y - stayY, y]</c> in its y-down space (<c>Location.as:2345-2352</c>), the same box
        /// mirrored. The previous <c>height: halfHeight * 2f</c> reached twice the body height up from
        /// the feet, so a ceiling one body height above the landing spot refused the teleport; indoors
        /// that is every destination, which is why teleporting appeared to do nothing in rooms while
        /// still working under open sky.</para>
        /// </summary>
        public bool CanTeleportTo(float targetPixelX, float targetPixelY, float halfWidth, float halfHeight)
        {
            if (currentRoom == null) return false;

            // Build AABB at target in world pixel space. y-up: the body stands on the point.
            Rect targetBounds = new Rect(
                targetPixelX - halfWidth,
                targetPixelY,
                halfWidth * 2f,
                halfHeight);

            return !TileCollisionMath.CheckCollision(
                currentRoom,
                targetBounds,
                roomWorldPixelX,
                roomWorldPixelY,
                platformThreshold: TileQueryConstants.PorogGrounded,
                isTransparent: false,
                canFallThroughPlatforms: true,
                velocityY: 0f);
        }

        /// <summary>
        /// Instantly move to a target position in pixel space. Zeroes velocity and detaches from ladder.
        /// Caller must validate with CanTeleportTo first.
        /// </summary>
        public void TeleportTo(float targetPixelX, float targetPixelY)
        {
            posX = targetPixelX;
            posY = targetPixelY;
            dx = 0f;
            dy = 0f;
            isOnLadder = false;
            dashTimer = 0f;
            SyncUnityPosition();
        }

        /// <summary>
        /// Teleport using the GameObject transform position in pixel space.
        /// </summary>
        public void SetPixelPosition(float x, float y)
        {
            Vector2 colliderPos = TransformPixelToColliderPixel(new Vector2(x, y));
            posX = colliderPos.x;
            posY = colliderPos.y;
            SyncUnityPosition();
        }

        /// <summary>
        /// Teleport using the GameObject transform position in Unity world space.
        /// </summary>
        public void SetUnityPosition(Vector3 worldPos)
        {
            Vector2 colliderPos = TransformPixelToColliderPixel(new Vector2(
                worldPos.x * UNIT_TO_PIX,
                worldPos.y * UNIT_TO_PIX));
            posX = colliderPos.x;
            posY = colliderPos.y;
            SyncUnityPosition();
        }

        /// <summary>
        /// P0-1 guard: <see cref="DisallowMultipleComponent"/> stops *new* duplicates but does
        /// not repair existing ones, so assert at load time. Editor/development only — this is
        /// an authoring-fault check, not a runtime path. Not gated on PfeDebugSettings because
        /// a duplicate motor is a hard data fault, not an informational log.
        /// </summary>
        private void Awake()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            TilePhysicsController[] motors = GetComponents<TilePhysicsController>();
            if (motors != null && motors.Length > 1)
            {
                Debug.LogError(
                    "[PFE] '" + name + "' has " + motors.Length + " TilePhysicsController " +
                    "components. This desyncs motor state (dx/dy, currentRoom, pixel position). " +
                    "Exactly one is required.", this);
            }
#endif
        }

        /// <summary>
        /// P0-2: reposition the motor after a room transition.
        ///
        /// Order matters: <see cref="SetRoom"/> MUST run first because it refreshes
        /// <c>currentRoom</c> and <c>roomWorldPixelX/Y</c>. SetUnityPosition and every
        /// subsequent tick resolve tiles against currentRoom, so a stale room means
        /// colliding against the old grid at the new coordinates.
        ///
        /// Velocity is cleared because AS3 rebuilds the unit on every location change
        /// — dx/dy never carry across a door. Preserving them would launch the player
        /// through the new room at the old room's exit speed.
        /// </summary>
        public void RepositionForRoom(RoomInstance room, Vector3 worldPos)
        {
            SetRoom(room);
            SetUnityPosition(worldPos);

            dx = 0f;
            dy = 0f;
            dashTimer = 0f;
            platformDropTimer = 0f;

            // If the spawn position sits directly on a ladder, automatically attach so the player
            // continues climbing without a 1-frame gravity drop or detaching across room boundaries.
            if (TryGetLadderContactAt(posX, posY, collisionHeight, out LadderContact ladderContact))
            {
                isOnLadder = true;
                SnapToLadder(ladderContact);
                isGrounded = false;
                isOnPlatform = false;
            }
            else
            {
                isOnLadder = false;
            }
        }

        private void Start()
        {
            standingCollisionHeight = collisionHeight;
            resolvedCrouchedCollisionHeight = ResolveCrouchedCollisionHeight();

            // Initialize pixel position from current Unity transform
            Vector2 colliderPos = TransformPixelToColliderPixel(new Vector2(
                transform.position.x * UNIT_TO_PIX,
                transform.position.y * UNIT_TO_PIX));
            posX = colliderPos.x;
            posY = colliderPos.y;
        }

        private void FixedUpdate()
        {
            // Standing down when SimLoop owns the step is essential: leaving both mechanisms active
            // is the classic double-step bug. See SimDriven.
            if (SimDriven)
            {
                return;
            }

            StepMotor();
        }

        /// <summary>
        /// One motor step, shared by the legacy FixedUpdate path and the sim-driven
        /// <see cref="SimTick"/> path. Extracted so the two drivers cannot drift apart.
        /// </summary>
        private void StepMotor()
        {
            // A mirrored motor's whole step is the snapshot. This is the gate that cannot be
            // bypassed: both drivers (FixedUpdate and SimTick) come through here, and OnEnable
            // re-registers a motor that SetReplicatedMirror removed. Leaving it out is the reported
            // "client NPCs flicker left and right repeatedly" — step 8 below rewrites the facing the
            // mirror just wrote, twice per snapshot. See SetReplicatedMirror.
            if (replicatedMirror) return;

            // The motor's whole step, both drivers. Its children are motor.moveCollision (the tile
            // collision walk) and unit.propSweep (the prop-impact sweep at the bottom); the self time
            // is the movement maths, water, boundary and ladder bookkeeping.
            using (PFE.Core.Profiling.PfeProfiler.Region("motor.step",
                "physics: TilePhysicsController's full step. Children: motor.moveCollision, unit.propSweep."))
            {
            // The unit's per-frame passes — the contact-invulnerability countdown, the effect and
            // corpse clocks, the acoustic pair and the stealth half — in one call, because the same
            // sequence is written once in UnitController and a pass added to one driver and forgotten
            // in the other is dead code on the live path (PfeDebugSettings.UnitMotor is on, so a
            // motored unit never reaches UnitController.StepUnit). That is exactly how a spike trap
            // came to deal no damage while every fixture stayed green.
            //
            // It runs on EVERY step, including one with no room, and above the currentRoom guard
            // below for that reason: AS3's `actions()` (`Unit.as:1827`) is not conditional on
            // anything, and a countdown that freezes when a guard trips looks like an invulnerability
            // that never expires. The motor is where the authoritative grounded flag and the AS3
            // px/frame velocity live, so it passes its own rather than letting the unit reach back
            // for a motor that a motor-less unit does not have.
            Unit?.RunPreMoveLifecyclePasses(IsGrounded, VelocityPixelsPerFrame);

            // ...and the unit's own per-frame behaviour — AS3's `control()` (`Unit.as:1820`). It stays
            // out of the shared sequence because its POSITION differs per driver: here it is ABOVE the
            // `currentRoom == null` guard and above the `if(!this.fixed)` gate, because that is exactly
            // where the oracle calls it — `forces()` and `control()` sit above both, and only `run()`
            // is gated. A pinned unit still turns, still counts down, still drives its own state — it
            // just never moves.
            Unit?.TickControl();

            if (currentRoom == null) return;

            hitCeiling = false;
            wallLeft = false;
            wallRight = false;
            UpdateColliderProfile();

            // ── AS3's `if(!this.fixed)` gate (Unit.as:1809) ──────────────────────────────────
            //
            // AS3 wraps the position integration in `if(!this.fixed)`: `forces()` and `control()` sit
            // ABOVE that gate and still run — velocity accumulates, facing updates, the effect and
            // contact-countdown ticks advance — but `run()`, the function holding `X += dx`, is never
            // called, so X/Y never change. The consequences are the oracle's rather than a shortcut: a
            // fixed unit is immune to knockback DISPLACEMENT (a shot still adds to dx; the value simply
            // never lands) and takes no collision response.
            //
            // Everything that WRITES position in this motor is therefore what the gate has to cover:
            // the ladder attach/snap, the tile-collision walk, the transform sync and the
            // room-boundary exit. `UnitController.Move()` gates the same single write on the motor-less
            // path; a motor-driven unit has no other write.
            //
            // This is load-bearing for the camp's three pinned dummies (fix="1"): re-homing them onto
            // this motor without it would hand them straight to gravity.
            bool fixedUnit = IsFixed;

            if (!fixedUnit)
            {
                UpdateLadderState();
            }

            // === AS3 Unit.run() equivalent ===

            float previousDashTimer = dashTimer;

            // 1. Apply motor commands
            ApplyHorizontalMovement();

            // 2. Apply gravity
            ApplyGravity();

            // 2a. The per-archetype `forces()` tail after gravity — `UnitGutsy.forces()`'s
            // `dy *= 0.9` while falling (`UnitGutsy.as:44-51`). Same seam and same position as the
            // motor-less path's call after `ApplyGravity()` in `UnitController.StepUnit`.
            if (Unit != null)
            {
                Vector2 postGravity = Unit.ApplyPostGravityForcesToPixels(
                    new Vector2(dx, dy), RateFramesPerStep);
                dx = postGravity.x;
                dy = postGravity.y;
            }

            // 2b. Override vertical speed if locomotion controller is driving it (levitation)
            //
            // Skipped for a levitated unit: this arm ASSIGNS dy outright, so it would overwrite the
            // telekinetic's per-tick acceleration with the victim's own hover speed — the pull would
            // move the target sideways and never up or down.
            if (hasDesiredVerticalSpeed && !(Unit != null && Unit.IsLevitated))
            {
                dy = desiredVerticalSpeed;
                hasDesiredVerticalSpeed = false;
            }

            // 2c. Consume a pending vertical impulse (swimming).
            //
            // ADDED to dy, never assigned — that is the whole difference from the levitation arm
            // above. AS3's swim is `dy -= plavdy * pers.speedPlavMult` every frame
            // (UnitPlayer.as:2804), and the water drag then turns the accumulation into a terminal
            // speed and leaves the momentum that carries a swimmer out of the water. An assigned
            // speed has neither. Scaled by the canonical frames this step covers, like gravity, so
            // the impulse is a per-AS3-frame quantity at any tick rate.
            dy += pendingVerticalImpulse * RateFramesPerStep;
            pendingVerticalImpulse = 0f;

            // 3. Apply damping/friction
            ApplyFriction();

            // 3b. Water drag (AS3: dx *= 0.8, dy *= 0.8 when fully submerged; dx *= 0.5 when wading)
            //
            // The 0.8 is `SwimMath.WaterDragPerFrame`, not a literal: the swim impulse's terminal
            // speed is derived from it (4 * (impulse - gravity)), so a second copy here would let the
            // two drift and make the swim speed a coincidence. The wading 0.5 is a different rule —
            // AS3's `else` arm, `if(inWater) dx *= 0.5` (Unit.as:1955-1958) — and damps horizontal
            // only.
            if (isFullySubmerged)
            {
                dx *= DecayOverStep(SwimMath.WaterDragPerFrame);
                dy *= DecayOverStep(SwimMath.WaterDragPerFrame);
            }
            else if (isInWater)
            {
                dx *= DecayOverStep(0.5f);
            }

            // 4. Clamp velocity
            //
            // AS3 `Unit.forces()` does NOT clamp dx/dy to maxSpeed: external impulses (prop knockback,
            // telekinetic throws, explosions, hits) may exceed it, and while grounded `stay` only
            // brakes excess speed down toward maxSpeed (Unit.as:1967-1995). Locomotion still respects
            // maxSpeedX through the desired speed in ApplyHorizontalMovement, and gravity's terminal
            // speed is enforced in ApplyGravity.

            // 4b. The inhibitor slow — AS3 `if(slow > 0) { dx *= 0.75; dy *= 0.75; }`
            //     (Unit.as:2008-2012), which is the LAST thing `forces()` does before `run()` integrates
            //     the position. After the clamp on purpose: the oracle clamps inside its force
            //     computation and then scales, so a slowed unit's terminal speed really is three
            //     quarters of its maximum rather than being re-clamped back up to it.
            //
            //     The multiplier is `InhibitorAuraMath.SlowMultiplier`, not a literal, because the
            //     motor-less half of the same rule lives in `UnitController.Move` and the two must not
            //     drift.
            if (Unit != null && Unit.IsSlowed)
            {
                dx *= PFE.Systems.Effects.InhibitorAuraMath.SlowMultiplier;
                dy *= PFE.Systems.Effects.InhibitorAuraMath.SlowMultiplier;
            }

            // 5. Move with tile collision
            if (!fixedUnit)
            {
                MoveWithCollision();
                RefreshLadderAttachment();

                // 6. Sync Unity transform
                SyncUnityPosition();
            }

            // 6b. Hand this step's groundedness to the unit, which then resolves its own ledge
            // (AS3 `shX1`/`shX2`).
            //
            // This is the second half of AS3's ground pass and it is not optional: a motored unit makes
            // UnitController._hasTilePhysics true, which stands UnitController.StepUnit — and therefore
            // ResolveGroundState — down entirely. Without this call the unit's overhang keeps its field
            // initialiser, NoSupportOverhang = 1, which every ledge threshold reads as "standing on a
            // lip"; the visible result was a zombie that hopped instead of running and hopped its way
            // along patrol routes. See UnitController.ResolveGroundStateFromMotor for the full account.
            //
            // Placed after the move and after SyncUnityPosition because both halves of the answer must
            // describe one position: the flag this step resolved, and the Collider2D.bounds the span is
            // measured against. Outside the `!fixedUnit` gate on purpose — AS3's `if(!this.fixed)` wraps
            // the position write, not the state resolution, and a pinned unit still has a body that is
            // standing on something.
            Unit?.ResolveGroundStateFromMotor(IsGrounded);

            // 7. Update facing
            if (dx > 0.5f) facingDirection = 1;
            else if (dx < -0.5f) facingDirection = -1;

            // A ladder OWNS the facing, and the dx rule above can never produce it: a climb zeroes
            // dx (`ApplyHorizontalMovement` drives it to 0 and `MoveOnLadder` pins posX), so the
            // facing would otherwise stay whatever it was on the approach. AS3 writes it inside the
            // probe itself — `this.isLaz = storona = space[x][y].stair` (Unit.as:2604) — and it is
            // load-bearing, not cosmetic: the climb pose is drawn for one side, and the snap puts
            // the body on the ladder's edge, so the wrong facing is the unit climbing with its back
            // to the rungs. `stair` is the side the ladder is mounted on (А = -1, Б = +1 in the room
            // data), which is also the side `ComputeLadderSnapX` snapped to.
            if (isOnLadder && activeLadderDirection != 0)
            {
                facingDirection = activeLadderDirection > 0 ? 1 : -1;
            }

            // 8. Flip sprite
            Vector3 scale = transform.localScale;
            scale.x = Mathf.Abs(scale.x) * facingDirection;
            transform.localScale = scale;

            // 9. Check water
            CheckWater();

            // 10. Check room boundary exit (AS3 Unit.as outLoc). Writes posX/posY, so it is inside
            // the `!fixed` gate for the same reason the collision walk is.
            if (!fixedUnit)
            {
                CheckRoomBoundaryExit();
            }

            // Decrement by the step's wall-clock duration, not by Unity's fixed delta, so dash and
            // platform-drop last the same number of real seconds at every tick rate. In legacy mode
            // StepSeconds IS Time.fixedDeltaTime, so this is unchanged.
            dashTimer = Mathf.Max(0f, dashTimer - StepSeconds);
            platformDropTimer = Mathf.Max(0f, platformDropTimer - StepSeconds);
            if (previousDashTimer > 0f && dashTimer <= 0f)
            {
                dx *= 0.3f;
                dy *= 0.3f;
            }

            // AS3 `Box.as:632` — attDrop runs at the end of the box's own update, after `run()` has
            // resolved that frame's collisions, so the sweeps read a settled velocity. Last here for
            // the same reason, and after the dash decay above so a dash ending on the same step cannot
            // scale a knockback this sweep just applied.
            //
            // One call rather than two, because the sequence is written once in UnitController and a
            // sweep added there must not be forgettable here: a motor-driven unit never runs
            // `UnitController.StepUnit` — that is the whole point of `_hasTilePhysics` — and
            // `PfeDebugSettings.UnitMotor` is on, so the player and every spawned unit are motor-driven.
            // A trap sweep added only to `StepUnit` is therefore dead code on the live path, which is
            // precisely how "the spike trap deals no damage" shipped.
            Unit?.RunPostMoveLifecyclePasses();
            }
        }

        /// <summary>
        /// Check if the unit has crossed the room boundary (open corridor / border passage).
        /// Port of AS3 Unit.as:2064-2083 (outLoc).
        /// </summary>
        private void CheckRoomBoundaryExit()
        {
            if (currentRoom == null) return;

            float localPixelX = posX - roomWorldPixelX;
            float localPixelY = posY - roomWorldPixelY;
            float roomWidthPixels = currentRoom.width * WorldConstants.TILE_SIZE;
            float roomHeightPixels = currentRoom.height * WorldConstants.TILE_SIZE;

            // AS3 splits outLoc by owner: the base Unit.outLoc (Unit.as:1882) returns false without
            // changing rooms — a regular unit is CLAMPED at the edge — and only UnitPlayer.outLoc
            // (UnitPlayer.as:540) calls land.gotoLoc. So a unit-owned motor must clamp, not transition.
            // Handing a unit's GameObject to RoomTransitionManager re-rendered the room, flipped
            // landMap.currentRoom and moved the unit, while the player was left standing in the old
            // room's coordinates — reported as "map graphics fully disappear while I am in the middle
            // of the room". See .workbuddy-ai/memory/2026-10-11.md. The `if (!transitioned)` branches
            // below are the clamp, so they are exactly what a unit must fall into.
            var transitionManager = MayChangeRoomAtBoundary
                ? PFE.Systems.Map.Streaming.RoomTransitionManager.Instance
                : null;

            // Right boundary (direction 2)
            if (localPixelX >= roomWidthPixels)
            {
                bool transitioned = transitionManager != null && transitionManager.TransitionThroughEdge(2, gameObject);
                if (!transitioned)
                {
                    posX = roomWorldPixelX + roomWidthPixels;
                    SyncUnityPosition();
                }
            }
            // Left boundary (direction 1)
            else if (localPixelX < 0f)
            {
                bool transitioned = transitionManager != null && transitionManager.TransitionThroughEdge(1, gameObject);
                if (!transitioned)
                {
                    posX = roomWorldPixelX;
                    SyncUnityPosition();
                }
            }
            // Bottom boundary (direction 3)
            else if (localPixelY < 0f)
            {
                bool transitioned = transitionManager != null && transitionManager.TransitionThroughEdge(3, gameObject);
                if (!transitioned)
                {
                    posY = roomWorldPixelY;
                    SyncUnityPosition();
                }
            }
            // Top boundary (direction 4)
            else if (localPixelY >= roomHeightPixels)
            {
                bool transitioned = transitionManager != null && transitionManager.TransitionThroughEdge(4, gameObject);
                if (!transitioned)
                {
                    posY = roomWorldPixelY + roomHeightPixels;
                    SyncUnityPosition();
                }
            }
        }

        /// <summary>
        /// Apply horizontal motor commands.
        /// </summary>
        private void ApplyHorizontalMovement()
        {
            if (dashTimer > 0f)
            {
                dx = dashVelocity.x;
                dy = dashVelocity.y;
                return;
            }

            // AS3 `forces()`'s `if(levit)` arm replaces the locomotion arm as well as gravity: a
            // levitated unit is not driven by its own input, it is driven by whoever holds it. Without
            // this the player's locomotion keeps steering `dx` toward the input every tick and the
            // telekinetic pull is a tug-of-war the pull always loses (the input write is absolute).
            if (Unit != null && Unit.IsLevitated)
            {
                return;
            }

            if (isOnLadder)
            {
                // accel is px per canonical frame, so the delta applied over one step is accel * h.
                // ladderClimbSpeed is a target velocity (px/frame) and is assigned, not accumulated,
                // so it needs no scaling.
                dx = Mathf.MoveTowards(dx, 0f, acceleration * RateFramesPerStep);
                dy = Mathf.Abs(ladderInputY) > 0.1f
                    ? ladderInputY * ladderClimbSpeed
                    : 0f;
                isGrounded = false;
                isOnPlatform = false;
                return;
            }

            float accelerationRate = isGrounded ? acceleration : acceleration * 0.35f;
            dx = Mathf.MoveTowards(dx, desiredHorizontalSpeed,
                accelerationRate * accelerationMultiplier * RateFramesPerStep);
        }

        /// <summary>
        /// Apply gravity.
        /// From AS3: dy += World.ddy * grav
        /// Note: AS3 Y increases downward, Unity Y increases upward.
        /// So gravity is SUBTRACTED in Unity.
        /// </summary>
        private void ApplyGravity()
        {
            // AS3 `forces()` tests `if(levit)` before the ladder, the swim, the flight and gravity — an
            // externally levitated unit takes none of them. The motor-driven half of
            // UnitController.ApplyGravity's gate; the two must answer the same question, or
            // `PfeDebugSettings.UnitMotor` decides whether a telekinetic's victim floats.
            if (Unit != null && Unit.IsLevitated)
            {
                return;
            }

            if (isOnLadder)
            {
                return;
            }

            // AS3 Unit.as:1915-1952 — `forces()` branches, it does not accumulate: the `isFly` arm
            // replaces the gravity arm outright. A flyer therefore takes the flyer's own damping (the
            // 0.7 speed cap and the brake deadzone) and never `dy -= World.ddy`.
            //
            // This is the motor-driven half of the same gate UnitController.ApplyGravity applies on the
            // motor-less path. Both must ask the same question — hence UnitController.IsFlyingUnit, the
            // public read that exists because this component is not a subclass and cannot see the
            // protected `IsFlying`. Without the pair, `PfeDebugSettings.UnitMotor` would silently decide
            // whether a `fly="1"` NPC hovers or falls.
            if (Unit != null && Unit.IsFlyingUnit)
            {
                // The flyer brain runs its `control()` before this step and applies `forces()`'s cap
                // and deadzone itself, pre-thrust, in the oracle's order (Unit.as:1806-1809). Running
                // the brake here as well would decay the thrust a second time — and on this path it
                // also zeroed `dx` after the brain had assigned the exact value it wanted.
                if (Unit.ConsumeFlightBrakeAppliedByBrain())
                {
                    return;
                }

                // One seam, not two: the unit owns which maxSpeed/brake to resolve and how to apply
                // them, and this component only owns the velocity's storage. Writing the arithmetic out
                // here as well would be a second copy that could disagree with the motor-less path's.
                Vector2 braked = Unit.ApplyFlightBrakeToPixels(new Vector2(dx, dy), RateFramesPerStep);

                dx = braked.x;
                dy = braked.y;
                return;
            }

            // AS3 reads the tile under the unit's waist on every unit, every frame
            // (`loc.getAbsTile(X, Y - scY/4).grav`) and branches on its sign. A dash replaces the
            // whole gravity arm in the oracle (`forces()`'s `kdash_t` branch), so it wins over a lift
            // exactly as it wins over a fall.
            if (dashTimer <= 0f)
            {
                float tileGravity = ResolveTileGravity();

                if (tileGravity < 0f)
                {
                    ApplyLift(tileGravity);
                    return;
                }

                if (!isGrounded)
                {
                    // AS3 applies World.ddy once per 30 Hz frame, so accumulate proportionally to the
                    // frames this step covers. RateFramesPerStep is exactly 1f on the legacy path.
                    // Gravity only accelerates until World.maxdy (Unit.as:1962); an external impulse
                    // already faster than terminal is left alone rather than truncated.
                    if (dy > -maxSpeedY)
                    {
                        dy = Mathf.Max(-maxSpeedY,
                            dy - globalGravity * gravityMult * gravityScale * tileGravity * RateFramesPerStep);
                    }
                }
            }
        }

        /// <summary>
        /// AS3 <c>loc.getAbsTile(X, Y - scY / 4).grav</c> — the gravity multiplier of the tile under
        /// the unit's <b>lower body</b>, not under its feet.
        ///
        /// <para><b>Where the sample point comes from.</b> <c>UnitPlayer.as:767</c> and
        /// <c>Unit.as:1960</c> both probe a quarter of the body height above the feet
        /// (<c>Y</c> is the feet in the oracle, <c>scY</c> the body height). That offset is
        /// load-bearing for a lift shaft: the floor tile the player stands on is <i>outside</i> the
        /// area (an area is stamped bottom-up over the air it lifts, not over the floor), so a probe
        /// at the feet would read 1 and the player would never leave the ground.</para>
        ///
        /// <para><b>Missing tile answers 1, never 0.</b> 0 means "weightless" to the physics below,
        /// so an out-of-room or not-yet-filled tile returning 0 would silently switch gravity off for
        /// whatever is standing there. 1 is the field's own default and the only honest answer for
        /// "no data".</para>
        /// </summary>
        private float ResolveTileGravity()
        {
            if (currentRoom == null) return TileData.DefaultGravity;

            float sampleX = posX;
            float sampleY = posY + collisionHeight * 0.25f;

            int tileX = Mathf.FloorToInt((sampleX - roomWorldPixelX) / WorldConstants.TILE_SIZE + 0.01f);
            int tileY = Mathf.FloorToInt((sampleY - roomWorldPixelY) / WorldConstants.TILE_SIZE + 0.01f);

            TileData tile = currentRoom.GetTileAtCoord(new Vector2Int(tileX, tileY));
            return tile != null ? tile.gravityMultiplier : TileData.DefaultGravity;
        }

        /// <summary>
        /// AS3's negative-<c>grav</c> arm — a lift shaft pushing a unit <b>up</b>
        /// (<c>UnitPlayer.as:770-786</c>, <c>Unit.as:1962-1966</c>).
        ///
        /// <para><b>Why this cannot reuse the falling branch.</b> Three differences, and each one is
        /// visible in play:</para>
        /// <list type="bullet">
        /// <item><description><b>It applies while grounded.</b> The oracle integrates gravity
        /// unconditionally; the port's falling branch is gated on <c>!isGrounded</c> because a landed
        /// unit has no downward velocity to grow. A lift must push off the floor, so gating it the
        /// same way would leave a player standing in the shaft for ever.</description></item>
        /// <item><description><b>It is a rise, not a fall, so Unity's +Y is the direction.</b>
        /// <c>dy += World.ddy * grav</c> with <c>grav &lt; 0</c> in AS3's Y-down space is
        /// <c>dy += ddy * |grav|</c> in the port's Y-up one.</description></item>
        /// <item><description><b>It has its own terminal speed</b>: AS3 stops accelerating once
        /// <c>dy</c> passes <c>maxdy * grav</c>, i.e. at <c>maxdy * |grav|</c> upward. For the
        /// <c>-0.5</c> shafts that is 10 px/frame, half the motor's 20 px/frame clamp — without it the
        /// player would rise at twice the authored speed and overshoot the landing.</description></item>
        /// </list>
        ///
        /// <para><b>The locomotion's <c>gravityScale</c> is deliberately not applied.</b> That
        /// multiplier is the jump/fall tuning curve (<c>PlayerLocomotionController.ResolveGravityScale</c>)
        /// and AS3 has no counterpart inside this branch — folding it in would make the lift stronger
        /// while rising (1.8×) than at rest.</para>
        /// </summary>
        private void ApplyLift(float tileGravity)
        {
            float magnitude = -tileGravity;
            float terminal = maxSpeedY * magnitude;

            if (dy >= terminal) return;

            dy += globalGravity * gravityMult * magnitude * RateFramesPerStep;
            if (dy > terminal) dy = terminal;
        }

        /// <summary>
        /// Apply friction.
        /// From AS3: dx *= (1 - brake) when grounded
        /// </summary>
        private void ApplyFriction()
        {
            if (dashTimer > 0f)
            {
                return;
            }

            // AS3 Unit.as:1967-1990 — this damping is the `else` arm of the branch whose `isFly` arm
            // ApplyGravity already took, so a flyer must not take both. The flyer's damping is applied
            // there instead; running this as well would layer a ground/air decay on top of the oracle's
            // cap-and-deadzone and bleed the flight's thrust away.
            if (Unit != null && Unit.IsFlyingUnit)
            {
                return;
            }

            float friction = isGrounded ? groundFriction : airFriction;

            if (Mathf.Abs(desiredHorizontalSpeed) < 0.1f)
            {
                dx *= DecayOverStep(friction);
                if (Mathf.Abs(dx) < 0.1f) dx = 0;
            }
        }

        /// <summary>
        /// Move with tile collision detection.
        /// This is the core physics loop matching AS3 collision behavior.
        ///
        /// Strategy: Move X and Y separately, check collision after each.
        /// This prevents diagonal tunneling and gives correct wall sliding.
        /// </summary>
        private void MoveWithCollision()
        {
            // The tile collision walk. Its substep count is derived from the step's distance, so a
            // fast-moving unit pays this (and every prop query inside it) several times per step —
            // `phys.prop.crossedQuery`'s call count is the visible consequence.
            using (PFE.Core.Profiling.PfeProfiler.Region("motor.moveCollision",
                "physics: the motor's tile-collision walk, substepped by distance. Parents phys.prop.crossedQuery."))
            {
            if (currentRoom == null || currentRoom.tiles == null) return;

            bool ignoreTileCollision = Unit != null && Unit.ConsumeIgnoreTileCollisionForStep();

            // Read the support's carry from the PREVIOUS step, then clear it: this step's substeps will
            // record the support they end up on, for the next step to read. That one-step lag is the
            // oracle's — AS3's forces() reads `stayOsn.cdx` into `osndx` and then nulls `stayOsn`
            // (Unit.as:2013-2026), and checkShelf repopulates it during the run that follows.
            Vector2 carry = supportCarryPixels;
            supportCarryPixels = Vector2.zero;

            // dx/dy are canonical pixels per 30 Hz frame (AS3 maxdx=8, maxdy=20). Advance by the
            // number of canonical frames this step covers. Legacy is the 2x bug; sim is correct.
            //
            // The carry is added here rather than to dx/dy, because AS3 only ever uses it as a
            // temporary in the position update (`X += (dx + osndx) / param1`, :2063) and never writes
            // it back — folding it into dx would make it accumulate every step.
            float moveX = (dx + carry.x) * PositionFramesPerStep;
            float moveY = (dy + carry.y) * PositionFramesPerStep;

            if (ignoreTileCollision)
            {
                // `if(this.mater)` is false — bypass tile walls, ground and ladders for this step.
                posX += moveX;
                posY += moveY;
                isGrounded = false;
                isOnPlatform = false;
                return;
            }

            if (isOnLadder)
            {
                MoveOnLadder(moveY);
                return;
            }

            float maxDistance = Mathf.Max(Mathf.Abs(moveX), Mathf.Abs(moveY));
            int subSteps = TileCollisionMath.CalculateSubSteps(maxDistance, maxSubStepDistance);
            float stepMoveX = moveX / subSteps;
            float stepMoveY = moveY / subSteps;

            // AS3 divides the carry by the substep count as well: `checkShelf(dy / param1,
            // osndy / param1)` (Unit.as:2340). It is not a share of the movement — it is the second
            // argument of the landing test, which shifts BOTH ends of the window. Passing 0 here (what
            // this used to do, by not having the argument at all) leaves a rising platform's top above
            // the window, so the platform overtakes its rider and the rider falls through.
            float stepCarryY = carry.y * PositionFramesPerStep / subSteps;

            for (int i = 0; i < subSteps; i++)
            {
                MoveSingleStep(stepMoveX, stepMoveY, stepCarryY);
            }
            }
        }

        private void MoveOnLadder(float moveY)
        {
            float hw = Mathf.Min(collisionWidth * 0.5f, Mathf.Max(2f, ladderProbeHalfWidth));
            float hh = collisionHeight;
            int subSteps = TileCollisionMath.CalculateSubSteps(Mathf.Abs(moveY), maxSubStepDistance);
            float stepMoveY = moveY / subSteps;

            posX = activeLadderSnapX;
            isGrounded = false;
            isOnPlatform = false;

            for (int i = 0; i < subSteps; i++)
            {
                float targetY = posY + stepMoveY;

                if (stepMoveY > 0f && CheckCeilingCollisionAt(posX, targetY, hw, hh))
                {
                    dy = 0f;
                    hitCeiling = true;
                    posY = ResolveVerticalUp(posX, posY, targetY, hw, hh);
                    break;
                }

                // AS3 Unit.as:2597-2600 — a solid tile WINS over a stair: checkStairs() sets
                // isLaz = 0 and returns false on the phis >= 1 branch, before it ever tests
                // .stair. Solid ground therefore ends the climb even while a ladder contact is
                // still present. Exempting ladder contacts here let a unit descending a ladder
                // sink straight through the floor at the foot of it.
                if (stepMoveY < 0f && CheckGroundCollisionAt(posX, targetY, hw))
                {
                    dy = 0f;
                    posY = ResolveVerticalDown(posX, posY, targetY, hw);
                    isOnLadder = false;
                    isGrounded = true;
                    break;
                }

                posY = targetY;

                if (!TryGetLadderContactForCurrentIntent(out LadderContact ladderContact))
                {
                    isOnLadder = false;
                    break;
                }

                SnapToLadder(ladderContact);
            }
        }

        private void MoveSingleStep(float moveX, float moveY, float carryY)
        {
            float hw = collisionWidth * 0.5f;
            float hh = collisionHeight;

            // Use a small vertical inset for horizontal checks so that being
            // snapped flush against a ceiling doesn't register the ceiling
            // tile row as a wall collision (standard tile-physics margin).
            const float ceilingInset = 1f;
            float hhHorizontalCheck = hh - ceilingInset;

            float newX = posX + moveX;
            if (CheckTileCollisionAt(newX, posY, hw, hhHorizontalCheck))
            {
                // Two ways up, in the oracle's own order of cost. `porog` is the cheap one — at most
                // half a tile (20 px, UnitPlayer.as:2550) and only when the obstacle's top is inside
                // that allowance. The Up mantle (Unit.as:2108) is the full-tile one and needs the key.
                // AS3 runs the mantle BEFORE the wall loop and before the porog step-up; the order is
                // unobservable here because the two cannot both match the same geometry — a step
                // inside `porog` puts its top in the feet cell, not in the torso cell the mantle reads.
                if (!TryStepUp(newX, hw, hhHorizontalCheck) && !TrySqueezeUp(newX, hw))
                {
                    // AS3 `Unit.as:2069-2080` / `:2225` — `turnX = 1` on the left wall, `-1` on the
                    // right, and `dx = ±Math.abs(dx) * elast`. `elast` is 0 for every unit but a
                    // live bat, so this is the same dead stop it has always been for everyone else.
                    float elasticity = Unit != null ? Unit.WallElasticityValue : 0f;

                    if (moveX < 0f)
                    {
                        wallLeft = true;
                        Unit?.LatchTurnX(1);
                        Unit?.ApplyThrowWallImpact(UnitController.WallSideLeft, new Vector2(dx, dy));
                        dx = PFE.Systems.Physics.UnitFlyPhysics.WallBounceVelocityX(dx, leftWall: true, elasticity);
                    }
                    else if (moveX > 0f)
                    {
                        wallRight = true;
                        Unit?.LatchTurnX(-1);
                        Unit?.ApplyThrowWallImpact(UnitController.WallSideRight, new Vector2(dx, dy));
                        dx = PFE.Systems.Physics.UnitFlyPhysics.WallBounceVelocityX(dx, leftWall: false, elasticity);
                    }
                    else
                    {
                        dx = 0f;
                    }

                    newX = ResolveHorizontal(posX, newX, posY, hw, hhHorizontalCheck);
                    posX = newX;
                }
            }
            else
            {
                posX = newX;
            }

            float newY = posY + moveY;

            isGrounded = false;
            isOnPlatform = false;

            if (moveY <= 0f)
            {
                if (CheckGroundCollisionAt(posX, newY, hw))
                {
                    Unit?.ApplyThrowWallImpact(UnitController.WallSideFloor, new Vector2(dx, dy));
                    newY = ResolveVerticalDown(posX, posY, newY, hw);

                    // AS3 `Unit.as:2262` / `:2279` — a floor contact is `turnY = -1` in the oracle's
                    // down-positive space: the flyer's next `control()` turns its aiDy upward.
                    if (dy < 0f)
                    {
                        Unit?.LatchTurnY(-1);
                    }

                    dy = 0;
                    isGrounded = true;
                }
                else if (IsRestingOnSolidTile(hw, moveY, carryY))
                {
                    // ── THE RESTING FAST PATH ────────────────────────────────────────────────────
                    //
                    // A unit standing still on an ordinary solid tile has `posY` exactly on the floor's
                    // top edge, so `FloorToInt((y - origin) / 40)` in CheckGroundCollisionAt resolves to
                    // the AIR cell above the floor and the probe one line up returns false. Execution
                    // then fell into the shelf-prop scan below, which walks every shelf in the room —
                    // ~250 candidates — to discover that the thing under the feet is a tile.
                    //
                    // That is where the motor's cost went: 39,727 `motor.moveCollision` calls produced
                    // 31,855 `phys.prop.crossedQuery` calls (~80%), 2.59 ms/tick, ~75% of the motor lane.
                    //
                    // <b>Asking one pixel lower is the oracle's own order.</b> AS3's downward ground
                    // search runs the tile loop first and `checkShelf` last (Unit.as:2317-2340), and it
                    // does not run either of them when `dy == 0`: neither vertical branch of `run()`
                    // executes, so a unit at rest simply keeps its Y (Unit.as:2404-2434). This is the
                    // same answer by a cheaper route — and it is a tile answer, so a unit standing on a
                    // crate is unaffected: its feet are above the floor, the probe one pixel down is
                    // still air, and the prop scan runs exactly as before.
                    //
                    // <b>The exact set of props this skips, and why it is empty in practice.</b> At rest
                    // the crossing window is a single point: `TryFindPropCrossedThisStep` accepts
                    // `candidateTop &lt;= feetY` (feetY = the feet before the step) and
                    // `candidateTop &gt;= feetAfter`, and at rest those two are the same number. So the
                    // only prop the old code could ever register for a resting unit is one whose top
                    // equals its feet exactly. Since this arm has already established that the feet sit
                    // one pixel above a solid tile, that prop's top equals the TILE's top — which needs
                    // the prop buried exactly one tile into the floor. A prop standing on the floor has
                    // its top 40 px above it (`Top = position.y + SizeY`, and `position` is the bottom
                    // left), so authored props never land in that set. Recorded rather than guarded:
                    // a per-substep query to defend a float-exact burial would cost more than the scan
                    // it replaces, and would be untestable — there is no offline tile+prop fixture.
                    isGrounded = true;
                }
                else if (!CanFallThroughPlatformsNow
                    && TryLandOnShelfProp(posY, newY, carryY, out ObjectInstance prop, out float surfaceWorldPixelY))
                {
                    // A prop is a floor too — AS3 Unit.checkShelf (Unit.as:2713-2741). The tile check
                    // above wins when it hits, which is the oracle's order: the tile loop runs first
                    // (:2317-2330), checkShelf last (:2340).
                    //
                    // Gated on `throu` because the oracle gates it there: the whole downward ground
                    // search is `if(_loc5_ == 0 && !this.throu)` (:2334-2341) and `checkShelf` is the
                    // last arm of that search (:2338). A crate is a `shelf` exactly like a catwalk is
                    // (Unit.as:2578 tests `param1.shelf`, and `loc.objs` shelves are the prop form), so
                    // a unit that has asked to fall must not be caught by one on the way down.
                    newY = surfaceWorldPixelY;
                    dy = 0;
                    isGrounded = true;
                    RegisterSupportProp(prop);
                }
            }
            else if (dy < 0f
                && !CanFallThroughPlatformsNow
                && TryLandOnShelfProp(posY, newY, carryY, out ObjectInstance risingProp, out float risingSurfaceWorldPixelY))
            {
                // <b>The upward branch asks too — but only when the unit's own dy is still downward.</b>
                // AS3's structure is `if(dy + osndy < 0) { … if(dy > 0) checkShelf(…) else Y += … }`
                // (Unit.as:2404-2434). The nested `dy > 0` is the case that matters here: a rider on a
                // rising platform has a downward dy and a larger upward carry, so the net motion is up
                // but the platform is still allowed to catch it. In the port's y-up motor that is
                // `dy < 0` (gravity) inside a `moveY > 0` branch.
                //
                // Without this arm a rising platform is unbeatable: the rider's net move is upward, so
                // the landing test above is never asked, the platform rises by its full step while the
                // rider is carried by the previous one, and the gap grows until the feet are below the
                // platform top and nothing can see them any more. That is exactly the reported
                // "button-operated platforms cannot be stood on".
                newY = risingSurfaceWorldPixelY;
                dy = 0;
                isGrounded = true;
                RegisterSupportProp(risingProp);
            }
            else if (CheckCeilingCollisionAt(posX, newY, hw, hh))
            {
                Unit?.ApplyThrowWallImpact(UnitController.WallSideCeiling, new Vector2(dx, dy));

                // AS3 `Unit.as:2417` / `:2458` — a ceiling contact is `turnY = 1`: downward in the
                // oracle's space, which the bat reads as "bounce away from the ceiling". A wandering
                // bat turns that into its roost instead (UnitBat.as:237-242).
                if (dy > 0f)
                {
                    Unit?.LatchTurnY(1);
                }

                dy = 0;
                hitCeiling = true;
                newY = ResolveVerticalUp(posX, posY, newY, hw, hh);
            }

            posY = newY;

            if (!isGrounded && Mathf.Abs(dy) < 0.5f && CheckGroundCollisionAt(posX, posY - 1f, hw))
            {
                isGrounded = true;
            }
        }

        /// <summary>
        /// The motor's binding of <see cref="TileCollisionMath.IsRestingOnSolidTile"/>: supplies the live
        /// motor state and keeps the one side effect that matters.
        ///
        /// <para>The predicate lives in the math class so it can be executed offline — a
        /// <see cref="MonoBehaviour"/> cannot be constructed outside the Editor, and a hot-path decision
        /// that only the owner can run is a decision nobody has seen fail. <c>hitPlatform</c> is
        /// forwarded to <c>isOnPlatform</c> exactly as <see cref="CheckGroundCollisionAt"/> does it,
        /// because a catwalk's top edge is a cell boundary too and this path is the one that reaches it.</para>
        /// </summary>
        private bool IsRestingOnSolidTile(float hw, float moveY, float carryY)
        {
            bool resting = TileCollisionMath.IsRestingOnSolidTile(
                currentRoom, posX, posY, hw,
                roomWorldPixelX, roomWorldPixelY,
                platformThreshold,
                CanFallThroughPlatformsNow,
                moveY, carryY, dy,
                out bool hitPlatform);

            if (hitPlatform)
            {
                isOnPlatform = true;
            }

            return resting;
        }

        /// <summary>
        /// AS3 <c>Unit.checkShelf</c> (<c>Unit.as:2713-2741</c>) on the player's motor: the prop this
        /// substep's motion landed on, and the world pixel height of its top edge.
        ///
        /// <para><b>Why the motor uses the event form and <c>UnitController</c> uses the state form.</b>
        /// This method is called <i>inside</i> the substep, so it knows the step — the same position AS3
        /// is in when it calls <c>checkShelf(dy / param1, osndy / param1)</c> from <c>run()</c>
        /// (<c>:2340</c>). It therefore uses the oracle's own crossing test. <c>UnitController</c>
        /// resolves groundedness before its step and cannot, so it uses a step-up band instead. With a
        /// band here, a player whose feet are 8 px above a crate and who moves 1 px would be snapped
        /// <i>up</i> onto it. See <c>RoomObjectPhysicsLayer.TryFindPropCrossedThisStep</c>.</para>
        ///
        /// <para><b>Room-local vs world pixels.</b> The layer works in <b>room-local</b> pixels
        /// (<c>ObjectInstance.position</c> and <c>GetApproximateBounds()</c>), the motor works in
        /// <b>world</b> pixels (<c>posX</c>/<c>posY</c>). <c>roomWorldPixelX/Y</c> is the origin, so it is
        /// <b>subtracted</b> on the way in and added back on the way out — the exact conversion
        /// <c>UnitCheckShelfMath.FeetWorldPixelY</c> exists to name. Getting the sign wrong here is
        /// invisible in a room at land position (0,0) and displaces every crate in any other room.</para>
        /// </summary>
        /// <param name="feetBeforeWorldPixelY">The feet before this substep, world pixels.</param>
        /// <param name="feetAfterWorldPixelY">The feet after this substep, world pixels.</param>
        /// <param name="carryWorldPixelY">
        /// This substep's share of the support's displacement — AS3's <c>osndy / param1</c>, the second
        /// argument of <c>checkShelf</c> (<c>Unit.as:2340</c>). It shifts the upper end of the crossing
        /// window, which is the only way a rising platform catches the feet it has just left behind.
        /// Zero for a unit with no support, which reproduces the old test exactly.
        /// </param>
        /// <param name="support">The prop landed on, or null.</param>
        /// <param name="surfaceWorldPixelY">The support's top edge, world pixels.</param>
        private bool TryLandOnShelfProp(
            float feetBeforeWorldPixelY,
            float feetAfterWorldPixelY,
            float carryWorldPixelY,
            out ObjectInstance support,
            out float surfaceWorldPixelY)
        {
            support = null;
            surfaceWorldPixelY = 0f;

            if (currentRoom == null)
            {
                return false;
            }

            // Not null-checked: RoomInstance.ObjectPhysicsLayer lazily creates the layer, so it can
            // never be null. A guard here would be dead code, and a dead guard is how this port ended up
            // with a filter test that had been removed while the gate that read it had not.
            RoomObjectPhysicsLayer layer = currentRoom.ObjectPhysicsLayer;

            float halfWidth = collisionWidth * 0.5f;

            Rect feetBeforeRoomLocal = new Rect(
                posX - halfWidth - roomWorldPixelX,
                feetBeforeWorldPixelY - roomWorldPixelY,
                collisionWidth,
                collisionHeight);

            if (!layer.TryFindPropCrossedThisStep(
                    feetBeforeRoomLocal,
                    feetAfterWorldPixelY - roomWorldPixelY,
                    out support,
                    out float surfaceRoomLocalY,
                    carryWorldPixelY))
            {
                support = null;
                return false;
            }

            surfaceWorldPixelY = UnitCheckShelfMath.FeetWorldPixelY(surfaceRoomLocalY, roomWorldPixelY);
            return true;
        }

        /// <summary>
        /// Record the prop the player is now standing on: its last-tick displacement (to carry the
        /// player with it) and, if it has not settled, a share of the player's landing speed.
        ///
        /// <para>AS3 <c>Unit.as:2014-2026</c> for the carry and <c>:2734-2737</c> for the push. Both are
        /// keyed off the support's own state rather than a "just landed" flag: the carry is refused when
        /// the support moved more than 10 px in one tick (<c>:2016</c>, so a shoved crate stops being a
        /// floor), and the push happens only while the support is <c>!stay</c>, i.e. still settling — so
        /// a player standing on a settled crate pushes nothing, and one standing on a crate still
        /// falling into place keeps pressing it down until it settles. That gate does the work a latch
        /// would, and it is the oracle's own.</para>
        ///
        /// <para><c>_loc4_.fixPlav = false</c> (<c>:2737</c>) has no port counterpart — <c>fixPlav</c> is
        /// the buoyancy-equilibrium latch (<c>Box.as:28</c>, <c>:625-628</c>) and this port has no
        /// buoyancy state machine to clear. Recorded rather than invented.</para>
        /// </summary>
        private void RegisterSupportProp(ObjectInstance prop)
        {
            supportCarryPixels = Vector2.zero;

            MapObjectDynamicStateData state = prop.runtimeState?.dynamicState;
            if (state == null)
            {
                return;
            }

            if (UnitCheckShelfMath.IsSupportStillCarrying(state.cdx, state.cdy))
            {
                supportCarryPixels = new Vector2(state.cdx, state.cdy);
            }

            if (state.stay)
            {
                return;
            }

            // `dy` is px per 30 Hz frame — AS3's own unit, so the conversion to the prop layer's
            // px/second is a plain multiply. Negated because the port's dy is positive upward and the
            // share is defined as a DOWNWARD speed.
            float sharePixelsPerSecond = UnitCheckShelfMath.MomentumShareDownwardPixelsPerSecond(
                -dy * SimClock.CanonicalTicksPerSecond,
                Unit != null && Unit.Stats != null ? Unit.Stats.Massa : 0f,
                prop.GetAs3Massa());

            state.velocity = UnitCheckShelfMath.SupportVelocityAfterLanding(
                state.velocity, sharePixelsPerSecond);
        }

        private void UpdateColliderProfile()
        {
            if (standingCollisionHeight <= 0f)
            {
                standingCollisionHeight = collisionHeight;
            }

            if (resolvedCrouchedCollisionHeight <= 0f)
            {
                resolvedCrouchedCollisionHeight = ResolveCrouchedCollisionHeight();
            }

            float hw = collisionWidth * 0.5f;
            bool standingBlocked = HasSolidOverlapAt(posX, posY, hw, standingCollisionHeight);

            if (standingBlocked)
            {
                collisionHeight = resolvedCrouchedCollisionHeight;
                isCrouching = true;
                return;
            }

            if (wantsToCrouch)
            {
                collisionHeight = resolvedCrouchedCollisionHeight;
                isCrouching = true;
                return;
            }

            if (!isCrouching)
            {
                collisionHeight = standingCollisionHeight;
                return;
            }

            if (!HasSolidOverlapAt(posX, posY, hw, standingCollisionHeight))
            {
                collisionHeight = standingCollisionHeight;
                isCrouching = false;
            }
            else
            {
                collisionHeight = resolvedCrouchedCollisionHeight;
                isCrouching = true;
            }
        }

        private float ResolveCrouchedCollisionHeight()
        {
            if (crouchedCollisionHeight > 0f)
            {
                return Mathf.Min(crouchedCollisionHeight, standingCollisionHeight > 0f ? standingCollisionHeight : collisionHeight);
            }

            UnitController unitController = GetComponent<UnitController>();
            if (unitController != null && unitController.Stats != null && unitController.Stats.sitHeight > 0f)
            {
                return Mathf.Min(unitController.Stats.sitHeight * UNIT_TO_PIX, standingCollisionHeight > 0f ? standingCollisionHeight : collisionHeight);
            }

            return Mathf.Max(standingCollisionHeight * 0.65f, 12f);
        }

        /// <summary>
        /// AS3's step-up, at the oracle's own rule: the obstacle's <b>top</b> decides, not a search
        /// up the cell.
        ///
        /// <para><b>What this replaced.</b> A loop that raised the body one pixel at a time and
        /// accepted the first height where the horizontal probe was clear <i>and</i>
        /// <c>CheckGroundCollisionAt</c> said ground. That only ever terminated correctly because the
        /// ground probe classified by grid row, so any y inside the obstacle's row counted — the loop
        /// effectively searched for "the row above the obstacle" and then left the unit floating at
        /// whatever pixel it stopped on. With tiles that have a real solid box (a
        /// <c>heightLevel &gt; 0</c> tile's top is a quarter cell below its cell boundary) that
        /// search has no correct answer at all: the only y that is both clear and ground is exactly
        /// <c>tile.SolidTopY</c>, which is what <see cref="TileCollisionMath.TryStepUp"/> returns.</para>
        ///
        /// <para>AS3 <c>Unit.as:2131</c> (leftward) / <c>:2208</c> (rightward):
        /// <c>if (Y2 - tile.phY1 &lt;= (stay ? porog : porog_jump) &amp;&amp; !collisionAll(±20,
        /// tile.phY1 - Y2)) Y = tile.phY1;</c>.</para>
        /// </summary>
        private bool TryStepUp(float attemptedX, float hw, float hh)
        {
            float allowance = ResolveStepUpAllowancePixels();
            if (allowance <= 0f)
            {
                return false;
            }

            float moveX = attemptedX - posX;
            if (!TileCollisionMath.TryStepUp(
                    currentRoom, posX, posY, hw, hh, moveX, allowance,
                    roomWorldPixelX, roomWorldPixelY, out float steppedFeetY))
            {
                return false;
            }

            posX = attemptedX;
            posY = steppedFeetY;
            isGrounded = true;
            return true;
        }

        /// <summary>
        /// AS3's <b>Up mantle</b> — <c>Unit.as:2108-2118</c> (leftward) / <c>:2185-2195</c>
        /// (rightward). Holding Up while walking into a one-tile-high ledge lifts the unit onto it;
        /// the crouch that follows is <see cref="UpdateColliderProfile"/>'s decision, not this
        /// method's.
        ///
        /// <para><b>What was missing.</b> Everything except the lift. The port could already shrink
        /// the box on demand, already kept it shrunk under a low ceiling (<c>HasSolidOverlapAt</c> at
        /// standing height is exactly the oracle's <c>unsit()</c> → <c>collisionAll()</c> →
        /// <c>sit(true)</c> round-trip, <c>Unit.as:2532-2538</c>), and already had the 30 px
        /// <c>sitHeight</c> that fits a 40 px cell. What it did not have was the one-tile climb:
        /// <c>porog</c> is 20 px while walking, so a full-tile ledge simply stopped the player, and
        /// there was no path in the motor that read the Up key at all.</para>
        ///
        /// <para><b>Where it deliberately differs from the oracle.</b> AS3 probes the column at the
        /// body's <i>current</i> edge (<c>X1</c>/<c>X2</c>), which only lands in the ledge's cell when
        /// the body is overlapping it by a fraction of a pixel. The port probes the column at the
        /// <i>attempted</i> edge — the cell being walked into. That is the same cell when the unit is
        /// flush against the ledge and the only cell that can hold it when the sub-step overshoots,
        /// so the mechanic fires where the oracle's does and does not depend on float rounding. The
        /// cost is that the box is no longer guaranteed clear where the oracle's was, which is why
        /// <see cref="CheckTileCollisionAt"/> is run at the destination: a refusal here means "no
        /// mantle", never "teleported into a wall".</para>
        /// </summary>
        /// <param name="attemptedX">Where the horizontal sub-step wanted to put the unit.</param>
        /// <param name="hw">Half-width, for the destination-box check.</param>
        private bool TrySqueezeUp(float attemptedX, float hw)
        {
            if (currentRoom == null)
            {
                return false;
            }

            float moveX = attemptedX - posX;
            if (Mathf.Abs(moveX) < 0.001f)
            {
                return false;
            }

            // AS3 `floor(Y1 / tileY)` with Y1 = Y - scY. The STANDING height, never the current one:
            // the oracle's `scY` is `stayY` here because `!isSit` is one of the arm's gates.
            float standingHeight = standingCollisionHeight > 0f ? standingCollisionHeight : collisionHeight;
            if (standingHeight <= 0f)
            {
                return false;
            }

            float tileSize = WorldConstants.TILE_SIZE;
            int column = Mathf.FloorToInt(
                (attemptedX + Mathf.Sign(moveX) * hw - roomWorldPixelX) / tileSize);
            int headRow = CrouchSqueezeUpMath.HeadRow(posY, standingHeight, roomWorldPixelY, tileSize);
            int torsoRow = CrouchSqueezeUpMath.TorsoRow(headRow);

            TileData headTile = currentRoom.GetTileAtCoord(new Vector2Int(column, headRow));
            TileData torsoTile = currentRoom.GetTileAtCoord(new Vector2Int(column, torsoRow));

            // AS3 `phis == 0 || phis == 3`. The decoder collapses 1, 2 and 3 into Wall, and a phis 3
            // ghost wall is never created at runtime (RoomCollisionTileGrid passes `ghostWall: false`),
            // so `!= Wall` is the port's `phis == 0` — the conservative direction: a phis 3 cell that
            // the oracle reads as open reads as closed here, and the mantle declines instead of
            // firing somewhere it should not.
            bool headRowOpen = headTile == null || headTile.physicsType != TilePhysicsType.Wall;

            // AS3 `phis != 0 && phis != 3` — the torso cell must be a real wall, and `zForm == 0`
            // (the port's `heightLevel`) so that its `phY1` is the top of the cell and not a
            // quarter-step down inside it.
            bool torsoRowSolid = torsoTile != null && torsoTile.physicsType == TilePhysicsType.Wall;
            bool torsoRowUnraised = torsoTile != null && torsoTile.heightLevel == 0;

            if (!CrouchSqueezeUpMath.ShouldSqueezeUp(
                    upHeld, isCrouching, isGrounded, headRowOpen, torsoRowSolid, torsoRowUnraised))
            {
                return false;
            }

            // AS3 `Y = Y2 = _loc3_.phY1` — the torso cell's top surface. `SolidTopY` is room-local
            // (GetBounds() is, and HasSolidOverlapAt adds the origin the same way).
            float targetFeetY = torsoTile.SolidTopY + roomWorldPixelY;
            if (!CrouchSqueezeUpMath.LiftsUpward(posY, targetFeetY))
            {
                return false;
            }

            float crouchedHeight = resolvedCrouchedCollisionHeight > 0f
                ? resolvedCrouchedCollisionHeight
                : ResolveCrouchedCollisionHeight();

            if (CheckTileCollisionAt(attemptedX, targetFeetY, hw, crouchedHeight))
            {
                return false;
            }

            posX = attemptedX;
            posY = targetFeetY;
            isGrounded = true;
            return true;
        }

        /// <summary>
        /// The step-up allowance for this step, in pixels — AS3 <c>stay ? porog : porog_jump</c>
        /// (<c>Unit.as:2131</c>).
        ///
        /// <para><b>The player's values are not the generic unit's.</b> A generic unit gets a flat
        /// <c>porog = 10</c> / <c>porog_jump = 4</c> (<c>Unit.as:278-279</c>); the player gets
        /// <b>0 standing and 20 while a walk key is held</b>, and 10 airborne while running or holding
        /// Up (<c>UnitPlayer.as:2530-2569</c>). 20 px is <i>half a tile</i>, and that is the whole
        /// reason the original can walk up a <c>zForm</c> 2 step: <c>zForm</c> levels are 10 px apart,
        /// so a quarter-tile step needs 10 and a half-tile step needs 20.</para>
        ///
        /// <para><c>stepUpThreshold</c> is kept as a floor on the walking value rather than replaced,
        /// so a prefab that tuned it still has an effect.</para>
        /// </summary>
        private float ResolveStepUpAllowancePixels()
        {
            if (!isGrounded || dy > 0.1f)
            {
                return stepUpThresholdWhileAirborne;
            }

            if (Mathf.Abs(desiredHorizontalSpeed) > 0.01f)
            {
                return Mathf.Max(stepUpThreshold, stepUpThresholdWalking);
            }

            return stepUpThresholdIdle;
        }

        private void UpdateLadderState()
        {
            if (dashTimer > 0f)
            {
                isOnLadder = false;
                activeLadderDirection = 0;
                return;
            }

            bool climbUpPressed = ladderInputY > 0.5f;
            bool climbDownPressed = ladderInputY < -0.5f;
            bool hasLadderContact = TryGetLadderContactForCurrentIntent(out LadderContact ladderContact);

            if (isOnLadder)
            {
                // Horizontal input does NOT release a ladder, and this used to try: the second clause
                // was `desiredHorizontalSpeed > 0.1 && !wantsToUseLadder`, which can never be true —
                // the locomotion controller answers 0 for its target speed while `IsOnLadder`
                // (`PlayerLocomotionController.ResolveTargetHorizontalSpeed`), so the arm was dead and
                // read as if walking off a ladder were supported. It is not, in the oracle either:
                // `run()` skips its whole horizontal block while `isLaz`
                // (`if(!this.isLaz) { X += (dx + osndx) / param1; … }`, `Unit.as:2061`). A ladder is
                // left by a failed probe, by a jump (`:2942`), or by `runForever` / a quake.
                if (!hasLadderContact)
                {
                    isOnLadder = false;
                    activeLadderDirection = 0;
                    return;
                }

                SnapToLadder(ladderContact);
                isGrounded = false;
                isOnPlatform = false;
                return;
            }

            // ── The two entry arms are NOT symmetric, and the asymmetry is the whole mechanic. ─────
            //
            // AS3 `UnitPlayer.control()` has one arm per key and they are gated differently:
            //
            //   Up   `if(!isSit && !isFly && keyBeUp && ...) { if(checkStairs()) { dy = -lazSpeed; } }`
            //        (`:2933`) — NOT gated on `stay`, so a unit may grab a staircase out of the air.
            //   Down `if(stay && diagon == 0 && ...) { if(checkStairs(2)) { dy = lazSpeed; throu = true; } }`
            //        (`:2839`) — gated on `stay`, plus two `stayPhis == 2` sideways probes
            //        (`:2847,:2853`); the only other way in is already being on the ladder
            //        (`else if(isLaz)`, `:2864`), which is the branch above.
            //
            // The port used to accept EITHER key from any state. That made Down an entry from the air,
            // so the tick after a jump off a staircase re-attached to it — `wantsToUseLadder` is still
            // true while the key is held — and the jump was swallowed. The visible result was a unit
            // that could not let go of a staircase it was climbing, in either direction. AS3 releases
            // on `keyJump && !keyBeUp` (`:2942`) and then has no airborne Down arm to catch it again.
            if (!wantsToUseLadder)
            {
                return;
            }

            if (climbUpPressed)
            {
                if (!hasLadderContact)
                {
                    return;
                }
            }
            else if (climbDownPressed)
            {
                if (!isGrounded)
                {
                    return;
                }

                if (!hasLadderContact && !TryGetLadderDescentEntry(out ladderContact))
                {
                    return;
                }
            }
            else
            {
                return;
            }

            isOnLadder = true;
            isGrounded = false;
            isOnPlatform = false;
            wantsToCrouch = false;
            dx = 0f;
            dy = 0f;
            SnapToLadder(ladderContact);
        }

        private void RefreshLadderAttachment()
        {
            if (!isOnLadder)
            {
                return;
            }

            if (TryGetLadderContactForCurrentIntent(out LadderContact ladderContact))
            {
                SnapToLadder(ladderContact);
                isGrounded = false;
                isOnPlatform = false;
                return;
            }

            isOnLadder = false;
            activeLadderDirection = 0;
        }

        /// <summary>
        /// AS3 <c>Unit.checkStairs(param1, param2)</c> (<c>Unit.as:2585-2625</c>) as the motor's
        /// intent-shaped form.
        ///
        /// <para><b>It is a ONE-POINT probe, and the offset is the whole mechanic.</b> The oracle
        /// samples the single cell containing <c>(X + param2, Y + param1)</c>:
        /// <c>checkStairs()</c> is <c>param1 = -1</c> — <b>one pixel above the feet</b> — and is what
        /// <c>keyBeUp</c> calls, while <c>checkStairs(2)</c> is <b>two pixels below the feet</b> and
        /// is what <c>keySit</c> calls. A climb therefore only continues while the cell the feet are
        /// entering is itself a ladder.</para>
        ///
        /// <para><b>This used to scan the whole body plus a tile above and below</b>, which is a
        /// different question with a visible answer: a ladder tile anywhere under the body kept the
        /// attachment alive, so the climb did not stop when the feet left the topmost ladder row but
        /// roughly a body-height later — the unit hung in the air above the ladder, and pressing Up
        /// there re-attached it to the tile below, so it hovered instead of finishing the climb.</para>
        ///
        /// <para><b>AS3's Y runs down, this motor's runs up</b>, so the oracle's offsets mirror:
        /// <c>Y - 1</c> becomes <c>posY + 1</c> and <c>Y + 2</c> becomes <c>posY - 2</c>. The probe X
        /// is the body centre, exactly as in the oracle (the tile containing <c>X</c>), not a span
        /// across the body — a ladder the unit merely grazes with a shoulder is not one it is on.</para>
        ///
        /// <para><b>No vertical input keeps the attachment.</b> AS3 does not call
        /// <c>checkStairs</c> at all while neither key is held, so <c>isLaz</c> simply persists and
        /// the unit hangs on the rungs; re-deriving contact here would make a hanging unit fall off
        /// the ladder it is holding.</para>
        /// </summary>
        private bool TryGetLadderContactForCurrentIntent(out LadderContact ladderContact)
        {
            if (ladderInputY > 0.5f)
            {
                // AS3 `checkStairs()` — (X, Y - 1), one pixel above the feet.
                return TryProbeLadderCell(posY + LadderProbeAboveFeetPixels, out ladderContact);
            }

            if (ladderInputY < -0.5f)
            {
                // AS3 `checkStairs(2)` — (X, Y + 2), two pixels below the feet.
                return TryProbeLadderCell(posY - LadderProbeBelowFeetPixels, out ladderContact);
            }

            if (isOnLadder && activeLadderDirection != 0)
            {
                ladderContact = new LadderContact(default, activeLadderDirection, activeLadderSnapX);
                return true;
            }

            ladderContact = default;
            return false;
        }

        /// <summary>
        /// AS3's two <b>sideways</b> descend probes, <c>checkStairs(2, ±20 * storona)</c>
        /// (<c>UnitPlayer.as:2847,2853</c>), gated on <c>stayPhis == 2</c>.
        ///
        /// <para><b>What this is for.</b> Standing on a one-way ledge — a catwalk, or the shelf the
        /// decoder promotes a staircase's top cell to (<c>TileDecoder.ApplyLegacyStairPlacementRules</c>)
        /// — the own-column probe reads the ledge itself, which is a <c>shelf</c> or a wall and never a
        /// staircase. So the unit's own column can never start a descent from there. The staircase that
        /// leads down is <i>beside</i> the ledge, one probe-width away, and the oracle finds it with
        /// these two calls. Without them the ledge is a solid floor you cannot drop through, which is
        /// the reported symptom.</para>
        ///
        /// <para><b>Why <c>stayPhis == 2</c> and not "any ground".</b> AS3 distinguishes the support by
        /// the tile it stands on: <c>stayPhis = 1</c> for a solid top, <c>2</c> for a <c>shelf</c>
        /// (<c>Unit.as:2314-2326</c>). A solid ledge does <i>not</i> get these probes — there you crouch
        /// (<c>stayPhis == 1 &amp;&amp; downp == 1</c>) and walk off the edge instead. This motor's
        /// <see cref="isOnPlatform"/> is the same distinction: it is set by the ground query exactly when
        /// the support it found was a one-way platform, not a solid tile.</para>
        ///
        /// <para><b>Behind first, then ahead</b> — the oracle's order (<c>-20 * storona</c> before
        /// <c>+20 * storona</c>), and <c>storona</c> is the facing, so a unit pressed against a
        /// staircase on one side never prefers the other.</para>
        /// </summary>
        private bool TryGetLadderDescentEntry(out LadderContact ladderContact)
        {
            ladderContact = default;

            if (!isOnPlatform)
            {
                return false;
            }

            float probeY = posY - LadderProbeBelowFeetPixels;
            if (TryProbeLadderCellAt(posX - LadderSideProbePixels * facingDirection, probeY, out ladderContact))
            {
                return true;
            }

            return TryProbeLadderCellAt(posX + LadderSideProbePixels * facingDirection, probeY, out ladderContact);
        }

        /// <summary>
        /// AS3 <c>checkStairs</c>'s body: read the ONE cell containing
        /// <paramref name="probeY"/> in the unit's own column, and answer whether it is a climbable
        /// ladder.
        ///
        /// <para><b>A solid cell wins over a ladder.</b> The oracle's first branch is
        /// <c>if(space[x][y].phis &gt;= 1) { isLaz = 0; return false; }</c> — it runs <i>before</i>
        /// the <c>.stair</c> test, so a wall that carries stair metadata is still a wall. The port's
        /// <see cref="TileData.IsClimbableLadder"/> does not encode that, hence the explicit
        /// <see cref="TilePhysicsType.Wall"/> guard.</para>
        /// </summary>
        private bool TryProbeLadderCell(float probeY, out LadderContact ladderContact)
        {
            return TryProbeLadderCellAt(posX, probeY, out ladderContact);
        }

        /// <summary>
        /// <see cref="TryProbeLadderCell"/> with the probe column given explicitly — AS3
        /// <c>checkStairs</c>'s second parameter (<c>UnitPlayer.as:2847,2853</c>). The oracle's
        /// <c>Math.floor((X + param2) / Tile.tileX)</c> is the general form; passing <c>posX</c>
        /// reproduces the <c>param2 = 0</c> call exactly.
        /// </summary>
        private bool TryProbeLadderCellAt(float probeX, float probeY, out LadderContact ladderContact)
        {
            ladderContact = default;
            if (currentRoom == null || currentRoom.tiles == null)
            {
                return false;
            }

            int tx = Mathf.FloorToInt((probeX - roomWorldPixelX) / WorldConstants.TILE_SIZE);
            int ty = Mathf.FloorToInt((probeY - roomWorldPixelY) / WorldConstants.TILE_SIZE);

            TileData tile = currentRoom.GetTileAtCoord(new Vector2Int(tx, ty));
            if (tile == null || tile.physicsType == TilePhysicsType.Wall)
            {
                return false;
            }

            if (!tile.IsClimbableLadder())
            {
                return false;
            }

            ladderContact = new LadderContact(
                new Vector2Int(tx, ty), tile.stairType, ComputeLadderSnapX(tx, tile.stairType));
            return true;
        }

        /// <summary>
        /// The <b>spawn / room-transition</b> query: "is this body standing in a ladder column at
        /// all?" — a body-shaped scan that picks the nearest ladder cell.
        ///
        /// <para><b>This is deliberately NOT the climb rule.</b> A unit arriving through a door is
        /// placed by data, not by its own movement, so there is no intent to shape the question and
        /// a forgiving scan is the right one: the alternative is a player who was mid-climb losing
        /// the ladder on a room transition and dropping. The climb itself is
        /// <see cref="TryGetLadderContactForCurrentIntent"/>, which is AS3's one-point
        /// <c>checkStairs</c>. Keeping the two apart matters — this scan is what used to answer the
        /// climb question, and answering it with a body-shaped test is what let a unit keep climbing
        /// a body-height past the top of the ladder.</para>
        /// </summary>
        private bool TryGetLadderContactAt(float x, float y, float hh, out LadderContact ladderContact)
        {
            ladderContact = default;
            if (currentRoom == null || currentRoom.tiles == null)
            {
                return false;
            }

            float hw = collisionWidth * 0.5f;
            int tileLeft = Mathf.FloorToInt((x - hw - roomWorldPixelX) / WorldConstants.TILE_SIZE);
            int tileRight = Mathf.FloorToInt((x + hw - roomWorldPixelX) / WorldConstants.TILE_SIZE);
            int tileBottom = Mathf.FloorToInt((y - roomWorldPixelY) / WorldConstants.TILE_SIZE) - 1;
            int tileTop = Mathf.FloorToInt((y + hh - roomWorldPixelY) / WorldConstants.TILE_SIZE) + 1;

            float bestDistance = float.MaxValue;
            bool found = false;

            for (int tx = tileLeft; tx <= tileRight; tx++)
            {
                for (int ty = tileBottom; ty <= tileTop; ty++)
                {
                    TileData tile = currentRoom.GetTileAtCoord(new Vector2Int(tx, ty));
                    if (tile == null || !tile.IsClimbableLadder())
                    {
                        continue;
                    }

                    float snapX = ComputeLadderSnapX(tx, tile.stairType);
                    float distance = Mathf.Abs(x - snapX);
                    if (activeLadderDirection != 0 && tile.stairType != activeLadderDirection)
                    {
                        distance += WorldConstants.TILE_SIZE;
                    }

                    if (distance >= bestDistance)
                    {
                        continue;
                    }

                    bestDistance = distance;
                    ladderContact = new LadderContact(new Vector2Int(tx, ty), tile.stairType, snapX);
                    found = true;
                }
            }

            return found;
        }

        private float ComputeLadderSnapX(int tileX, int stairDirection)
        {
            float tileLeft = roomWorldPixelX + tileX * WorldConstants.TILE_SIZE;
            float tileRight = tileLeft + WorldConstants.TILE_SIZE;
            float halfWidth = collisionWidth * 0.5f;
            return stairDirection < 0
                ? tileLeft + halfWidth
                : tileRight - halfWidth;
        }

        private void SnapToLadder(LadderContact ladderContact)
        {
            activeLadderDirection = ladderContact.Direction;
            activeLadderSnapX = ladderContact.SnapX;
            posX = Mathf.MoveTowards(posX, activeLadderSnapX, Mathf.Max(1f, maxSubStepDistance));
        }

        private bool HasSolidOverlapAt(float x, float y, float hw, float hh)
        {
            return TileCollisionMath.HasSolidOverlapAt(currentRoom, x, y, hw, hh, roomWorldPixelX, roomWorldPixelY);
        }

        /// <summary>
        /// Check if position collides with solid tiles.
        /// Bounds: center at (x, y + hh/2), size (hw*2, hh)
        /// Converts world pixel coordinates to room-local tile coordinates.
        /// </summary>
        private bool CheckTileCollisionAt(float x, float y, float hw, float hh)
        {
            return TileCollisionMath.CheckTileCollisionAt(currentRoom, x, y, hw, hh, roomWorldPixelX, roomWorldPixelY);
        }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) as this motor sees it: whether a one-way surface
        /// is not ground right now. Four triggers, one flag — holding Down (<c>ctr.keySit</c>), a live
        /// drop pulse (the player's double-tap, which needs a lifetime longer than the one frame the
        /// input buffer lives), the level a brain holds (the zombie's "the target is below me"), and
        /// sliding down a ladder.
        ///
        /// <para><b>One definition, two readers.</b> Both the tile ground search
        /// (<see cref="CheckGroundCollisionAt"/>) and the shelf-<b>prop</b> landing in
        /// <see cref="MoveSingleStep"/> consult this, because the oracle's single flag does both jobs: it
        /// makes a <c>shelf</c> tile return "no collision" (<c>Unit.as:2578</c>) <i>and</i> it gates the
        /// whole downward ground search, <c>checkShelf</c> included (<c>:2338-2341</c>,
        /// <c>if(_loc5_ == 0 &amp;&amp; !this.throu)</c>). Two copies of this expression is how a crate
        /// would stay a floor for a unit that had asked to fall.</para>
        /// </summary>
        private bool CanFallThroughPlatformsNow => inputDown ||
            platformDropTimer > 0f ||
            dropThroughPlatforms ||
            (isOnLadder && ladderInputY < -0.1f) ||
            (Unit != null && Unit.ThrowTicks > 0);

        /// <summary>
        /// Check ground collision (walls and platforms below feet).
        /// Converts world pixel coordinates to room-local tile coordinates.
        /// </summary>
        private bool CheckGroundCollisionAt(float x, float y, float hw)
        {
            bool canFallThrough = CanFallThroughPlatformsNow;

            bool hitPlatform;
            bool hit = TileCollisionMath.CheckGroundCollisionAt(
                currentRoom, x, y, hw,
                roomWorldPixelX, roomWorldPixelY,
                platformThreshold,
                canFallThrough,
                out hitPlatform);

            if (hitPlatform)
            {
                isOnPlatform = true;
            }

            return hit;
        }

        private void StartPlatformDropThrough()
        {
            platformDropTimer = Mathf.Max(platformDropTimer, platformDropDurationSeconds);

            // Guarded by `isOnPlatform`, not `isGrounded`. The nudge's job is to break contact with a
            // ONE-WAY surface — AS3's `shelf` — and `isOnPlatform` is set by the ground query itself
            // (CheckGroundCollisionAt) exactly when the support it found was one. `isGrounded` is also
            // true on a solid floor, and a unit standing there has nothing to drop off: the nudge would
            // write `posY -= 1f` and 2 px/frame of downward velocity on a path that has no business
            // writing either. The wall branch of the ground query puts it straight back, so it is
            // invisible — which is exactly why it would go unnoticed for as long as it existed.
            //
            // A unit resting on a shelf PROP is `isGrounded` and NOT `isOnPlatform`, and it still drops:
            // through the level, and through the gated prop landing in MoveSingleStep. Nothing depends on
            // this nudge to leave a crate.
            if (isOnPlatform)
            {
                dy = Mathf.Min(dy, -2f);
                posY -= 1f;
                isGrounded = false;
                isOnPlatform = false;
            }
        }

        /// <summary>
        /// Check ceiling collision above head.
        /// Converts world pixel coordinates to room-local tile coordinates.
        /// </summary>
        private bool CheckCeilingCollisionAt(float x, float y, float hw, float hh)
        {
            return TileCollisionMath.CheckCeilingCollisionAt(currentRoom, x, y, hw, hh, roomWorldPixelX, roomWorldPixelY, isOnLadder);
        }

        /// <summary>
        /// Resolve horizontal collision by binary searching for valid X.
        /// </summary>
        private float ResolveHorizontal(float fromX, float toX, float y, float hw, float hh)
        {
            return TileCollisionMath.ResolveHorizontal(currentRoom, fromX, toX, y, hw, hh, roomWorldPixelX, roomWorldPixelY);
        }

        /// <summary>
        /// Resolve downward collision - snap to ground surface.
        /// Converts world pixel coordinates to room-local tile coordinates.
        /// </summary>
        private float ResolveVerticalDown(float x, float fromY, float toY, float hw)
        {
            return TileCollisionMath.ResolveVerticalDown(currentRoom, x, fromY, toY, hw, roomWorldPixelX, roomWorldPixelY);
        }

        /// <summary>
        /// Resolve upward collision - snap below ceiling.
        /// Converts world pixel coordinates to room-local tile coordinates.
        /// </summary>
        private float ResolveVerticalUp(float x, float fromY, float toY, float hw, float hh)
        {
            return TileCollisionMath.ResolveVerticalUp(currentRoom, x, fromY, toY, hw, hh, roomWorldPixelX, roomWorldPixelY);
        }

        /// <summary>
        /// Check if currently in water using two-height sampling (AS3: Unit.checkWater()).
        /// 25% of sprite height → partial submersion (isInWater / wading).
        /// 75% of sprite height → full submersion (isFullySubmerged / isPlav).
        /// </summary>
        private void CheckWater()
        {
            float height = isCrouching ? resolvedCrouchedCollisionHeight : collisionHeight;
            // Phase 1.5: these two flags are forwarding properties onto SimMotorState, and a
            // property cannot be passed as `out`. Local + write-back; the values stored are the
            // same two the oracle's checkWater() produced.
            bool inWater;
            bool fullySubmerged;
            TileCollisionMath.CheckWater(
                currentRoom, posX, posY, height,
                roomWorldPixelX, roomWorldPixelY,
                out inWater, out fullySubmerged);
            isInWater = inWater;
            isFullySubmerged = fullySubmerged;
        }

        /// <summary>
        /// Sync Unity transform from pixel position.
        /// </summary>
        private void SyncUnityPosition()
        {
            // Phase 1.5 (F-02): the projection boundary. The Sim record's Px/Py are the truth and
            // the Transform is rebuilt from them; posX/posY are now aliases for the same values.
            Vector2 transformPixelPos = ColliderPixelToTransformPixel(new Vector2(MotorData.Px, MotorData.Py));
            transform.position = new Vector3(
                transformPixelPos.x * PIX_TO_UNIT,
                transformPixelPos.y * PIX_TO_UNIT,
                transform.position.z
            );
        }

        private Vector2 TransformPixelToColliderPixel(Vector2 transformPixelPos)
        {
            return transformPixelPos + colliderOffsetPixels;
        }

        private Vector2 ColliderPixelToTransformPixel(Vector2 colliderPixelPos)
        {
            return colliderPixelPos - colliderOffsetPixels;
        }

        private Vector3 GetColliderFeetUnityPosition()
        {
            Vector2 colliderPixelPos = TransformPixelToColliderPixel(new Vector2(
                transform.position.x * UNIT_TO_PIX,
                transform.position.y * UNIT_TO_PIX));
            return new Vector3(
                colliderPixelPos.x * PIX_TO_UNIT,
                colliderPixelPos.y * PIX_TO_UNIT,
                transform.position.z
            );
        }

#if UNITY_EDITOR
        private void OnDrawGizmosSelected()
        {
            // Draw collision box
            float hw = collisionWidth * 0.5f * PIX_TO_UNIT;
            float hh = collisionHeight * PIX_TO_UNIT;
            Vector3 colliderFeet = GetColliderFeetUnityPosition();
            Vector3 center = colliderFeet + new Vector3(0, hh * 0.5f, 0);
            Gizmos.color = isGrounded ? Color.green : Color.yellow;
            Gizmos.DrawWireCube(center, new Vector3(hw * 2, hh, 0));

            // Draw feet position
            Gizmos.color = Color.red;
            Gizmos.DrawSphere(colliderFeet, 0.05f);
            
            // Draw tile collision visualization
            DrawTileCollisionDebug();
        }
        
        /// <summary>
        /// Draw debug visualization of tile collision bounds.
        /// Shows purple squares for solid tiles in the physics area.
        /// </summary>
        private void DrawTileCollisionDebug()
        {
            if (currentRoom == null || currentRoom.tiles == null) return;

            // Draw tiles around the player position
            int tileX = Mathf.FloorToInt((posX - roomWorldPixelX) / WorldConstants.TILE_SIZE);
            int tileY = Mathf.FloorToInt((posY - roomWorldPixelY) / WorldConstants.TILE_SIZE);

            int radius = 5; // Draw 5 tiles in each direction

            const float platformDebugHeightPixels = 6f;

            for (int dx = -radius; dx <= radius; dx++)
            {
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int tx = tileX + dx;
                    int ty = tileY + dy;

                    if (tx < 0 || tx >= currentRoom.width || ty < 0 || ty >= currentRoom.height)
                        continue;

                    var tile = currentRoom.GetTileAtCoord(new Vector2Int(tx, ty));
                    if (tile == null) continue;

                    Rect tileBounds = tile.GetBounds();
                    tileBounds.position += new Vector2(roomWorldPixelX, roomWorldPixelY);

                    // Color based on physics type
                    if (tile.physicsType == TilePhysicsType.Wall)
                    {
                        DrawDebugRect(tileBounds, new Color(0.6f, 0.2f, 0.8f, 0.5f), new Color(0.8f, 0.4f, 1f, 0.8f));
                    }
                    else if (tile.physicsType == TilePhysicsType.Platform)
                    {
                        Rect platformBounds = new Rect(
                            tileBounds.xMin,
                            tileBounds.yMax - platformDebugHeightPixels,
                            tileBounds.width,
                            platformDebugHeightPixels
                        );
                        DrawDebugRect(platformBounds, new Color(1f, 1f, 0f, 0.35f), new Color(1f, 1f, 0.4f, 0.8f));
                    }
                    else if (tile.physicsType == TilePhysicsType.Stair)
                    {
                        DrawDebugRect(tileBounds, new Color(0f, 0.5f, 1f, 0.25f), new Color(0.4f, 0.8f, 1f, 0.7f));
                    }
                    else if (tile.indestructible)
                    {
                        DrawDebugRect(tileBounds, Color.clear, new Color(0.5f, 0.5f, 0.5f, 0.4f));
                    }
                }
            }

            // Draw room origin marker
            Vector3 roomOrigin = new Vector3(roomWorldPixelX * PIX_TO_UNIT, roomWorldPixelY * PIX_TO_UNIT, 0);
            Gizmos.color = Color.cyan;
            Gizmos.DrawSphere(roomOrigin, 0.1f);

            // Draw border indicator
            if (currentRoom.borderOffset > 0)
            {
                int borderTiles = currentRoom.borderOffset;
                float borderPixelX = roomWorldPixelX + borderTiles * WorldConstants.TILE_SIZE;
                float borderPixelY = roomWorldPixelY + borderTiles * WorldConstants.TILE_SIZE;
                Vector3 borderStart = new Vector3(borderPixelX * PIX_TO_UNIT, borderPixelY * PIX_TO_UNIT, 0);
                Vector3 borderSize = new Vector3(
                    (currentRoom.width - 2 * borderTiles) * WorldConstants.TILE_SIZE * PIX_TO_UNIT,
                    (currentRoom.height - 2 * borderTiles) * WorldConstants.TILE_SIZE * PIX_TO_UNIT,
                    0
                );
                Gizmos.color = new Color(0f, 1f, 1f, 0.3f);
                Gizmos.DrawWireCube(borderStart + borderSize * 0.5f, borderSize);
            }
        }

        private void DrawDebugRect(Rect pixelRect, Color fillColor, Color outlineColor)
        {
            Vector3 center = WorldCoordinates.PixelToUnity(pixelRect.center);
            Vector3 size = WorldCoordinates.PixelToUnity(pixelRect.size);

            if (fillColor.a > 0f)
            {
                Gizmos.color = fillColor;
                Gizmos.DrawCube(center, size);
            }

            if (outlineColor.a > 0f)
            {
                Gizmos.color = outlineColor;
                Gizmos.DrawWireCube(center, size);
            }
        }
#endif
    }
}
