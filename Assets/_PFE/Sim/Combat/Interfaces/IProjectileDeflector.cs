using UnityEngine;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// A target that can <b>deflect a shot before it lands</b> — AS3 <c>UnitDron.udarBullet()</c>'s
    /// override (<c>fe/unit/UnitDron.as:319-354</c>), which for <c>dron3</c> returns <c>-1</c>
    /// without ever calling <c>super.udarBullet()</c>: no damage, no hit-avoidance roll, no
    /// damage spread, and the round keeps flying.
    ///
    /// <para><b>Why this is its own seam rather than <see cref="IDamageContextSink"/>.</b> The
    /// context sink is asked inside <c>DamageSystem.Apply</c>, <i>after</i> the avoidance roll and
    /// the damage spread and with the hit already committed to report time; a <c>true</c> there
    /// returns <see cref="DamageVerdict.Refused"/>, which consumes the round (AS3's <c>return 0</c>).
    /// The dron's <c>-1</c> is the opposite outcome for the projectile, so the projectile has to ask
    /// <i>before</i> it reports the hit at all. It also needs the round's velocity, which lives on
    /// the projectile and never reached the damage context.</para>
    ///
    /// <para><b>Asked by both shot paths</b> — <c>Projectile.HandleImpact</c> for flying rounds and
    /// <c>MeleeHitVolume.TryApplyUnitHit</c> for swings, since a melee swing is a <c>Bullet</c>
    /// with <c>tipBullet == 1</c> in the oracle.</para>
    /// </summary>
    public interface IProjectileDeflector
    {
        /// <summary>
        /// Inspect an incoming shot and, if this target elects to deflect it, apply its own reaction
        /// and return <c>true</c>. The caller then skips damage entirely, plays no material impact
        /// sound or sparks, and lets the round continue (AS3's <c>udarBullet</c> returning <c>-1</c>).
        /// </summary>
        /// <param name="context">The shot's damage context (weapon, melee flag, speed, flame).</param>
        /// <param name="projectileVelocityUnitsPerSecond">
        /// The round's current velocity in Unity units/s; zero for a melee sweep. The deflector
        /// converts it to AS3 px/frame for the perpendicular impulse.
        /// </param>
        /// <returns><c>true</c> when the shot was deflected; <c>false</c> to let it resolve normally.</returns>
        bool TryDeflectProjectile(in PFE.Systems.Weapons.DamageContext context,
                                  Vector2 projectileVelocityUnitsPerSecond);
    }
}
