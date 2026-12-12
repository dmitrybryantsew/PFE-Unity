namespace PFE.Systems.Effects
{
    /// <summary>
    /// <c>inhibitor</c>'s two rules: <b>who</b> a pulse slows (<c>Effect.as:458-467</c>) and <b>how much</b>
    /// a slowed unit is slowed (<c>Unit.as:2008-2012</c>).
    ///
    /// <para><b>Unity-free and static on purpose</b>, like <c>SpellEffectMath</c>: the aura needs the
    /// room's unit list and the movement multiplier needs a motor, so neither can run in the offline
    /// harness — but the numbers and the exclusion set can, and they are the parts that are easy to get
    /// wrong in a way no round-trip catches.</para>
    ///
    /// <para><b>The effect is an aura on the caster, not a debuff on the target.</b>
    /// <c>cast_slow</c> calls <c>owner.addEffect("inhibitor", rad * power)</c>
    /// (<c>Spell.as:420-426</c>), so the effect belongs to the <i>caster</i> and re-slows everyone around
    /// it once per second for the effect's lifetime (<c>&lt;eff id='inhibitor' t='60'&gt;</c>,
    /// <c>AllData.as:5912</c> — two pulses at <c>t % 30 == 0</c>). Nothing is ever written on the
    /// victim's effect set, which is why <c>sp_slow</c> leaves no dispellable debuff behind.</para>
    /// </summary>
    public static class InhibitorAuraMath
    {
        /// <summary>
        /// <c>_loc1_.slow = 40</c> — the value every pulse writes, in <b>30 Hz frames</b>.
        ///
        /// <para><b>A plain assignment, not a maximum.</b> The oracle writes the literal every time, so
        /// a unit already at a longer slow is <i>shortened</i> to 40. Taking the max would be a
        /// "correction" that changes behaviour for any future effect with a longer slow.</para>
        ///
        /// <para><b>40 is longer than the 30-frame pulse interval on purpose.</b> The aura re-arms once
        /// per second and the slow lasts 1.33 s, so a unit that stays in range is continuously slowed
        /// with no gap; a value below 30 would make the slowdown pulse visibly.</para>
        /// </summary>
        public const int SlowFrames = 40;

        /// <summary>
        /// <c>if(this.slow &gt; 0) { dx *= 0.75; dy *= 0.75; }</c> (<c>Unit.as:2008-2012</c>) — the last
        /// thing <c>forces()</c> does before <c>run()</c> integrates the position.
        ///
        /// <para><b>Applied after the speed clamp, not before.</b> The oracle clamps inside its force
        /// computation and then scales, so a slowed unit's terminal speed is genuinely three quarters of
        /// its maximum rather than being re-clamped back up to it.</para>
        /// </summary>
        public const float SlowMultiplier = 0.75f;

        /// <summary>
        /// <c>Effect.secEffect</c>'s per-unit test (<c>Effect.as:459-463</c>):
        /// <code>
        /// this.owner.isMeet(u) &amp;&amp; u.fraction != this.owner.fraction
        ///     &amp;&amp; u.rasst2 &lt; this.val * this.val
        /// </code>
        ///
        /// <para><b><c>isMeet</c> expanded, in the oracle's own terms</b> (<c>Unit.as:2160-2163</c>):
        /// <c>u != null &amp;&amp; loc == u.loc &amp;&amp; !u.disabled &amp;&amp; !u.trigDis &amp;&amp;
        /// u.sost != 4 &amp;&amp; u != this</c>. The two flags the port has no equivalent for are the
        /// caller's <paramref name="eligible"/>: they are <b>not</b> folded in here, because a parameter
        /// that is always <c>true</c> at every call site would be a condition no input can falsify.</para>
        ///
        /// <para><b>The boundary is strict (<c>&lt;</c>).</b> A unit at exactly <c>val</c> from the caster
        /// is not slowed — the oracle compares squared distance against <c>val²</c>, so this is the
        /// circle's edge and not a tolerance.</para>
        /// </summary>
        /// <param name="sameRoom">AS3 <c>loc == u.loc</c> — a caster's aura does not cross rooms.</param>
        /// <param name="isSelf">AS3 <c>u != this</c>.</param>
        /// <param name="alive">AS3 <c>u.sost != 4</c> — a corpse is not slowed.</param>
        /// <param name="otherFaction">AS3 <c>u.fraction != owner.fraction</c>. <b>Strict</b> inequality:
        /// an allied unit is skipped, so this is an enemy-only aura despite the name.</param>
        /// <param name="eligible">The <c>!disabled &amp;&amp; !trigDis</c> half of <c>isMeet</c>, which the
        /// caller answers because the port has no such flags on <c>UnitController</c>.</param>
        /// <param name="squaredDistance">AS3 <c>u.rasst2</c>, in square pixels.</param>
        /// <param name="radius">The effect's <c>val</c> — <c>rad * power</c> at cast time, already in
        /// pixels because <c>sp_slow</c>'s <c>rad</c> is 200.</param>
        public static bool ShouldSlow(
            bool sameRoom,
            bool isSelf,
            bool alive,
            bool otherFaction,
            bool eligible,
            float squaredDistance,
            float radius)
        {
            if (!sameRoom || isSelf || !alive || !otherFaction || !eligible) return false;

            // A non-positive radius slows nobody. The oracle would answer `d² < 0` = false anyway, but
            // stating it keeps a NaN radius (from a spell row with no `rad`) out of the comparison.
            if (!(radius > 0f)) return false;

            return squaredDistance < radius * radius;
        }

        /// <summary>
        /// One frame of the slow countdown — <c>if(this.slow &gt; 0) --this.slow;</c>
        /// (<c>Unit.as:3210-3212</c>), which AS3 runs once per unit frame in <c>step()</c>.
        /// </summary>
        /// <returns>The next value; never below zero.</returns>
        public static int Decay(int frames) => frames > 0 ? frames - 1 : 0;
    }
}
