using PFE.Systems.Weapons;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// A target that gets a look at the <b>shot</b>, not merely at the number — the seam AS3's
    /// <c>Unit.damage(param1, param2, param3)</c> has and the port's
    /// <c>IDamageable.ApplyDamage(DamageOutcome)</c> does not.
    ///
    /// <para><b>Why this exists.</b> Three of the alicorn's variant behaviours are gated on
    /// <i>what hit it</i>, not on how hard:</para>
    /// <list type="bullet">
    ///   <item><description><c>tr1</c>'s reactive blast fires only for <c>param3.weap.tip == 1</c>
    ///     (<c>UnitAlicorn.as:417</c>) — a melee weapon, not a bolt.</description></item>
    ///   <item><description><c>tr2</c>'s reactive escape fires only when the shot's owner is the
    ///     <b>player</b> (<c>:422</c>), so a turret or a fellow monster cannot trigger it.</description></item>
    ///   <item><description>Both are also gated on <c>aiState &lt;= 1</c> and fire once per life.</description></item>
    /// </list>
    /// <para>None of those three facts survives the trip through <c>DamageOutcome</c>, which carries
    /// only numbers. Rather than widen <c>IDamageable</c> (every prop, corpse and trap implements it),
    /// this is a second, optional interface that the resolver asks <i>if the target has one</i>.</para>
    ///
    /// <para><b>Called after the spread, before vulnerability.</b> That is where AS3's
    /// <c>UnitAlicorn.damage()</c> override sits: it runs at the top of <c>damage()</c>, which
    /// <c>udarBullet</c> has already spread (<c>Unit.as:4085</c>), and <i>before</i>
    /// <c>super.damage()</c> multiplies in the target's <c>vulner[]</c> table (<c>:3527</c>) and can
    /// still <c>return 0</c> at <c>:3563</c>. Placing the call any earlier would skip the spread draw
    /// and shift every later roll in the tick; placing it after the vulnerability multiply would let
    /// a target that is immune to a damage type refuse a hit it never received, and lose the status
    /// effect that hit was carrying.</para>
    /// </summary>
    public interface IDamageContextSink
    {
        /// <summary>
        /// Inspect an incoming hit before it is applied.
        /// </summary>
        /// <returns>
        /// <c>true</c> when the target <b>refused</b> the hit — the resolver then applies nothing and
        /// reports <see cref="DamageVerdict.Refused"/>. <c>false</c> to let it land normally.
        /// </returns>
        bool OnDamageContext(in DamageContext context);
    }

    /// <summary>
    /// A target that <b>scales</b> a hit instead of refusing it — the seam AS3's per-unit
    /// <c>damage()</c> overrides have and <see cref="IDamageContextSink"/> cannot express, because a
    /// bool can say "no" and nothing else.
    ///
    /// <para><b>Why a second interface rather than a member on the first.</b> Refusal and scaling are
    /// asked at the same point but are different questions, and a target can plausibly do both. More
    /// practically: <see cref="IDamageContextSink"/> is implemented by
    /// <c>PlayerController</c> and <c>EnemyController</c>, and widening it would force every
    /// implementer to write a <c>=&gt; 1f</c> stub that no reader can tell from a real one.</para>
    ///
    /// <para><b>The one implementation is <c>UnitZebra</c>.</b> <c>UnitZebra.damage():114-120</c>
    /// multiplies <c>param1</c> by <c>0.3</c> when the bullet's owner is a
    /// <c>fraction='4'</c> robot and then calls <c>super.damage()</c> — so the scale lands
    /// <i>before</i> vulnerability, armour and crit, which is why it cannot be folded into
    /// <see cref="IDamageable.AllVulnerabilityMultiplier"/> (that one is applied at
    /// <c>Unit.as:3681</c>, after the armour rating has already been subtracted flat).</para>
    /// </summary>
    public interface IIncomingDamageScaler
    {
        /// <summary>
        /// The multiplier to apply to this hit's damage. <c>1</c> is a no-op and the answer for every
        /// target that has no override.
        /// </summary>
        float IncomingDamageScale(in DamageContext context);
    }

    /// <summary>
    /// A target whose shield pool and flat armour rating depend on the incoming hit's direction —
    /// AS3 <c>UnitTurret.damage()</c> (<c>UnitTurret.as:493-523</c>), where the armoured turret
    /// (<c>turret3</c>) raises a transient <c>shithp = 1000</c> / <c>shitArmor = 25</c> shield on
    /// frontal hits, drops <c>shitArmor</c> to <c>0</c> on rear/flanking hits, and clears both
    /// fields immediately after <c>super.damage()</c> returns.
    /// </summary>
    public interface IDirectionalShieldProvider
    {
        /// <summary>
        /// Compute the shield pool and flat rating for this specific hit.
        /// </summary>
        /// <param name="hit">The incoming hit payload (bullet flag, knockback direction, weapon, owner).</param>
        /// <param name="shieldHp">Effective <c>shithp</c> for this hit.</param>
        /// <param name="shieldArmor">Effective <c>shitArmor</c> for this hit.</param>
        /// <param name="persistShieldDrain">
        /// <c>true</c> to write <see cref="DamageOutcome.ShieldHpAfter"/> back to the target's live
        /// pool; <c>false</c> for a transient per-hit shield like <c>turret3</c> that AS3 resets to
        /// <c>0</c> after <c>super.damage()</c>.
        /// </param>
        /// <returns><c>true</c> to override the target's static <c>ShieldHp</c>/<c>ShieldArmor</c> for this hit.</returns>
        bool TryGetHitShield(in PendingDamage hit, out float shieldHp, out float shieldArmor, out bool persistShieldDrain);
    }
}
