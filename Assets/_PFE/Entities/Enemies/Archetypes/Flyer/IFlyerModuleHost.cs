using PFE.Entities.Enemies;
using PFE.Entities.Units;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The surface a <see cref="IFlyerKindModule"/> reads and commands its unit through — thread K's
    /// seam between the fused per-kind behaviors and the <see cref="FlyerBrain"/> that owns the Unity
    /// object. The module holds the per-kind <b>decisions and state</b>; the brain keeps the
    /// <b>lifecycle, perception cadence, the shared flight step and Unity-bound effects</b>, and
    /// exposes exactly this bounded surface so the module never needs the brain's protected members.
    ///
    /// <para><b>Why an interface and not the brain itself.</b> A module that takes <see cref="FlyerBrain"/>
    /// drags the whole MonoBehaviour surface into every kind (the 40-subclass problem one floor down),
    /// and a fixture that wants to drive one kind's logic has to build a GameObject to do it. The
    /// interface is the honest contract: <see cref="PFE.Tests.Editor.Entities.Enemies.FlyerKindModuleTests"/>
    /// implements it with a plain fake and ticks the bloat, the bat and the emitter in complete
    /// isolation — the same shape <c>ITrapModuleHost</c> gave the trap family.</para>
    ///
    /// <para><b>Why the shared ladder stays on the brain.</b> <c>_aiTCh</c>/<c>_familyState</c>/
    /// <c>_aiDx</c>/<c>_aiDy</c>/<c>_aiRasst</c> are the one field set the bloat and the bat both steer
    /// by, documented as a single machine in <see cref="FlyerBrain"/>'s remarks; they stay behind
    /// get/set members the way the trap brain's shared scalars did. Only genuinely per-kind state
    /// moved into the modules: the bat's <c>aiSpok</c>, the nest's <c>emit_t</c> and child list.</para>
    /// </summary>
    public interface IFlyerModuleHost
    {
        /// <summary>The unit this module drives. Non-null whenever the module is ticking — the brain
        /// gates dispatch on it — but host implementations still null-guard every effect.</summary>
        UnitController Controller { get; }

        /// <summary>The shared situational data — the ONLY writer is <see cref="EnemySensors"/>, and
        /// modules read the same fields the fused methods used to.</summary>
        EnemyBlackboard Blackboard { get; }

        /// <summary><see cref="EnemyActivity.IsFrozen"/> — a frozen flyer's cadence gate.</summary>
        bool IsFrozen { get; }

        /// <summary><see cref="EnemyActivity.IsActive"/> — the attack/emit engagement gate.</summary>
        bool IsActive { get; }

        /// <summary><see cref="EnemyActivity.RunsCadence"/> — the nest's probe cadence gate.</summary>
        bool RunsCadence { get; }

        /// <summary>Whether the unit has taken any damage — the bat's wounded-vs-healthy promotion
        /// arm (<c>hp &lt; maxhp</c>).</summary>
        bool IsWounded { get; }

        /// <summary>AS3 <c>aiState</c> — the family ladder state. NOT <see cref="EnemyAIState"/>;
        /// the bat's 4/5/6 mean pursue/stall/dive.</summary>
        int FamilyState { get; set; }

        /// <summary>AS3 <c>aiTCh</c> — the cadence that re-rolls the state. Decremented by the brain
        /// before dispatch, exactly as the oracle's <c>control()</c> cadence decrement sat before the
        /// family switch.</summary>
        int DecisionTimer { get; set; }

        /// <summary>AS3 <c>aiDx</c>/<c>aiDy</c> — the steering vector in AS3's Y-down convention;
        /// negated once, on the way into a velocity.</summary>
        float SteerX { get; set; }
        float SteerY { get; set; }

        /// <summary>AS3 <c>aiRasst</c> — the distance at the last decision, in pixels.</summary>
        float LastDecisionDistance { get; set; }

        /// <summary>AS3 <c>maxSpeed</c> — the definition's walk speed, jittered once at construction.</summary>
        float MaxSpeed { get; }

        /// <summary>AS3 <c>runSpeed</c> — <c>maxSpeed * 2</c> for both families.</summary>
        float RunSpeed { get; }

        /// <summary>AS3 <c>accel</c> — the per-frame thrust added to <c>dx</c>/<c>dy</c>.</summary>
        float Accel { get; }

        /// <summary>
        /// The live <c>maxSpeed</c> handed to the flight brake — modules write it once per tick from
        /// the family ladder, the way AS3 rewrote <c>maxSpeed</c> every frame from the state.
        /// </summary>
        float SpeedCap { get; set; }

        /// <summary>The brain's <c>ApplyStep</c> — copy a ladder decision onto the shared fields.</summary>
        void ApplyStep(in FlyerStep step);

        /// <summary>
        /// The shared flight step — AS3's <c>dx += …</c> with <c>forces()</c>'s cap and deadzone
        /// applied first, in the oracle's order. Stays on the brain because the bloat and the bat
        /// command the same live velocity and speed cap.
        /// </summary>
        void Fly(float thrustX, float thrustY);

        /// <summary>
        /// AS3 <c>turnX</c> — the wall side the physics step reported on its last move, consumed
        /// once: <c>1</c> was a left-wall hit, <c>-1</c> a right-wall hit, <c>0</c> none
        /// (<c>Unit.as:2064-2082</c>).
        /// </summary>
        int ConsumeTurnX();

        /// <summary>
        /// AS3 <c>turnY</c> — the vertical contact the physics step reported, consumed once:
        /// <c>1</c> was a ceiling hit, <c>-1</c> a floor hit, <c>0</c> none
        /// (<c>Unit.as:2404-2467</c>, AS3's down-positive convention).
        /// </summary>
        int ConsumeTurnY();

        /// <summary>
        /// AS3's <c>dx = aiDx = 0; dy = aiDy = 0</c> — the bat's ceiling roost
        /// (<c>UnitBat.as:239-240</c>). Zeroes the unit's current velocity through the physics seam
        /// so it works on both the motor and the motor-less driver.
        /// </summary>
        void ClearVelocity();

        /// <summary>The brain's <c>ApplyFacing</c> — writes both the controller and the blackboard.</summary>
        void ApplyFacing(int direction);

        /// <summary>Stop the unit's movement — the phoenix's whole control() and the safe default.</summary>
        void StopMovement();

        /// <summary>The point-blank contact attack — <c>attKorp(celUnit, …)</c>.</summary>
        void TryContactAttack(UnitController target, float damageScale);

        /// <summary>
        /// The bloat's acid spit — stays on the brain because it is damage-system plumbing
        /// (<c>PendingDamage.Direct</c>); the module only decides WHEN, exactly as the fused
        /// <c>BloatControl</c> did.
        /// </summary>
        void Spit();

        /// <summary>
        /// Spawn one <c>bloat0..N</c> child at the nest's own position — <c>UnitBloatEmitter.emit()</c>'s
        /// Unity-bound half (<c>FlyerSpawner.Spawn</c>, the difficulty variant roll). Stays on the
        /// brain; the emitter module owns the countdown, the child list and the registration.
        /// </summary>
        UnitController EmitChild();
    }
}
