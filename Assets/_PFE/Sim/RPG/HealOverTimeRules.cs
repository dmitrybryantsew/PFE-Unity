namespace PFE.Sim.RPG
{
    /// <summary>
    /// The <b>timed</b> half of a healing item — AS3 <c>UnitPlayer.actions()</c>,
    /// <c>UnitPlayer.as:953-962</c>:
    /// <code>
    /// if(this.healhp > 0)
    /// {
    ///    this.healhp -= this.pers.healMult / 5 * this.pers.metaMult;
    ///    hp += this.pers.healMult / 5 * this.pers.metaMult;
    ///    if(hp &gt; maxhp - this.rad)
    ///    {
    ///       hp = maxhp - this.rad;
    ///    }
    /// }
    /// </code>
    ///
    /// <para><b>What it is.</b> A health potion is two heals, not one. <c>@hhp</c> is paid at once
    /// (<c>heal(amount, 0)</c>, <c>Invent.as:408</c>) and <c>@hhplong</c> is <b>banked</b>:
    /// <c>heal(amount, 1)</c> is nothing but <c>this.healhp += param1</c>
    /// (<c>UnitPlayer.as:3169</c>). This rule drains that bank one frame at a time. The port shipped
    /// without it — <c>PlayerInventory</c> summed both halves into a single <c>Heal()</c> — so a
    /// potion paid out in one frame instead of over the ten to seventy seconds the oracle spends.</para>
    ///
    /// <para><b>The rate is <c>healMult / 5 * metaMult</c> per TICK.</b> At AS3's 30 Hz and the
    /// default <c>healMult</c> of 0.4 that is 0.08 hp/frame = 2.4 hp/s, so <c>pot1</c>'s banked 24
    /// takes 300 frames (10 s) and <c>pot3</c>'s 160 takes 2 000 (67 s). <c>metaMult</c>
    /// (<c>Pers.as:265</c>, default 1) is a <i>second</i> multiplier, not part of <c>healMult</c>: the
    /// <c>metabol</c> perk takes it to 2.5 (<c>AllData.as:5659</c>), the <c>post_chance</c> effect to 10
    /// (<c>AllData.as:6188</c>) and <c>f_apie</c> adds 1.5 (<c>AllData.as:6325</c>). A port that folded
    /// it into <c>healMult</c> would make the perk speed the <i>instant</i> heal too, which the oracle
    /// never does.</para>
    ///
    /// <para><b>Three behaviours that look like bugs and are not.</b></para>
    /// <list type="number">
    /// <item><b>The bank is spent even when the health bar is full.</b> The decrement is unconditional
    /// inside the <c>&gt; 0</c> gate, and only the <i>health</i> is clamped to <c>maxhp - rad</c>. So a
    /// dose drunk at full health burns its bank into nothing. Clamping the drain to what actually fit
    /// would be a "fix" the oracle does not have, and it would make the bank a second health bar that
    /// survives at full hp.</item>
    /// <item><b>The last step overshoots.</b> The drain subtracts the full step even when less than a
    /// step remains, so the bank goes negative and the <c>&gt; 0</c> gate stops it next frame. The
    /// health gains the whole step. Paying out only the remainder would leave <c>pot1</c> short by up
    /// to 0.08 hp.</item>
    /// <item><b><c>healMult == 0</c> stalls forever.</b> Some effects multiply <c>healMult</c> by zero
    /// (<c>AllData.as:5956</c>, <c>:6025</c>). The step is then 0, so the bank never drains and never
    /// heals — and the instant half is 0 too, so the whole potion is inert while the debuff lasts. That
    /// is the oracle's arithmetic, not a guard to add.</item>
    /// </list>
    ///
    /// <para><b>Unity-free on purpose</b> — it lives in <c>PFE.Sim</c>, which has no
    /// <c>UnityEngine</c> reference, so the offline wall can pin it against the oracle's own
    /// expression. <c>CharacterStats.TickHealthRegen</c> is the wiring half; the pool itself is
    /// <c>CharacterStats.healHp</c>.</para>
    /// </summary>
    public static class HealOverTimeRules
    {
        /// <summary>
        /// One frame of a banked heal. Returns the drained bank and the health to add — the caller
        /// writes both back, and adds the health through the pool write that clamps it to the
        /// radiation ceiling (AS3's <c>maxhp - rad</c>).
        /// </summary>
        /// <param name="pool">The banked health (<c>UnitPlayer.healhp</c>).</param>
        /// <param name="healMult"><c>Pers.healMult</c>, default 0.4 — the difficulty scalar for health
        /// restored, the same one that scales <c>@hhp</c> when the potion is drunk.</param>
        /// <param name="metaMult"><c>Pers.metaMult</c>, default 1 — the chem/metabolism multiplier that
        /// speeds the bank up.</param>
        public static HealOverTimeStep Step(float pool, float healMult, float metaMult)
        {
            // `if(this.healhp > 0)` — strict, and it is the ONLY gate. There is no `hp > 0` here even
            // though the regeneration block three lines below has one: a corpse's bank is cleared on
            // the state change instead (`UnitPlayer.as:3427`).
            if (pool <= 0f) return new HealOverTimeStep(pool, 0f);

            // `healMult / 5 * metaMult` — the division is by five, not by the frame rate: the oracle
            // hard-codes the 5 and lets the 30 Hz do the rest. A caller that ticks this at another
            // rate gets a proportionally different heal time, exactly as it would for regen.
            float step = healMult / 5f * metaMult;

            // Both writes are unconditional, including the overshoot: see behaviour 2 above. No clamp
            // on either — the bank is allowed to go negative, and the health is clamped by the caller
            // against `maxhp - rad`, which is a radiation value this rule must not know about.
            return new HealOverTimeStep(pool - step, step);
        }
    }

    /// <summary>
    /// One frame of <see cref="HealOverTimeRules.Step"/>: the bank after the drain, and the health the
    /// caller must add. A struct rather than an <c>out</c> pair so a fixture can read both halves
    /// without an argument list of side effects.
    /// </summary>
    public readonly struct HealOverTimeStep
    {
        /// <summary>The bank after this frame's drain. May be negative on the last step.</summary>
        public readonly float Pool;

        /// <summary>The health to add. Always the full step — see <c>HealOverTimeRules</c>.</summary>
        public readonly float Heal;

        public HealOverTimeStep(float pool, float heal)
        {
            Pool = pool;
            Heal = heal;
        }
    }
}
