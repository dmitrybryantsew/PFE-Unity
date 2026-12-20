namespace PFE.Sim.Units
{
    /// <summary>
    /// The robot family's secondary-weapon level scaling — the two subclass <c>setLevel</c>
    /// overrides that differ from <c>Unit.as</c>'s base <c>1 + level * 0.07</c>:
    ///
    /// <list type="bullet">
    /// <item><description><c>UnitGutsy.as:53-60</c> — <c>dopWeapon.damage *= 1 + level * 0.12;</c></description></item>
    /// <item><description><c>UnitSentinel.as:42-49</c> — <c>dopWeapon.damage *= 1 + level * 0.1;</c></description></item>
    /// </list>
    ///
    /// <para>Both are gated on <c>dopWeapon.tip == 0</c> (<c>WeaponType.Internal</c> in the port) and
    /// apply to the secondary mount only (<c>robofire</c> / <c>robomlau</c>). The primary weapon keeps
    /// the base 7 % scale.</para>
    /// </summary>
    public static class RobotWeaponScalingRules
    {
        /// <summary><c>UnitGutsy.as:58</c> — the flamethrower's per-level factor.</summary>
        public const float FlamerSecondaryPerLevel = 0.12f;

        /// <summary><c>UnitSentinel.as:47</c> — the rocket launcher's per-level factor.</summary>
        public const float RocketSecondaryPerLevel = 0.10f;

        /// <summary><c>UnitGutsy.as:29-32</c> — the <c>tr == 1</c> variant doubles the flamethrower.</summary>
        public const float GutsyVariantFlamerScale = 2f;

        public static float FlamerSecondaryScale(int level)
            => 1f + PositiveLevel(level) * FlamerSecondaryPerLevel;

        public static float RocketSecondaryScale(int level)
            => 1f + PositiveLevel(level) * RocketSecondaryPerLevel;

        /// <summary>
        /// Compose the per-instance factors in AS3's order: variant constructor (<c>*= 2</c>),
        /// <c>setLevel</c>, then <c>setHero</c>. The port stamps them onto one
        /// <c>DamageScale</c>, so the product is written once and is idempotent on a re-equip.
        /// </summary>
        public static float ComposeDamageScale(float variantScale, float levelScale, float eliteScale)
            => variantScale * levelScale * eliteScale;

        static int PositiveLevel(int level) => level > 0 ? level : 0;
    }
}
