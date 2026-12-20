namespace PFE.Systems.Combat
{
    /// <summary>
    /// AS3's <c>explBlast()</c> geometry (<c>weapon/Bullet.as:796-874</c>) reduced to the three numbers
    /// the port needs per target: the effective radius, the catch test, and the radial knock magnitude.
    ///
    /// <para><b>Why this exists at all.</b> The port modelled a blast as one reported AoE hit and, as a
    /// consequence, had no per-target radius and no knockback — the oracle's blast spawns one child
    /// <c>Bullet</c> per unit, aimed away from the centre, and that child is what pushes the target:
    /// <c>Unit.otbros()</c> reads <c>knockx/knocky</c> off it (<c>Unit.as:4255-4256</c>). Those two
    /// values are derived from the blast's own radius and the target's <c>scX</c>, so this file is that
    /// derivation on its own, Unity-free and executable from a console harness.</para>
    ///
    /// <para><b>The radius is per target, and that is the oracle, not a refinement.</b>
    /// <c>explBlast()</c> passes <c>this.explRadius + _loc3_.scX</c> to <c>explBullet()</c>
    /// (<c>:813</c>), so a wide unit is caught further out <i>and</i> takes less falloff at the same
    /// distance. <c>explGas()</c> does <b>not</b> widen (<c>:768</c> compares against
    /// <c>this.explRadius</c> alone), which is why the callers only widen for a blast-shaped pulse.</para>
    ///
    /// <para><b>The knock magnitude falls off with distance.</b> From <c>explBullet():843-861</c>:</para>
    /// <code>
    /// vel     = param3 * (1 + d / param3 * 4) / 3;
    /// dx      = param1 / d * param3 / 3;          // param1 = targetX - blastX
    /// knockx  = dx / vel;
    /// </code>
    /// <para>which simplifies to <c>knockx = (param1 / d) / (1 + 4d/param3)</c> — a unit direction
    /// scaled by <c>1 / (1 + 4d/r)</c>. So a target at the rim is pushed at a fifth of the strength of
    /// one at the centre, and <c>otbros</c> (the weapon's <c>@knock</c>, or <c>10</c> for an
    /// <c>iExpl</c> blast) is the common multiplier.</para>
    ///
    /// <para><b>The player branch is a no-op, and it is documented rather than implemented.</b>
    /// <c>explBlast():821-834</c> runs <c>norma({x: knockx, y: knocky}, 10)</c> for the player, i.e. it
    /// <i>caps</i> the vector at magnitude 10 (<c>Obj.as:248-257</c> scales only when the magnitude is
    /// larger). The magnitude here is always <c>≤ 1</c>, so the cap can never bind; the player branch's
    /// only live effect is the <c>autoExpl</c> damage multiplier, which the callers already apply.</para>
    /// </summary>
    public static class ExplosionBlastRules
    {
        /// <summary>
        /// AS3's literal <c>4</c> in <c>vel = param3 * (1 + d / param3 * 4) / 3</c>
        /// (<c>Bullet.as:848</c>) — the slope of the knock falloff.
        /// </summary>
        public const float KnockDistanceStep = 4f;

        /// <summary>
        /// AS3's per-target blast radius — <c>this.explRadius + _loc3_.scX</c>
        /// (<c>weapon/Bullet.as:813</c>), where <c>scX</c> is the target's collision-box width.
        ///
        /// <para>The port feeds the target collider's own width in the same units, so the sum means the
        /// same thing: how far from the blast centre the target's own body reaches.</para>
        /// </summary>
        public static float PerTargetRadius(float blastRadius, float targetWidth)
            => blastRadius + targetWidth;

        /// <summary>
        /// <c>explBullet()</c>'s <c>if(_loc4_ &lt; param3)</c> gate (<c>Bullet.as:844</c>) — a target
        /// at or beyond the (per-target) radius is not caught at all, rather than caught for zero.
        /// </summary>
        public static bool Catches(float distance, float radius)
            => radius > 0f && distance < radius;

        /// <summary>
        /// The magnitude the blast's child-bullet direction is scaled by —
        /// <c>1 / (1 + 4 * d / r)</c>, the simplification of <c>knockx = dx / vel</c> documented on the
        /// class.
        ///
        /// <para><b>A target exactly at the centre has no direction but does have a magnitude.</b>
        /// AS3 divides by <c>d</c> twice there and produces <c>NaN</c>; the port answers <c>1</c> (the
        /// limit of the falloff) so the caller can pick any direction it likes — a degenerate
        /// centre distance is not a real contact, and <c>NaN</c> in a velocity is not a behaviour.</para>
        /// </summary>
        public static float KnockScale(float distance, float radius)
        {
            if (radius <= 0f) return 0f;
            if (distance <= 0f) return 1f;

            return 1f / (1f + KnockDistanceStep * distance / radius);
        }
    }
}
