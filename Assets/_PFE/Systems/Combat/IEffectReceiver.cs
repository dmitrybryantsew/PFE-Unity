using System;
using PFE.Data.Definitions;
using PFE.Sim.Status;
using PFE.Systems.Effects;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// A target that can carry status effects — the seam <see cref="DamageSystem"/> uses to run AS3's
    /// on-hit effect producers.
    ///
    /// <para><b>Why a separate interface instead of widening <see cref="IDamageable"/>.</b> AS3's
    /// <c>Unit.damage()</c> does its on-hit effect work through <c>this.addEffect(...)</c>, which only
    /// a <c>Unit</c> has. The port's <see cref="IDamageable"/> is implemented by crates, turrets and
    /// many test doubles; putting an effect set on all of them would either force every fake to grow a
    /// stub or, worse, let a hit on a crate try to burn it. A nullable capability keeps the producer
    /// honest: no receiver means no effects, which is the oracle's behaviour for a non-<c>Unit</c>
    /// target.</para>
    ///
    /// <para><b>Only the channels the oracle has are exposed.</b> AS3's block bumps plain fields
    /// (<c>poison</c>, <c>cut</c>, <c>stun</c>) as well as effects. Those are <i>not</i> effects — they
    /// are counters with their own tick in <c>Unit.step</c> — so they are separate members below, and a
    /// port that funnelled them into the effect set would create effects the oracle never creates.</para>
    /// </summary>
    public interface IEffectReceiver
    {
        /// <summary>
        /// The live effect set. Never <c>null</c> for an implementer — an implementer with no effects
        /// should simply not implement this interface.
        /// </summary>
        ActiveEffectSet Effects { get; }

        /// <summary>
        /// Whether this target may receive a given damage type at all — AS3's
        /// <c>this.vulner[D_X] &gt; 0.1</c> guard on every <c>dopEffect</c> branch
        /// (<c>Unit.as:3774-3808</c>).
        ///
        /// <para><b>The guard is not decorative.</b> An EMP-immune unit has <c>vulner[D_EMP] = 0</c> by
        /// default, so the <c>&gt; 0.1</c> test is what stops a shock weapon from applying a status to
        /// something the oracle considers immune. Note the threshold is <c>0.1</c>, not <c>0</c>: a
        /// target with a tiny-but-nonzero vulnerability is also skipped.</para>
        /// </summary>
        bool IsSusceptibleTo(DamageType type);

        /// <summary>
        /// The plain wound/stun counters — AS3 <c>Unit.cut</c>, <c>Unit.poison</c>, <c>Unit.stun</c> and
        /// the shared <c>t_hp</c> cadence. Read by the HUD strip, the character sheet's health rows and
        /// the clinic; written only through the two mutators below, so the accumulation rules of
        /// <see cref="UnitStatusMath"/> cannot be bypassed by a caller assigning the struct.
        /// </summary>
        UnitStatusData Status { get; }

        /// <summary>
        /// AS3 <c>this.mech || this.opt.robot</c> — the class answer for "is this a machine", used by
        /// the guards that refuse a wound and a stun but <b>not</b> poison (<c>Unit.as:3780-3827</c>).
        ///
        /// <para><b>The two oracle flags are now both modelled, and this property deliberately folds
        /// them.</b> Every status arm that reads <c>mech</c> must also refuse an ordinary robot, whose
        /// data authors only <c>robot='1'</c>; every arm that reads <c>opt.robot</c> must not be
        /// widened to a <c>mech</c>-only unit. The second group is exactly one rule — the electrical
        /// robot-stun (<c>:3751</c>) — and its caller reads the narrower
        /// <see cref="IDamageable.Family"/> flag instead. Do not use this property for that rule.</para>
        /// </summary>
        bool IsMechanical { get; }

        /// <summary>
        /// <c>this.cut += amount</c> / <c>this.poison += amount</c> (<c>Unit.as:3806</c>, <c>:3814</c>) —
        /// the accumulation half of the two wound arms. The <i>guards</i> are the producer's, not this
        /// method's: it is called only after <see cref="UnitStatusMath.CanReceiveCut"/> or
        /// <see cref="UnitStatusMath.CanReceivePoison"/> has said yes.
        /// </summary>
        void AccumulateWound(UnitStatusKind kind, float amount);

        /// <summary>
        /// <c>this.stun = frames</c> (<c>Unit.as:3822</c>) — an <b>assignment</b>, so a short stun
        /// replaces a long one. Takes whole frames because that is what the oracle's <c>int</c> field
        /// holds; the truncation from <c>dopDamage</c> is
        /// <see cref="UnitStatusMath.StunFramesFor"/>'s job.
        /// </summary>
        void SetStun(int frames);

        /// <summary>
        /// <c>if(this.stun &lt; robotKZ) this.stun = robotKZ;</c> (<c>Unit.as:3755</c>) — the
        /// <b>raise-only</b> half of the stun writes, used by the electrical arm.
        ///
        /// <para><b>Two verbs, because the oracle has two rules.</b> A weapon's <c>dopEffect</c> stun
        /// assigns (a weak hit shortens a long stun); an EMP or spark hit only lifts the counter to
        /// <see cref="UnitStatusMath.RobotStunFrames"/>. Folding them into one "set" would make a spark
        /// round cancel a spell's stun.</para>
        /// </summary>
        void RaiseStun(int frames);
    }
}
