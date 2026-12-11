namespace PFE.Sim.Physics
{
    /// <summary>
    /// The heavy-weapon movement penalty — AS3 <c>UnitPlayer.as:2488-2490</c>:
    /// <code>
    /// if(maxSpeed &gt; walkSpeed &amp;&amp; currentWeapon &amp;&amp; currentWeapon.massa &gt;= 0.1
    ///    &amp;&amp; this.pers.bigGunsSlow &gt; 0)
    /// {
    ///    maxSpeed *= 1 - currentWeapon.massa * this.pers.bigGunsSlow;
    /// }
    /// </code>
    ///
    /// <para><b>What it does.</b> A heavy weapon slows you down <i>while you are running</i>, by a
    /// fraction of its own mass. The <c>bigsize</c> perk sets <c>bigGunsSlow</c> to <b>0</b>
    /// (<c>&lt;sk id='bigGunsSlow' v0='1' v1='0'/&gt;</c>), which removes the penalty outright — that
    /// is the perk's whole payload, and it is paired with <c>drotMult</c> in the same row, so
    /// <c>bigsize</c> reads as "big guns no longer slow you down and you track faster with them".</para>
    ///
    /// <para><b>Why it is a pure rule.</b> Four conditions and a multiply, of which three are
    /// boundary tests — <c>&gt; walkSpeed</c>, <c>&gt;= 0.1</c>, <c>&gt; 0</c> — and a mutant that
    /// loosens any of them (to <c>&gt;=</c>, <c>&gt; 0.1</c>, or <c>&gt;= 0</c>) still behaves
    /// identically for every value in the middle of the range. The only way to catch that is to assert
    /// the boundaries themselves, which needs the rule to be callable with no controller, no motor and
    /// no scene.</para>
    ///
    /// <para><b>The mass is AS3's <c>massa</c>, already divided by 50</b> (<c>Weapon.as:715-721</c>).
    /// That is why the gate is <c>0.1</c> and not <c>5</c>: a row with <c>&lt;phis massa='15'&gt;</c>
    /// is <c>0.3</c> here. A row that authored no <c>massa</c> is <c>0</c> and never reaches the
    /// gate.</para>
    /// </summary>
    public static class HeavyWeaponSpeedMath
    {
        /// <summary>
        /// The mass at which the penalty starts — AS3's literal <c>0.1</c>, i.e. an authored
        /// <c>&lt;phis massa&gt;</c> of <b>5</b>. A lighter weapon is free.
        /// </summary>
        public const float MinimumWeaponMass = 0.1f;

        /// <summary>
        /// <paramref name="maxSpeed"/> after the heavy-weapon penalty. Returns it unchanged unless all
        /// four of the oracle's conditions hold.
        /// </summary>
        /// <param name="maxSpeed">The speed the run/crouch/swim ladder produced.</param>
        /// <param name="walkSpeed">AS3 <c>walkSpeed</c> — the "are you running" comparison.</param>
        /// <param name="weaponMass">AS3 <c>currentWeapon.massa</c>, i.e. <c>&lt;phis massa&gt; / 50</c>.</param>
        /// <param name="bigGunsSlow"><c>Pers.bigGunsSlow</c>: 1 by default, 0 with the <c>bigsize</c> perk.</param>
        public static float Apply(float maxSpeed, float walkSpeed, float weaponMass, float bigGunsSlow)
        {
            // `maxSpeed > walkSpeed` — running only. Strict, so a walk is never penalised even with the
            // heaviest gun, which is the oracle's own behaviour and the reason a player carrying a
            // minigun can still walk normally.
            if (maxSpeed <= walkSpeed) return maxSpeed;

            // `currentWeapon.massa >= 0.1` — inclusive. A weapon at exactly 0.1 (authored massa 5) IS
            // penalised; `>` would silently exempt it.
            if (weaponMass < MinimumWeaponMass) return maxSpeed;

            // `pers.bigGunsSlow > 0` — the perk's off switch. At 0 the multiply below would be `1 - 0`,
            // a no-op, but the oracle still short-circuits and the guard is what the perk flips.
            if (bigGunsSlow <= 0f) return maxSpeed;

            return maxSpeed * (1f - weaponMass * bigGunsSlow);
        }
    }
}
