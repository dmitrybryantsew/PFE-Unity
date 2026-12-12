using System;

namespace PFE.Sim.RPG
{
    /// <summary>
    /// The player's air supply — AS3 <c>UnitPlayer.control()</c>, <c>UnitPlayer.as:1362-1389</c>:
    /// <code>
    /// if(isPlav)
    /// {
    ///    isFly = false;
    ///    if(this.h2o &gt; 0)
    ///    {
    ///       this.h2o -= this.pers.h2oPlav;
    ///       if(sost == 1 &amp;&amp; isrnd(0.1)) Emitter.emit("bubble", …);
    ///    }
    ///    else
    ///    {
    ///       this.damage(maxhp / 500, D_INSIDE, null, true);
    ///       if(sost == 1 &amp;&amp; isrnd()) Emitter.emit("bubble", …);
    ///    }
    /// }
    /// else if(this.h2o &lt; 1000)
    /// {
    ///    this.h2o += 10;
    ///    if(this.h2o &gt; 1000) this.h2o = 1000;
    /// }
    /// </code>
    ///
    /// <para><b>Why this file exists.</b> <c>potion_swim</c> is
    /// <c>&lt;sk id='h2oPlav' ref='mult' v1='0'/&gt;</c> (<c>AllData.as:6175</c>) — the whole point of
    /// the potion is that <c>h2o</c> stops draining. The port had neither the meter nor the drain, so
    /// the stat was written into <c>CharacterStats</c> and read by nothing, and the potion was inert
    /// by construction. A field with a writer and no reader is this project's recurring failure
    /// shape; the reader is one expression, so it is a rule here rather than lines buried in a
    /// <c>MonoBehaviour</c>.</para>
    ///
    /// <para><b>Unity-free on purpose</b> (it lives in <c>PFE.Sim</c>, which has no
    /// <c>UnityEngine</c> reference), so the offline wall can pin the oracle's own constants.
    /// <c>PlayerBreathTicker</c> is the wiring half.</para>
    ///
    /// <para><b>The rate is per TICK.</b> AS3 runs <c>control()</c> once per frame at 30 Hz, so
    /// <c>h2oPlav = 1</c> empties a full 1000-point lung in 1000 frames — 33.3 s — and the refill
    /// takes 100 frames per 1000 points' worth, i.e. 3.3 s to breathe back from empty. Both numbers
    /// are the oracle's, and neither is a per-second rate.</para>
    /// </summary>
    public static class BreathRules
    {
        /// <summary>AS3 <c>UnitPlayer.h2o</c>'s declaration and refill ceiling (<c>UnitPlayer.as:87</c>).</summary>
        public const float MaxBreath = 1000f;

        /// <summary><c>this.h2o += 10</c> (<c>:1384</c>) — one frame of surfacing.</summary>
        public const float RefillPerFrame = 10f;

        /// <summary><c>this.damage(maxhp / 500, D_INSIDE, null, true)</c> (<c>:1375</c>).</summary>
        public const float DrownDamageDivisor = 500f;

        /// <summary>
        /// One frame of the air supply. Returns the new <paramref name="breath"/>, and reports the
        /// drowning damage the caller must apply separately.
        ///
        /// <para><b>Damage is an <c>out</c>, not a return, because the oracle does both in the same
        /// branch.</b> A single return value would have to mean either "the meter" or "the wound",
        /// and the two are not interchangeable: the meter does <i>not</i> move on a drowning frame
        /// (it is already at or below zero and AS3 never decrements past that), while the wound does
        /// not exist on a breathing frame. Keeping them apart is what lets a caller with no damage
        /// path (a test rig) still pin the meter.</para>
        ///
        /// <para><b>No clamp on the submerged decrement.</b> AS3 does <c>h2o -= h2oPlav</c>
        /// unconditionally inside <c>h2o &gt; 0</c>, so a nearly empty lung goes negative and the
        /// <i>next</i> frame drowns. Clamping to zero here would drown the player one frame earlier
        /// than the oracle at every crossing — invisible in play, but it is a divergence a fixture
        /// would then have to encode.</para>
        /// </summary>
        /// <param name="breath">Current <c>h2o</c>.</param>
        /// <param name="submerged">AS3 <c>isPlav</c> — the 75 % water sample, <i>not</i>
        /// <c>inWater</c>. See <c>Unit.as:2632-2641</c>: only the deep sample drains the lung, which
        /// is why a player bobbing at the surface does not drown.</param>
        /// <param name="h2oPlav"><c>pers.h2oPlav</c>; 1 by default, 0 under <c>potion_swim</c>.</param>
        /// <param name="maxHp">The unit's health ceiling — the drowning wound is
        /// <c>maxhp / 500</c>, i.e. <b>0.2 %</b> of a 500 hp bar per frame (1 hp), which is 6 % per
        /// second at 30 Hz. A full-lung player therefore drowns in about 17 seconds, not two.</param>
        /// <param name="damage">0, or the drowning wound for this frame.</param>
        public static float Step(float breath, bool submerged, float h2oPlav, float maxHp, out float damage)
        {
            damage = 0f;

            if (submerged)
            {
                if (breath > 0f)
                {
                    return breath - h2oPlav;
                }

                // `h2o <= 0` and still under: the drowning branch. `maxhp / 500` is AS3's integer
                // division on numbers, so no rounding happens here either.
                damage = maxHp / DrownDamageDivisor;
                return breath;
            }

            // Surfaced. `else if(this.h2o < 1000)` — at exactly full nothing happens, which is why
            // this is a strict test rather than an unconditional add.
            if (breath < MaxBreath)
            {
                breath += RefillPerFrame;
                if (breath > MaxBreath) breath = MaxBreath;
            }

            return breath;
        }

        /// <summary>
        /// AS3 sets <c>isFly = false</c> on the same line as the submerged test (<c>:1364</c>) —
        /// <b>water cancels flight</b>. Exposed as its own predicate rather than folded into
        /// <see cref="Step"/> because it is the <i>flight</i> state, not the breath meter, and the
        /// flight block owns it (<c>PlayerLocomotionController</c>).
        ///
        /// <para>Kept here so the pairing is documented next to the code that found it: a
        /// <c>potion_fly</c> drinker who enters deep water loses the flight on that frame, and must
        /// leave the water and drink again (or wait for the effect to re-assert) to get it back —
        /// the oracle re-reads <c>ableFly</c> into <c>isFly</c> only on the toggle paths at
        /// <c>:2713</c>/<c>:2766</c>.</para>
        /// </summary>
        public static bool CancelsFlight(bool submerged)
        {
            return submerged;
        }

        /// <summary>
        /// The fraction of the lung left, for a HUD gauge. AS3's own bar reads <c>h2o / 1000</c>
        /// (<c>Gui.setH2o</c>); clamped because a drowning lung sits below zero and a bar cannot draw
        /// a negative width.
        /// </summary>
        public static float Fraction(float breath)
        {
            return Math.Clamp(breath / MaxBreath, 0f, 1f);
        }
    }
}
