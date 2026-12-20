using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    public enum FlyerKind
    {
        Bloat = 0,      // UnitBloat (drift, spit, contact, death emit)
        Bat = 1,        // UnitBat (6-state ladder with dive attack)
        Phoenix = 2,    // UnitPhoenix (tamed prop)
        Emitter = 3     // UnitBloatEmitter (nest spawner)
    }

    /// <summary>
    /// Flyer enemy brain — a port of AS3 <c>fe/unit/UnitBloat.as</c>, <c>UnitBat.as</c>,
    /// <c>UnitPhoenix.as</c>, and <c>UnitBloatEmitter.as</c>.
    ///
    /// <para><b>What was wrong with the previous version, and why it produced three reports.</b> It moved
    /// with <c>MoveHorizontal</c> (an absolute speed) and <c>JumpVertical</c> (a one-shot upward impulse
    /// that also clears groundedness), with an invented <c>sin(tick)</c> hover and an invented 5 % hover
    /// chance. None of that is the oracle's model: AS3 <i>accumulates</i> into <c>dx</c>/<c>dy</c> —
    /// <c>dx += aiDx * accel + random() * 2 - 1</c> — and lets <c>forces()</c> cap and brake the result.
    /// Combined with a missing <c>isFly</c> flag (see <c>FlyerController.IsFlying</c>), a bloat therefore
    /// fell like a stone while its sprite played a fly loop, a bloodwing could never reach its dive speed,
    /// and the nest had no <c>control()</c> at all so it never emitted.</para>
    ///
    /// <para><b>The port's tick vs the oracle's.</b> AS3 runs <c>forces() → control() → run()</c> in one
    /// frame; the port runs this brain at <c>SimTickOrder.UnitMotor - 1</c> and the physics step at
    /// <c>UnitMotor</c>, so the velocity this brain writes is the velocity the step integrates. The brain
    /// reads the <i>live</i> velocity back (<c>UnitController.VelocityPixelsPerFrame</c>) rather than
    /// keeping a copy, so the cap and the deadzone are applied to the same number the step will use.</para>
    ///
    /// <para><b>Two ladders, one field.</b> <c>_familyState</c> is AS3's <c>aiState</c>: bloat 0/1/2, bat
    /// 0..6, emitter 1/2. It is <b>not</b> <see cref="EnemyAIState"/>, and the bat's 4/5/6 mean
    /// pursue/stall/dive — not the zombie's pre/buried/dig. <c>_currentState</c> is written from it once
    /// per tick, for the F3 panel and for the damage/alarm rules that read it.</para>
    ///
    /// <para><b>Thread K — the per-kind control() bodies live behind
    /// <see cref="IFlyerKindModule"/>.</b> The fused <c>BloatControl</c>/<c>BatControl</c>/
    /// <c>EmitterControl</c> switch moved into the family module files, the same seam
    /// <c>ITrapKindModule</c> gave the trap family; this class keeps the lifecycle, the cadence
    /// decrement, the gates, the shared steering ladder and flight step, the port-state mapping, the
    /// Unity-bound spawn effects (<c>EmitOne</c>/<c>EmitOnDeath</c>/<c>SpawnDeathChildren</c>) and the
    /// animation resolver. Per-kind state that is genuinely one family's (<c>aiSpok</c>, <c>emit_t</c>,
    /// <c>kolChild</c>) moved with the bodies.</para>
    /// </summary>
    public class FlyerBrain : EnemyBrain, IFlyerModuleHost
    {
        [SerializeField] protected FlyerKind _kind = FlyerKind.Bloat;

        // The per-kind control() bodies and their private state (the bat's aiSpok, the nest's emit_t
        // and kolChild list) moved into the IFlyerKindModule family files (thread K). The shared
        // steering ladder stays here because more than one family reads it: aiTCh/aiState/aiDx/aiDy/
        // aiRasst are the one field set the bloat and the bat both steer by, exactly as the oracle
        // shares them between the two control() bodies.

        /// <summary>
        /// AS3 <c>aiTCh</c> — the cadence that re-rolls the state. Decremented once per tick, and the
        /// re-roll happens on the tick <i>after</i> it reaches zero, exactly as
        /// <c>if(aiTCh &gt; 0) --aiTCh; else { … }</c> does.
        /// </summary>
        protected int _aiTCh;

        /// <summary>AS3 <c>aiState</c>. See the class remarks for what each value means per kind.</summary>
        protected int _familyState;

        /// <summary>
        /// AS3 <c>aiDx</c>/<c>aiDy</c> — the unit vector (or the ±0.7 drift) the unit steers along,
        /// <b>in AS3's convention</b> where Y grows down. Negated once, on the way into a velocity.
        /// </summary>
        protected float _aiDx;
        protected float _aiDy;

        /// <summary>AS3 <c>aiRasst</c> — the distance at the last decision, in pixels.</summary>
        protected float _aiRasst;

        /// <summary>AS3 <c>maxSpeed</c> — the definition's walk speed, jittered once at construction.</summary>
        protected float _maxSpeed = 5f;

        /// <summary>AS3 <c>runSpeed</c> — <c>maxSpeed * 2</c> for both families.</summary>
        protected float _runSpeed = 10f;

        /// <summary>AS3 <c>accel</c> — the per-frame thrust added to <c>dx</c>/<c>dy</c>.</summary>
        protected float _accel = 2f;

        /// <summary>
        /// The live <c>maxSpeed</c> handed to the flight brake. AS3 rewrites <c>maxSpeed</c> every frame
        /// from the state; the physics step has to read the same value or a charge/dive is clamped to a
        /// walk. See <c>UnitController.SetFlySpeedCapPixelsPerFrame</c>.
        /// </summary>
        protected float _speedCap = 5f;

        /// <summary>
        /// The construction-time jitter has already been applied. <see cref="ApplyDefinitionTuning"/> runs
        /// from three places (<c>Awake</c>, <c>Initialize</c>, <c>OnDefinitionAssigned</c>), and AS3's
        /// <c>maxSpeed *= 0.9 + random() * 0.2</c> is a <i>constructor</i> fact — applying it three times
        /// would shrink every bloat by up to 27 % and re-roll it each time.
        /// </summary>
        bool _speedJittered;

        /// <summary>
        /// The definition id the jitter was applied to. A repeat tuning call with the same id must not
        /// touch <c>_maxSpeed</c>; a different definition is a genuinely different body and re-jitters
        /// the whole walk/run pair together (see <see cref="FlyerControlMath.ShouldRejitter"/>).
        /// </summary>
        string _jitteredDefinitionId;

        // The active family module — resolved from _kind by SyncModule, the same composition seam the
        // trap family uses. Never accessed without going through SyncModule first.
        IFlyerKindModule _module;

        public FlyerKind Kind
        {
            get => _kind;
            set
            {
                _kind = value;
                SyncModule();
            }
        }

        /// <summary>AS3 <c>aiState</c>, exposed for the F3 panel and for fixtures.</summary>
        public int FamilyState => _familyState;

        /// <summary>
        /// AS3 <c>Unit.isFly</c> for this family — set by the constructor of <c>UnitBloat</c>
        /// (<c>:71</c>) and <c>UnitBat</c> (<c>:48</c>), never by the phoenix (parked, <c>:24</c> sets
        /// <c>stay</c>) or the nest (<c>fixed='1'</c>).
        /// </summary>
        public bool IsFlying => _kind == FlyerKind.Bloat || _kind == FlyerKind.Bat;

        protected override bool StopsToAttack => false;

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
            _kind = UnitArchetypeRules.FlyerKindFor(def.id);
            SyncModule();

            // The brake itself is resolved by the controller seam (`ApplyFlightBrakeToPixels`) from
            // the same definition's `braking`, so the brain no longer keeps its own copy.
            _accel = def.Acceleration > 0f ? def.Acceleration : 2f;

            // ── The jitter guard must come BEFORE any write to `_maxSpeed` ──────────────────────────
            //
            // `Awake`, `Initialize` and `OnDefinitionAssigned` all reach this method. The old body
            // assigned `_maxSpeed = def.moveSpeed` above the early return, so every repeat call reset
            // the walk speed to the raw definition value while `_runSpeed` kept the jitter — the two
            // diverged by up to 10 %, and the bat's `runSpeed = maxSpeed * 2` invariant with them.
            // The jitter is the oracle's CONSTRUCTOR fact (`UnitBloat.as:64`, `UnitBat.as:44`), so it
            // is applied once per definition id and never re-derived from a matching repeat call.
            if (!FlyerControlMath.ShouldRejitter(_speedJittered, _jitteredDefinitionId, def.id))
            {
                return;
            }

            // `UnitBloat.as:64` — `maxSpeed *= 0.9 + Math.random() * 0.2`, then
            // `walkSpeed = maxSpeed; runSpeed = maxSpeed * 2` (`:66-70`).
            // `UnitBat.as:44` — `maxSpeed += Math.random() * 2 - 1`, then the same two lines (`:45-46`).
            // Two different jitters, both applied once, both before the walk/run split.
            float baseSpeed = def.moveSpeed > 0f ? def.moveSpeed : 5f;
            _maxSpeed = FlyerControlMath.JitteredMaxSpeed(_kind, baseSpeed, UnityEngine.Random.value);
            _runSpeed = FlyerControlMath.ResolveRunSpeed(def.runSpeed, _maxSpeed);
            _speedCap = _maxSpeed;
            _speedJittered = true;
            _jitteredDefinitionId = def.id;
        }

        /// <summary>
        /// Resolves <see cref="_module"/> from <see cref="_kind"/> — eager in the <see cref="Kind"/>
        /// setter and <see cref="ApplyDefinitionTuning"/> (a kind write without a module is the stale
        /// module the trap family's SyncModule guarded against), lazy at the top of the SimTick
        /// dispatch. Idempotent: a module whose kind already matches is kept.
        /// </summary>
        void SyncModule()
        {
            if (_module != null && _module.Kind == _kind)
            {
                return;
            }

            _module = FlyerKindModules.Create(_kind, this);
        }

        public override void SimTick(int tickIndex)
        {
            // AS3's cadence decrement sits after the freeze gate in every `control()` in the family
            // (`UnitBloat.as:216-222`, `UnitBat.as:130`, `UnitBloatEmitter.as:117-121`), so a frozen
            // flyer's timers stop rather than draining.
            if (!EnemyActivity.IsFrozen && _aiTCh > 0)
            {
                _aiTCh--;
            }

            // Perception, the (mapped) port state tick, the draw and the weapon mounts.
            base.SimTick(tickIndex);

            if (EnemyActivity.IsFrozen || _controller == null || !_controller.IsAlive)
            {
                return;
            }

            SyncModule();
            _module.Tick(tickIndex);

            _currentState = MapToPortState(_familyState);
        }

        /// <summary>
        /// AS3 <c>aiState</c> mapped onto the port's enum <b>for reporting only</b> — the F3 panel, and
        /// the damage/alarm rules that ask whether a unit was caught unawares. The movement ladder never
        /// reads it back.
        ///
        /// <para><b>Why a direct field write rather than <see cref="EnemyBrain.SetState"/>.</b>
        /// <c>SetState</c> is the port's own machine: entering <c>CombatChase</c> from Idle/Patrol re-arms
        /// a 5..19-tick <c>shok</c> stagger and shouts to the room, and entering Idle calls
        /// <c>StopMovement</c>. A bloat that drifted into a sightline would then be stunned for half a
        /// second by its own acquisition, and its <c>shok &lt;= 0</c> spit gate would be shut for exactly
        /// the ticks it should be spitting. The oracle's bloat has neither behaviour.</para>
        /// </summary>
        EnemyAIState MapToPortState(int familyState)
        {
            switch (_kind)
            {
                case FlyerKind.Bloat:
                    if (familyState == FlyerControlMath.BloatCharge) return EnemyAIState.CombatChase;
                    if (familyState == FlyerControlMath.BloatStalk) return EnemyAIState.Alert;
                    return EnemyAIState.Idle;

                case FlyerKind.Bat:
                    if (familyState == FlyerControlMath.BatIdle) return EnemyAIState.Idle;
                    if (familyState == FlyerControlMath.BatWander) return EnemyAIState.Patrol;
                    if (familyState == FlyerControlMath.BatMoveToLastKnown) return EnemyAIState.Alert;
                    return EnemyAIState.CombatChase;

                case FlyerKind.Emitter:
                    return familyState == 2 ? EnemyAIState.CombatChase : EnemyAIState.Idle;

                default:
                    return EnemyAIState.Idle;
            }
        }

        /// <summary>
        /// <c>UnitBloatEmitter.emit()</c> (<c>:63-85</c>) — one child at the nest's own position. The
        /// Unity-bound spawn stays on the brain (<c>FlyerSpawner.Spawn</c>, the difficulty variant roll);
        /// the emitter module owns the countdown and the <c>kolChild</c> registration.
        /// </summary>
        /// <remarks>
        /// <c>emitId</c> is <c>"bloat"</c> for this family (<c>eant</c>'s ant nest is out of scope), and
        /// the variant is <c>"0"</c> unless the room is above difficulty 3, where the oracle calls
        /// <c>randomCid("bloat")</c>. That roll is transcribed in
        /// <see cref="FlyerControlMath.BloatVariantRoll"/>.
        /// </remarks>
        UnitController EmitOne()
        {
            if (_controller == null) return null;

            RoomInstance room = _controller.Room;
            string unitId = "bloat0";

            if (room != null)
            {
                float difficulty = RoomPopulator.EnemyContextFor(room).Difficulty;
                if (difficulty > 3f)
                {
                    int variant = FlyerControlMath.BloatVariantRoll(
                        room.biome, difficulty, UnityEngine.Random.value);
                    unitId = "bloat" + variant;
                }
            }

            return FlyerSpawner.Spawn(room, unitId, _controller.transform.position);
        }

        /// <summary>Live children — AS3 <c>kolChild</c>. Exposed for the F3 panel and for fixtures; the
        /// list itself lives on the emitter module.</summary>
        public int ChildCount => _module?.ChildCount ?? 0;

        /// <summary>
        /// <c>dropLoot()</c> for the nest (<c>UnitBloatEmitter.as:100-109</c>) — five children, none
        /// of which counts toward <c>kolChild</c> (the oracle's <c>emit()</c> is called with its default
        /// <c>param1 = false</c>).
        /// </summary>
        public void EmitOnDeath()
        {
            for (int i = 0; i < FlyerControlMath.EmitterDeathEmits; i++)
            {
                EmitOne();
            }
        }

        /// <summary>
        /// <c>dropLoot()</c> for a bloat (<c>UnitBloat.as:165-186</c>) — the <c>tr &gt;= 8</c> split and
        /// the <c>&lt;un bulb&gt;</c> emit. Called by <c>BloatController.OnDeath</c>, which is where the
        /// variant is known.
        /// </summary>
        /// <param name="splitInto">
        /// The unit id each split child becomes (<c>bloat{tr-1}</c>), or <c>null</c> for no split.
        /// </param>
        /// <param name="splitCount">How many split children — the oracle's two.</param>
        /// <param name="emitCount">How many <c>bloat0</c> children the <c>bulb</c> flag emits.</param>
        public void SpawnDeathChildren(string splitInto, int splitCount, int emitCount)
        {
            if (_controller == null) return;

            RoomInstance room = _controller.Room;
            for (int i = 0; i < splitCount; i++)
            {
                FlyerSpawner.Spawn(room, splitInto, _controller.transform.position);
            }

            for (int i = 0; i < emitCount; i++)
            {
                EmitOne();
            }
        }

        /// <summary>
        /// The bloat's ranged attack. See <see cref="BloatFlyerModule"/> for why this is a direct hit
        /// rather than the oracle's projectile.
        /// </summary>
        void Spit()
        {
            if (_blackboard.TargetUnit == null || _controller == null) return;

            float baseDamage = _controller.MeleeDamage;
            Vector2 targetPos = (Vector2)_blackboard.TargetUnit.transform.position * 100f;

            var pending = PendingDamage.Direct(
                DamageContext.Contact(baseDamage, DamageType.Acid),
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

        // ── The shared flight step ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Add one frame of thrust to this unit's live velocity and command the result — AS3's
        /// <c>dx += …</c> in <c>control()</c>, with <c>forces()</c>'s cap and deadzone applied first, in the
        /// order the oracle applies them. Stays on the brain because the bloat and the bat command the
        /// same live velocity and speed cap.
        /// </summary>
        /// <param name="thrustX">The horizontal thrust, already in AS3's units (px/frame).</param>
        /// <param name="thrustY">
        /// The vertical thrust in the <b>port's</b> convention (up-positive) — the caller mirrors the
        /// oracle's <c>aiDy</c> sign, because that is the only place the two spaces meet.
        /// </param>
        protected void Fly(float thrustX, float thrustY)
        {
            if (_controller == null)
            {
                return;
            }

            // `forces()` runs BEFORE `control()` in AS3, so the cap and the deadzone act on the velocity
            // the previous frame left behind and this frame's thrust is added afterwards. Doing it the
            // other way round would zero the thrust itself whenever it was under `brake`, and a bat's
            // state-6 thrust of 6 px/frame would survive while a bloat's 1.4 would not.
            //
            // The brake goes through the controller's seam, not `UnitFlyPhysics.ApplyBrake` directly,
            // for three reasons: it resolves the same maxSpeed/brake the driver would (including this
            // tick's `_speedCap`), it honours AS3's `t_throw` gate (Unit.as:1936), and it uses the
            // tick's real rate frames instead of a hard-coded 30 Hz frame.
            _controller.SetFlySpeedCapPixelsPerFrame(_speedCap);
            Vector2 velocity = _controller.ApplyFlightBrakeToPixels(
                _controller.VelocityPixelsPerFrame, _controller.FlightBrakeRateFrames);

            velocity.x += thrustX;
            velocity.y += thrustY;

            // The driver must not brake a second time on the value it is handed: the thrust above has
            // already survived this tick's `forces()`. The mark is consumed by whichever gravity arm
            // runs next (UnitController.ApplyGravity here, TilePhysicsController.ApplyGravity on the
            // motor path), so the brake executes exactly once per tick in the oracle's order.
            _controller.MarkFlightBrakeAppliedByBrain();

            // ── Why the velocity is ASSIGNED as well as commanded ────────────────────────────────
            //
            // `MoveHorizontal` is a *desired* speed, and the motor's `ApplyHorizontalMovement` reaches it
            // with `MoveTowards(dx, desired, acceleration * rate)` — a 2 px/frame² ramp. AS3's thrust is
            // instantaneous (`dx += …`), so commanding alone would apply a bat's state-6 thrust of 6
            // px/frame at 2 px/frame per tick and turn a dive into a long glide. Assigning the velocity
            // first makes the `MoveTowards` a no-op (its target already equals `dx`), while `MoveHorizontal`
            // still has to be called or the motor would drag `dx` back toward the *previous* command.
            _controller.SetVelocityPixelsPerFrame(velocity);
            MoveHorizontal(velocity.x);

            // The vertical half needs no assignment: the motor consumes this after the gravity pass and
            // assigns `dy` outright (`TilePhysicsController.cs:988-992`), which is the same ordering AS3
            // gives `forces()` → `control()`.
            SetVerticalSpeed(velocity.y);
        }

        /// <summary>Copy a ladder decision onto this brain's fields.</summary>
        protected void ApplyStep(in FlyerStep step)
        {
            _familyState = step.State;
            _aiTCh = step.Timer;

            if (step.RedrawDirection)
            {
                _aiDx = step.DirX;
                _aiDy = step.DirY;
            }

            if (step.Facing != 0)
            {
                ApplyFacing(step.Facing);
            }
        }

        // ── The port state machine, mapped and inert ────────────────────────────────────────────
        //
        // The base class's five states drive the walkers' movement. A flyer's movement is the oracle's own
        // ladder, so every one of these is reduced to the transition that keeps _currentState meaningful
        // for the panel. None of them may move the unit: base.TickAlert would call MoveHorizontal toward
        // the last known position and base.TickCombatChase would call it toward the target, both at the
        // walkers' speeds.

        protected override void TickIdle(int tickIndex)
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
            {
                _currentState = EnemyAIState.CombatChase;
            }
        }

        protected override void TickPatrol(int tickIndex)
        {
            TickIdle(tickIndex);
        }

        protected override void TickAlert(int tickIndex)
        {
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight)
            {
                _currentState = EnemyAIState.CombatChase;
            }
        }

        protected override void TickCombatChase(int tickIndex)
        {
            if (ChaseBudgetExhausted)
            {
                _currentState = EnemyAIState.Alert;
            }
        }

        // ── The abstract attack contract ────────────────────────────────────────────────────────
        //
        // `StopsToAttack` is false, so `TryEnterAttackState` never enters the port's Attack state and never
        // calls ExecuteAttackAction — the oracle's attacks are driven by the family module's ladder,
        // which is where the contact/fire gates actually live (a bat's contact chance depends on its
        // aiState, and no single "in range" test can express that).

        protected override bool IsTargetInAttackRange()
        {
            return _module?.IsTargetInAttackRange() ?? false;
        }

        protected override void ExecuteAttackAction()
        {
            // Unreachable while `StopsToAttack` is false — see the block comment above. Kept as the
            // abstract contract's implementation, forwarded to the family module so it stays pointed at
            // the same rule the ladder uses.
            _module?.ExecuteAttackAction();
        }

        // ── Animation ───────────────────────────────────────────────────────────────────────────

        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;

            if (!_controller.IsAlive)
            {
                return _controller.IsGrounded ? "fall" : "die";
            }

            if (_kind == FlyerKind.Bat)
            {
                // `UnitBat.as:72-103`, in the oracle's own order — the dead branch above is `sost` 2/3,
                // and what is left is the aiState ladder:
                //
                //   if(aiState == 0)      vis.osn.gotoAndStop("stay");
                //   else if(aiState == 6) vis.osn.gotoAndStop("attack");
                //   else                  vis.osn.gotoAndStop("fly");
                //
                // The port's `_familyState` IS that `aiState`. Gated on the row existing, the same way the
                // zombie gates `pre`/`super`: a variant whose clip authors no `attack` segment would
                // otherwise be switched to an empty state, which holds the last drawn cell for the whole
                // dive instead of flying through it.
                if (_familyState == FlyerControlMath.BatIdle)
                {
                    return "stay";
                }

                if (_familyState == FlyerControlMath.BatDive)
                {
                    return _animator != null && _animator.HasState("attack") ? "attack" : "fly";
                }

                return "fly";
            }

            // Bloat: `animate()` is empty (`UnitBloat.as:197-199`) — the symbol clip animates itself, and
            // the imported `osn` clip is a single looping sequence with no state labels. Phoenix: parked on
            // `stay` (`UnitPhoenix.as:60-69`, aiState 0). Emitter: `vis.stop()` in its constructor.
            return "stay";
        }

        // ── IFlyerModuleHost — the explicit surface the family modules command ───────────────────
        //
        // Each member is a forwarder onto the protected brain/unit machinery the fused methods used to
        // reach directly — no member re-derives anything, so the module view and the brain view cannot
        // drift apart.

        UnitController IFlyerModuleHost.Controller => _controller;
        EnemyBlackboard IFlyerModuleHost.Blackboard => _blackboard;

        bool IFlyerModuleHost.IsFrozen => EnemyActivity.IsFrozen;
        bool IFlyerModuleHost.IsActive => EnemyActivity.IsActive;
        bool IFlyerModuleHost.RunsCadence => EnemyActivity.RunsCadence;

        bool IFlyerModuleHost.IsWounded =>
            _controller != null && _controller.CurrentHealth < _controller.MaxHealth;

        int IFlyerModuleHost.FamilyState
        {
            get => _familyState;
            set => _familyState = value;
        }

        int IFlyerModuleHost.DecisionTimer
        {
            get => _aiTCh;
            set => _aiTCh = value;
        }

        float IFlyerModuleHost.SteerX
        {
            get => _aiDx;
            set => _aiDx = value;
        }

        float IFlyerModuleHost.SteerY
        {
            get => _aiDy;
            set => _aiDy = value;
        }

        float IFlyerModuleHost.LastDecisionDistance
        {
            get => _aiRasst;
            set => _aiRasst = value;
        }

        float IFlyerModuleHost.MaxSpeed => _maxSpeed;
        float IFlyerModuleHost.RunSpeed => _runSpeed;
        float IFlyerModuleHost.Accel => _accel;

        float IFlyerModuleHost.SpeedCap
        {
            get => _speedCap;
            set => _speedCap = value;
        }

        void IFlyerModuleHost.ApplyStep(in FlyerStep step) => ApplyStep(step);
        void IFlyerModuleHost.Fly(float thrustX, float thrustY) => Fly(thrustX, thrustY);
        int IFlyerModuleHost.ConsumeTurnX() => _controller != null ? _controller.ConsumeTurnX() : 0;
        int IFlyerModuleHost.ConsumeTurnY() => _controller != null ? _controller.ConsumeTurnY() : 0;
        void IFlyerModuleHost.ClearVelocity() => _controller?.ClearVelocity();
        void IFlyerModuleHost.ApplyFacing(int direction) => ApplyFacing(direction);
        void IFlyerModuleHost.StopMovement() => StopMovement();

        void IFlyerModuleHost.TryContactAttack(UnitController target, float damageScale)
        {
            if (_controller != null)
            {
                _controller.TryContactAttack(target, damageScale);
            }
        }

        void IFlyerModuleHost.Spit() => Spit();
        UnitController IFlyerModuleHost.EmitChild() => EmitOne();
    }
}
