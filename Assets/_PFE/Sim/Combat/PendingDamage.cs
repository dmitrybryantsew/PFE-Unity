using UnityEngine;
using PFE.Systems.Weapons;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// One hit that a damage source has <b>reported</b>, waiting for the tick that resolves it.
    ///
    /// <para><b>Why a queue exists.</b> AS3 resolved damage inline, at the moment of contact, because
    /// <c>World.step()</c> was the only clock and everything in it was already ordered. The port runs a
    /// fixed-step simulation with an explicit system order, so a hit is a <i>fact to be recorded</i> and
    /// the reduction is a step to be executed вЂ” at <c>SimTickOrder.Damage</c>, after every damage
    /// source has finished moving for the tick. Resolving inline instead would make the result depend on
    /// the order the physics engine happened to report contacts in, which is neither reproducible nor
    /// replicable across peers.</para>
    ///
    /// <para>Everything here is a value or a reference that is safe to hold for one tick: the
    /// <see cref="DamageContext"/> is a readonly struct, and <see cref="Target"/> is re-checked for
    /// liveness at drain time because it may have died earlier in the same drain.</para>
    /// </summary>
    public readonly struct PendingDamage
    {
        /// <summary>Weapon payload вЂ” damage, type, pierce, crit, faction. Copied, not referenced.</summary>
        public readonly DamageContext Context;

        /// <summary>The unit this hit lands on. May be dead or destroyed by drain time; re-check.</summary>
        public readonly IDamageable Target;

        /// <summary>
        /// The unit that delivered this hit, when the reporter has it in hand (melee volumes resolve
        /// their owner from the hierarchy; the player's unarmed strike uses it for AS3's
        /// <c>retDamage</c> reflection, <c>Unit.as:4081-4084</c>). Null when unknown.
        /// </summary>

        /// <summary>Where the hit is reported from, for the floating-number message.</summary>
        public readonly Vector3 ImpactPosition;

        /// <summary>
        /// True for an AoE blast. Blasts read <see cref="DamageContext.ExplosionDamage"/> and scale it by
        /// distance falloff and the faction multiplier; direct hits read
        /// <see cref="DamageContext.BaseDamage"/>.
        /// </summary>
        public readonly bool IsExplosion;

        /// <summary>Blast centre. Unused for a direct hit.</summary>
        public readonly Vector3 ExplosionCentre;

        /// <summary>Blast radius. Unused for a direct hit.</summary>
        public readonly float ExplosionRadius;

        /// <summary>
        /// Per-target friendly-fire scale, from <c>FactionRule.ExplosionMultiplier</c>. Applied to the
        /// blast damage <b>before</b> crit, so a same-faction target gets a quarter-strength crit rather
        /// than a full-strength one truncated afterwards. 1 is the no-faction case.
        /// </summary>
        public readonly float FactionMultiplier;

        /// <summary>
        /// The <b>blast shape's</b> throw strength вЂ” AS3 <c>Bullet.otbros</c> as the child bullet
        /// <c>explBlast()</c> spawns carries it (<c>weapon/Bullet.as:862</c>, from
        /// <c>Weapon.setBullet():1671</c> or <c>Unit.explosion()</c>'s <c>param5</c>,
        /// <c>Unit.as:3345</c>). Zero means this blast does not push.
        /// </summary>
        /// <remarks>
        /// <para><b>Why it is not <see cref="DamageContext.Knockback"/>.</b> That field is the
        /// <i>direct-hit</i> throw <c>udarBullet</c> applies. A blast reaches <c>damage()</c> without
        /// <c>udarBullet</c> вЂ” so it takes no direct throw at all вЂ” and pushes through a separate
        /// mechanism: one radial child bullet per target, whose <c>knockx/knocky</c> are
        /// <c>dx / vel</c> and whose own <c>otbros</c> is what gets multiplied in
        /// (<c>Unit.as:4255-4256</c>). The two values coincide for a weapon blast and <b>do not</b> for
        /// a mine: <c>Mine.dropLoot()</c> passes its own <c>otbros1</c> into
        /// <c>Unit.explosion()</c> (<c>Mine.as:258</c>), and an <c>iExpl</c> blast hard-codes
        /// <c>10</c> (<c>Bullet.as:698</c>). Keeping it per-hit also lets a <b>gas</b> pulse carry
        /// zero, which is the oracle: <c>explGas()</c> never calls <c>otbros</c>.</para>
        ///
        /// <para><b>The magnitude is computed, not copied.</b> The child-bullet direction is a unit
        /// vector scaled by <c>1 / (1 + 4d/r)</c>, so this field is the <i>ceiling</i> вЂ” what a target
        /// at the blast centre would receive. <c>DamageSystem</c> applies the distance falloff
        /// (<see cref="PFE.Systems.Combat.ExplosionBlastRules.KnockScale"/>) and the oracle's own
        /// <c>otbros</c> jitter, in the same order the child bullet would.</para>
        /// </remarks>
        public readonly float BlastKnockback;

        /// <summary>
        /// Whether this blast-shaped hit runs AS3's <c>explBlast()</c> rather than <c>explGas()</c> вЂ”
        /// the one bit of <see cref="PFE.Systems.Weapons.ExplosionShape"/> the resolver needs.
        /// </summary>
        /// <remarks>
        /// <para><b>What it changes, and what it does not.</b> It does not change the damage formula:
        /// both shapes apply the same plateau falloff to <c>ExplosionDamage</c> with the same spread
        /// draw. It changes two geometry facts the oracle's two functions disagree about:</para>
        /// <list type="bullet">
        ///   <item><description><b>The radius is per target.</b> <c>explBlast()</c> passes
        ///     <c>explRadius + _loc3_.scX</c> (<c>Bullet.as:813</c>); <c>explGas()</c> compares an
        ///     unwidened <c>explRadius</c> (<c>:768</c>). See
        ///     <c>DamageSystem.EffectiveBlastRadius</c>.</description></item>
        ///   <item><description><b>Only a blast throws.</b> <c>explBlast()</c> spawns a child bullet per
        ///     unit and that bullet reaches <c>Unit.otbros()</c>; <c>explGas()</c> calls
        ///     <c>unit.damage()</c> directly and never does (<c>:747-794</c>). See
        ///     <see cref="BlastKnockback"/>.</description></item>
        /// </list>
        /// </remarks>
        public readonly bool IsBlastShape;

        /// <summary>
        /// How far the round had flown when it reported this hit, in <b>pixels</b> вЂ” AS3
        /// <c>Bullet.dist</c>. The one hit-time input to
        /// <see cref="HitAvoidance.RollsHit"/>; everything else about avoidance is a property of the
        /// shot and lives on <see cref="Context"/>. <c>0</c> for a melee sweep and for anything that
        /// does not travel, which is correct вЂ” the oracle's melee branch has no distance term.
        /// </summary>
        public readonly float TravelDistancePixels;

        /// <summary>
        /// This hit reaches the target through AS3's <c>Unit.damage()</c> <b>directly</b>, not through
        /// <c>udarBullet</c> вЂ” so the resolver must take <b>none</b> of the three things
        /// <c>udarBullet</c> owns: the hit-avoidance roll (<c>:4072</c>), the damage-spread roll
        /// (<c>:4085</c>), and the knockback throw <c>otbros</c> (<c>:4091</c>).
        ///
        /// <para><b>It is a fact about the call path, and it is NOT the same as "no spread".</b> AS3
        /// has a second spread with the identical shape at <c>Bullet.explGas():763</c>, applied inline
        /// before the blast calls <c>damage()</c>; and the <c>explTip 1</c> shape reaches the
        /// <c>udarBullet</c> spread anyway, through the child bullet <c>explBullet</c> spawns. So a
        /// blast skips <i>this</i> spread and still takes one. The variance question is asked
        /// separately, through <see cref="SkipsDamageVariance"/> вЂ” reading this flag as "no spread" is
        /// exactly the mistake this name used to invite.</para>
        /// </summary>
        /// <remarks>
        /// <para><b>AS3 has two damage entry shapes and this is the second one.</b> <c>udarBullet</c>
        /// (<c>Unit.as:4067</c>) is the shot path: it rolls <c>miss</c>/<c>precision</c>/<c>dodge</c>,
        /// then spreads the damage by <c>Math.random() * 0.6 + 0.7</c> (<c>:4085</c>), then calls
        /// <c>damage()</c>, then throws the target with <c>otbros()</c> (<c>:4091</c>). Everything that
        /// reaches <c>damage()</c> <i>without</i> going through <c>udarBullet</c> therefore skips all
        /// three: the explosion path (<c>Bullet.explRun</c>), a prop impact (<c>Unit.udarBox</c>,
        /// <c>:4237</c>) and a floor trap (<c>Trap.as:188</c>).</para>
        ///
        /// <para><b>One predicate, three gates, and that is the point.</b> <c>otbros</c> is called from
        /// exactly one place in the whole oracle вЂ” <c>:4091</c>, inside <c>udarBullet</c> вЂ” so "no
        /// <c>udarBullet</c>" and "no throw" are the same fact, not two rules that happen to agree. This
        /// flag is that fact; <c>DamageSystem</c> reads it at the avoidance and knockback gates. Gating
        /// the knockback on <c>IsExplosion</c> instead (which is what the code did before a second
        /// non-<c>udarBullet</c> caller existed) is correct for blasts and silently wrong for a crate
        /// impact: the impact would take a knockback draw the oracle never takes, and because its impulse
        /// is zero nothing visible would reveal it.</para>
        ///
        /// <para><b>Why a flag rather than "explosions skip both".</b> That was the previous shape of
        /// this code, and it read as a fact about explosions when the real rule is a fact about the
        /// <i>call path</i>. A contact hit written against <see cref="IsExplosion"/> would have had to
        /// claim to be a blast вЂ” which also switches the damage source to
        /// <c>ExplosionDamage</c> and applies distance falloff вЂ” so the two had to be separated before
        /// a second non-<c>udarBullet</c> caller could exist.</para>
        /// </remarks>
        public readonly bool ReachedDamageWithoutUdarBullet;

        /// <summary>
        /// Whether the damage spread (<c>Math.random() * 0.6 + 0.7</c>) is skipped for this hit.
        ///
        /// <para><b>Not the same question as
        /// <see cref="ReachedDamageWithoutUdarBullet"/>, and the difference is one caller.</b> AS3 has
        /// the spread at <b>two</b> sites with the same shape: <c>udarBullet():4085</c> and
        /// <c>explGas():763</c>. So:</para>
        /// <list type="bullet">
        ///   <item><description><b>Direct</b> вЂ” takes the <c>udarBullet</c> spread. <c>false</c>.</description></item>
        ///   <item><description><b>Contact</b> (a prop impact, <c>udarBox</c>) вЂ” reaches <c>damage()</c>
        ///     directly and <c>udarBox</c> has no spread of its own. <c>true</c>. This is the only path
        ///     in the oracle with no spread anywhere, which is why the flag exists at all.</description></item>
        ///   <item><description><b>Explosion</b> вЂ” <c>explGas</c> applies its own inline spread
        ///     (<c>:763</c>), and an <c>explTip 1</c> blast takes the <c>udarBullet</c> spread through
        ///     the child bullet <c>explBullet()</c> spawns. <c>false</c>.</description></item>
        /// </list>
        ///
        /// <para>The port models a blast as one reported hit rather than as a child bullet, so
        /// "the spread applies" has to be stated here instead of falling out of the second bullet's
        /// journey. Both of the oracle's routes lead to the same multiplier.</para>
        /// </summary>
        public readonly bool SkipsDamageVariance;

        /// <summary>
        /// Whether this hit arrived on a <b>bullet</b> вЂ” AS3's <c>param3</c> being non-null in
        /// <c>Unit.damage()</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Not the same question as <see cref="ReachedDamageWithoutUdarBullet"/>, and the
        /// difference is melee.</b> That flag is "did this come through <c>udarBullet</c>", and the port
        /// maps melee onto <see cref="Direct"/>, which sets it <c>false</c> вЂ” so reading it as "has a
        /// bullet" would say <i>yes</i> for a sword. AS3 disagrees: <c>Unit.udarUnit()</c> calls
        /// <c>damage((...), param1.currentWeapon.tipDamage)</c> at <c>:4162</c> with <b>two</b>
        /// arguments, so <c>param3</c> is null and a melee hit takes the no-bullet branch. The two facts
        /// genuinely differ, which is why this is its own field rather than a negation of that one.</para>
        ///
        /// <para>What reads it: the blood spray, whose two anchors are selected by exactly this test вЂ”
        /// a bullet throws the spray from its own contact point with the round's velocity, everything
        /// else drops it from the target's mid-height with none (<c>Unit.as:3863-3874</c>).</para>
        /// </remarks>
        public readonly bool HasBullet;

        /// <summary>
        /// Whether this hit is the <c>param4 = true</c> shape of <c>Unit.damage()</c> вЂ” a periodic
        /// effect payload or an environmental tick, which grants <b>no</b> stagger
        /// (<c>Effect.as:417/423/434/438</c>, <c>Unit.as:3186</c>). Stamped onto the resolved
        /// <see cref="DamageOutcome"/> by <c>DamageSystem</c> so the target's controller can pass it as
        /// <c>suppress</c> to <c>StaggerMath.FromDamage</c>.
        /// </summary>
        public readonly bool SuppressStagger;

        /// <summary>
        /// The delivering bullet's position at the moment of contact, in Unity world space вЂ” AS3's
        /// <c>param3.X</c>/<c>param3.Y</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Read only when <see cref="HasBullet"/>, and it is not
        /// <see cref="ImpactPosition"/>.</b> That field is documented as the floating-number position
        /// and is fed the <i>target's</i> transform by both of its callers; this one is the projectile's
        /// own contact point, which is what AS3's <c>param3.X/Y</c> holds. For a unit they differ by the
        /// target's half-height вЂ” blood from the boots instead of the wound вЂ” so a consumer that reads
        /// this without checking <see cref="HasBullet"/> gets a plausible wrong anchor. When there is no
        /// bullet it falls back to the impact position rather than to the origin, because the origin is a
        /// real place in room-local pixels and would fail more quietly, not less.</para>
        /// </remarks>
        public readonly Vector3 BulletPosition;

        /// <summary>
        /// The entity that caused this hit, when one exists вЂ” AS3 <c>param1.owner</c> in
        /// <c>Unit.udarBullet</c>'s retaliation block (<c>Unit.as:4081</c>):
        /// <c>if(this.retDamage &amp;&amp; param1.retDam &amp;&amp; Boolean(param1.owner))
        /// param1.owner.udarUnit(this);</c>.
        /// </summary>
        /// <remarks>
        /// A live reference rather than an <see cref="PFE.Core.Ids.EntityId"/> because the source
        /// (projectile or melee volume) already holds the shooter and the target is asked to call back
        /// into it directly. When this is null the resolver falls back to
        /// <see cref="DamageContext.OwnerId"/> through the entity registry.
        /// </remarks>
        public readonly object Attacker;

        private PendingDamage(
            in DamageContext context,
            IDamageable target,
            Vector3 impactPosition,
            bool isExplosion,
            Vector3 explosionCentre,
            float explosionRadius,
            float factionMultiplier,
            float blastKnockback,
            bool isBlastShape,
            float travelDistancePixels,
            bool reachedDamageWithoutUdarBullet,
            bool skipsDamageVariance,
            Vector3? bulletPosition,
            object attacker,
            bool suppressStagger = false)
        {
            Context                       = context;
            Target                        = target;
            Attacker                      = attacker;
            ImpactPosition                = impactPosition;
            IsExplosion                   = isExplosion;
            ExplosionCentre               = explosionCentre;
            ExplosionRadius               = explosionRadius;
            FactionMultiplier             = factionMultiplier;
            BlastKnockback                = blastKnockback;
            IsBlastShape                  = isBlastShape;
            TravelDistancePixels          = travelDistancePixels;
            ReachedDamageWithoutUdarBullet = reachedDamageWithoutUdarBullet;
            SkipsDamageVariance           = skipsDamageVariance;
            HasBullet                     = bulletPosition.HasValue;
            BulletPosition                = bulletPosition ?? impactPosition;
            SuppressStagger               = suppressStagger;
        }

        /// <summary>A single-target hit вЂ” a bullet, a melee sweep, anything that reads <c>BaseDamage</c>.</summary>
        /// <param name="travelDistancePixels">
        /// Distance flown, in pixels вЂ” AS3 <c>Bullet.dist</c>. Defaults to <c>0</c>, which is right for
        /// a melee sweep and for a hitscan; a projectile should pass its own.
        /// </param>
        /// <param name="bulletPosition">
        /// The delivering bullet's contact point, when there is one вЂ” AS3's <c>param3</c>. Null (the
        /// default) means "no bullet", which is the truth for a melee sweep and for a hitscan. One
        /// parameter rather than a flag plus a vector, because the existence of the bullet and its
        /// position are the same fact and cannot disagree if they travel together.
        /// </param>
        public static PendingDamage Direct(
            in DamageContext context, IDamageable target, Vector3 impactPosition,
            float travelDistancePixels = 0f, Vector3? bulletPosition = null,
            object attacker = null)
            => new PendingDamage(context, target, impactPosition,
                                 isExplosion: false,
                                 explosionCentre: impactPosition,
                                 explosionRadius: 0f,
                                 factionMultiplier: 1f,
                                 blastKnockback: 0f,
                                 isBlastShape: false,
                                 travelDistancePixels: travelDistancePixels,
                                 reachedDamageWithoutUdarBullet: false,
                                 skipsDamageVariance: false,
                                 bulletPosition: bulletPosition,
                                 attacker: attacker);

        /// <summary>
        /// A prop impact or any other hit that reaches <c>Unit.damage()</c> without a bullet вЂ” AS3
        /// <c>Unit.udarBox</c> (<c>Unit.as:4237</c>).
        /// </summary>
        /// <remarks>
        /// <b>Not an explosion and not a shot.</b> It reads <c>BaseDamage</c> like
        /// <see cref="Direct"/>, but takes neither the avoidance roll nor the damage-spread roll,
        /// because <c>udarBox</c> calls <c>damage()</c> directly and has no spread of its own. See
        /// <see cref="ReachedDamageWithoutUdarBullet"/> and <see cref="SkipsDamageVariance"/> for the
        /// citations вЂ” this is the only path in the oracle that skips the spread, so the two flags
        /// happen to agree here and diverge everywhere else.
        /// </remarks>
        /// <param name="suppressStagger">
        /// <c>true</c> for the <c>param4 = true</c> shape вЂ” a periodic effect payload or environmental
        /// tick (<c>ReportEffectDamage</c>), which grants no stagger.
        /// </param>
        public static PendingDamage Contact(
            in DamageContext context, IDamageable target, Vector3 impactPosition,
            bool suppressStagger = false)
            => new PendingDamage(context, target, impactPosition,
                                 isExplosion: false,
                                 explosionCentre: impactPosition,
                                 explosionRadius: 0f,
                                 factionMultiplier: 1f,
                                 blastKnockback: 0f,
                                 isBlastShape: false,
                                 travelDistancePixels: 0f,
                                 reachedDamageWithoutUdarBullet: true,
                                 skipsDamageVariance: true,
                                 bulletPosition: null,
                                 attacker: null,
                                 suppressStagger: suppressStagger);

        /// <summary>
        /// An AoE blast against one target in range. The caller has already enumerated the overlap and
        /// computed the per-target <paramref name="factionMultiplier"/>; the system owns the falloff.
        /// </summary>
        /// <param name="explosionRadius">
        /// The blast's <b>nominal</b> radius, as the weapon authors it. The resolver widens it per
        /// target when <paramref name="isBlastShape"/> is set вЂ” AS3
        /// <c>explRadius + _loc3_.scX</c> (<c>Bullet.as:813</c>) вЂ” because the target's own width is a
        /// property of the target, not of the blast, and a caller that had to fold it in would have to
        /// re-derive the same geometry in three places.
        /// </param>
        /// <param name="blastKnockback">
        /// AS3 <c>otbros</c> for the blast shape вЂ” see <see cref="BlastKnockback"/>. <c>0</c> for a gas
        /// pulse and for a blast authored with no <c>@knock</c>.
        /// </param>
        /// <param name="isBlastShape">
        /// <c>explBlast</c> rather than <c>explGas</c> вЂ” see <see cref="IsBlastShape"/>. The caller
        /// derives it from <see cref="PFE.Systems.Weapons.ExplosionPulseRules.ShapeFor"/>, because only
        /// it knows which pulse of a train this hit belongs to.
        /// </param>
        /// <remarks>
        /// <para><b>A blast is never subject to hit avoidance, and that is the oracle.</b> AS3's
        /// explosion path (<c>Bullet.explRun</c>, <c>weapon/Bullet.as:763-789</c>) calls
        /// <c>unit.damage()</c> directly; the <c>udarBullet</c> conjunction вЂ” and therefore every
        /// <c>miss</c>, <c>precision</c> and <c>dodge</c> term вЂ” is skipped entirely. So
        /// <see cref="TravelDistancePixels"/> is unused on this path and the resolver must not roll for
        /// it.</para>
        ///
        /// <para><b>But it DOES take the damage spread</b>, which is why
        /// <see cref="SkipsDamageVariance"/> is <c>false</c> here and not a copy of
        /// <see cref="ReachedDamageWithoutUdarBullet"/>. The oracle reaches the spread twice over:
        /// inline at <c>explGas():763</c>, and вЂ” for the <c>explTip 1</c> shape вЂ” through the child
        /// bullet's own <c>udarBullet</c> (<c>:4085</c>). Both routes produce the same
        /// <c>Г—0.7..1.3</c> multiplier, so modelling the blast as one reported hit does not change the
        /// answer.</para>
        /// </remarks>
        public static PendingDamage Explosion(
            in DamageContext context,
            IDamageable target,
            Vector3 targetPosition,
            Vector3 explosionCentre,
            float explosionRadius,
            float factionMultiplier = 1f,
            float blastKnockback = 0f,
            bool isBlastShape = false)
            => new PendingDamage(context, target, targetPosition,
                                 isExplosion: true,
                                 explosionCentre: explosionCentre,
                                 explosionRadius: explosionRadius,
                                 factionMultiplier: factionMultiplier,
                                 blastKnockback: blastKnockback,
                                 isBlastShape: isBlastShape,
                                 travelDistancePixels: 0f,
                                 reachedDamageWithoutUdarBullet: true,
                                 skipsDamageVariance: false,
                                 // A blast reaches damage() through explRun with no bullet object, and
                                 // AS3's blood block reads that same absence вЂ” a grenade spatters, its
                                 // shrapnel sprays.
                                 bulletPosition: null,
                                 attacker: null);
    }
}
