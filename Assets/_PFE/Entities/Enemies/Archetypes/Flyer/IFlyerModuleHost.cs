using PFE.Entities.Enemies;
using PFE.Entities.Units;
using UnityEngine;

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
        /// Spawn one child at the nest's own position — <c>UnitBloatEmitter.emit()</c>'s
        /// Unity-bound half (<c>FlyerSpawner.Spawn</c>). <c>eant</c> emits an ant 40 px above
        /// (<c>UnitBloatEmitter.as:75-79</c>); <c>ebloat</c> rolls a bloat variant on hard rooms.
        /// Stays on the brain; the emitter module owns the countdown, the child list and the registration.
        /// </summary>
        UnitController EmitChild();

        /// <summary>AS3 <c>UnitBloat.attRasst</c> from <c>&lt;un attr&gt;</c> (default 400 px).</summary>
        float BloatAttackRange { get; }

        /// <summary>AS3 <c>UnitBloat.attCh</c> from <c>&lt;un attch&gt;</c> (default 0.4).</summary>
        float BloatCommitChance { get; }

        /// <summary>AS3 <c>UnitBloat.shootCh</c> from <c>&lt;un shootch&gt;</c>, overridden to 0.3 at hero tier 1.</summary>
        float ShootChance { get; }

        /// <summary>Whether this bloat actually carries an armed ranged weapon (<c>bloat1/2/5/8/9/10</c>).</summary>
        bool HasRangedWeapon { get; }

        /// <summary>AS3 <c>UnitBloat.gryz</c> from <c>&lt;un gryz&gt;</c> (<c>bloat6</c>).</summary>
        bool BloatGryz { get; }

        /// <summary>Fire the bloat's equipped weapon at the target — AS3 <c>currentWeapon.attack()</c>.</summary>
        bool TryFireBloatWeapon(UnitController target);

        /// <summary>The contact attack with its landed result — AS3 <c>attKorp(celUnit)</c>.</summary>
        bool TryContactAttackLanded(UnitController target, float damageScale);

        /// <summary>AS3 <c>levit</c> — releases the <c>gryz</c> latch.</summary>
        bool IsLevitated { get; }

        /// <summary>AS3 <c>t_throw &gt; 0</c> — a thrown flyer releases the <c>gryz</c> latch.</summary>
        bool IsThrown { get; }

        /// <summary>Overwrite the live velocity (AS3 <c>dx = …; dy = …</c> in the <c>gryz</c> arm).</summary>
        void SetVelocity(float velocityX, float velocityY);

        /// <summary>This unit's feet in AS3 room pixels — the origin of a last-known-position steer.</summary>
        Vector2 PositionPixels { get; }

        /// <summary>Whether the blackboard currently holds a target unit.</summary>
        bool HasTarget { get; }

        /// <summary>AS3 <c>Unit.dam</c> — the contact-damage scale the dive bleed divides by three.</summary>
        float ContactDamage { get; }

        /// <summary>AS3 <c>budilo(radius)</c> — shout to same-faction neighbours within <paramref name="radius"/> px.</summary>
        void Budilo(float radius);

        /// <summary>Whether this unit's feet are on ground (the phoenix's <c>stay</c> test).</summary>
        bool IsGrounded { get; }

        /// <summary>The unit's horizontal velocity in AS3 pixels per frame (the phoenix's slide death).</summary>
        float VelocityXPixelsPerFrame { get; }

        /// <summary>AS3 <c>UnitPhoenix.die()</c> from the fall rule — kill and remove the parked bird.</summary>
        void KillPhoenix();

        /// <summary>Whether the player's current interaction target (<c>loc.celObj</c>) is this unit.</summary>
        bool IsPhoenixInteractTargeted { get; }

        /// <summary>Whether <c>AddQuest("tamePhoenix")</c> has already been issued for this bird.</summary>
        bool PhoenixQuestShown { get; }

        /// <summary>Latches the quest and clears <c>frag_phoenix</c> (<c>UnitPhoenix.as:155-160</c>).</summary>
        void BeginPhoenixQuest();
    }
}
