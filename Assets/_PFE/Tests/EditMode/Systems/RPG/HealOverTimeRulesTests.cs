using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins <see cref="HealOverTimeRules.Step"/> against AS3 <c>UnitPlayer.actions()</c>'s banked-heal
    /// block, <c>UnitPlayer.as:953-962</c>:
    /// <code>
    /// if(this.healhp &gt; 0)
    /// {
    ///    this.healhp -= this.pers.healMult / 5 * this.pers.metaMult;
    ///    hp += this.pers.healMult / 5 * this.pers.metaMult;
    ///    if(hp &gt; maxhp - this.rad) hp = maxhp - this.rad;
    /// }
    /// </code>
    ///
    /// <para><b>The bug being guarded.</b> A health potion is two heals. <c>@hhp</c> is paid at once;
    /// <c>@hhplong</c> goes through <c>heal(amount, 1)</c>, which is nothing but
    /// <c>this.healhp += amount</c> (<c>UnitPlayer.as:3169</c>). The port had no bank at all, so
    /// <c>PlayerInventory</c> summed both halves into one <c>Heal()</c>: every potion paid out in a
    /// single frame, and whatever did not fit under the health ceiling was destroyed instead of being
    /// kept for later. Both halves of that are wrong and only one of them is visible in a playtest.</para>
    ///
    /// <para><b>Every number below is the oracle's.</b> <c>healMult</c> 0.4 is <c>Pers.as:321</c>;
    /// <c>metaMult</c> 1 is <c>Pers.as:265</c> and 2.5 is the <c>metabol</c> perk
    /// (<c>AllData.as:5659</c>); the potion rows are <c>AllData.as:3862-3864</c> and <c>sars</c> is
    /// <c>:3919</c>.</para>
    /// </summary>
    public class HealOverTimeRulesTests
    {
        /// <summary><c>Pers.healMult</c>'s declaration value (<c>Pers.as:321</c>).</summary>
        private const float DefaultHealMult = 0.4f;

        /// <summary><c>Pers.metaMult</c>'s declaration value (<c>Pers.as:265</c>).</summary>
        private const float DefaultMetaMult = 1f;

        /// <summary>The <c>metabol</c> perk's <c>metaMult</c> (<c>AllData.as:5659</c>, <c>v1='2.5'</c>).</summary>
        private const float MetabolMetaMult = 2.5f;

        /// <summary>
        /// <c>healMult / 5 * metaMult</c> at the two defaults: 0.08 hp per tick. At AS3's 30 Hz that is
        /// 2.4 hp/s, which is the figure every time in this fixture is derived from.
        /// </summary>
        private const float DefaultStep = DefaultHealMult / 5f * DefaultMetaMult;

        /// <summary>The bank a potion creates: <c>@hhplong * healMult</c>.</summary>
        private static float BankOf(float hhplong) => hhplong * DefaultHealMult;

        /// <summary>
        /// Runs the bank down and reports how many ticks it took. The loop condition is the oracle's own
        /// gate (<c>healhp &gt; 0</c>), so a rule that stopped draining would hang this at the cap
        /// instead of passing.
        /// </summary>
        private static int TicksToEmpty(float bank, float healMult = DefaultHealMult,
            float metaMult = DefaultMetaMult)
        {
            float pool = bank;
            int ticks = 0;

            while (pool > 0f && ticks < 100000)
            {
                pool = HealOverTimeRules.Step(pool, healMult, metaMult).Pool;
                ticks++;
            }

            return ticks;
        }

        /// <summary>
        /// The gate, and it is strict: at exactly zero the oracle's <c>if(this.healhp &gt; 0)</c> is
        /// false, so nothing is healed and nothing is written. A bank driven negative by the last step's
        /// overshoot is in the same state and must stay there — re-entering on a negative pool would
        /// subtract health.
        /// </summary>
        [Test]
        public void EmptyOrSpentBankHealsNothing()
        {
            HealOverTimeStep zero = HealOverTimeRules.Step(0f, DefaultHealMult, DefaultMetaMult);
            Assert.AreEqual(0f, zero.Heal, "a zero bank healed something");
            Assert.AreEqual(0f, zero.Pool, "a zero bank was written");

            HealOverTimeStep spent = HealOverTimeRules.Step(-0.05f, DefaultHealMult, DefaultMetaMult);
            Assert.AreEqual(0f, spent.Heal, "a spent (negative) bank healed again");
            Assert.AreEqual(-0.05f, spent.Pool, "a spent (negative) bank was resurrected");
        }

        /// <summary>
        /// One tick moves exactly <c>healMult / 5 * metaMult</c> from the bank into health — 0.08 for a
        /// starting character, which is the whole reason a potion no longer arrives in one frame.
        /// </summary>
        [Test]
        public void OneTickDrainsExactlyTheOracleStep()
        {
            HealOverTimeStep step = HealOverTimeRules.Step(24f, DefaultHealMult, DefaultMetaMult);

            Assert.AreEqual(0.08f, step.Heal, 1e-6f, "the per-tick step is not healMult/5*metaMult");
            Assert.AreEqual(23.92f, step.Pool, 1e-5f, "the bank did not lose exactly one step");

            // The rate a player actually experiences: 0.08 per tick at AS3's 30 Hz.
            Assert.AreEqual(2.4f, DefaultStep * 30f, 1e-5f, "the per-second rate is not 2.4 hp/s");
        }

        /// <summary>
        /// <c>metaMult</c> is a second multiplier and scales the <b>rate only</b>. The <c>metabol</c>
        /// perk takes it 1 → 2.5, so the same bank empties 2.5× faster; the <c>post_chance</c> effect
        /// takes it ×10. Folding it into <c>healMult</c> instead would enlarge the instant half of the
        /// dose too, which the oracle never does — the instant half is computed in
        /// <c>PlayerInventory</c> from <c>healMult</c> alone.
        /// </summary>
        [Test]
        public void MetaMultScalesTheRateAndOnlyTheRate()
        {
            HealOverTimeStep perk = HealOverTimeRules.Step(24f, DefaultHealMult, MetabolMetaMult);
            Assert.AreEqual(0.2f, perk.Heal, 1e-6f, "the metabol perk did not speed the drain up");

            HealOverTimeStep postChance = HealOverTimeRules.Step(24f, DefaultHealMult, 10f);
            Assert.AreEqual(0.8f, postChance.Heal, 1e-6f, "the post_chance effect did not apply x10");

            // The bank is untouched by the multiplier: the perk changes when, never how much.
            Assert.AreEqual(24f, perk.Heal + perk.Pool, 1e-5f,
                "metaMult changed the amount banked instead of the rate");
        }

        /// <summary>
        /// The last step pays out the <b>whole</b> step even though less than a step remains, so the bank
        /// goes negative and the next tick's gate stops it. That is the oracle's
        /// <c>healhp -= step; hp += step</c> with no clamp, and paying out only the remainder would leave
        /// the player short by up to one step — the direction that matters.
        /// </summary>
        [Test]
        public void TheLastStepOvershootsRatherThanPayingTheRemainder()
        {
            HealOverTimeStep last = HealOverTimeRules.Step(0.03f, DefaultHealMult, DefaultMetaMult);

            Assert.AreEqual(0.08f, last.Heal, 1e-6f, "the final step was clipped to the remainder");
            Assert.AreEqual(-0.05f, last.Pool, 1e-5f, "the bank was floored at zero instead of overshooting");
        }

        /// <summary>
        /// <c>healMult</c> 0 stalls the bank forever: the step is 0, so nothing drains and nothing heals.
        /// Two authored effects multiply <c>healMult</c> by zero (<c>AllData.as:5956</c>, <c>:6025</c>),
        /// and the instant half is zero as well, so a potion drunk under either one is completely inert
        /// until it expires. A "helpful" guard that drained at some minimum rate would be a heal the
        /// oracle does not give.
        /// </summary>
        [Test]
        public void ZeroHealMultStallsTheBank()
        {
            float pool = 24f;
            for (int i = 0; i < 600; i++)
            {
                HealOverTimeStep step = HealOverTimeRules.Step(pool, 0f, DefaultMetaMult);
                Assert.AreEqual(0f, step.Heal, "a stalled bank healed");
                pool = step.Pool;
            }

            Assert.AreEqual(24f, pool, 1e-5f, "a stalled bank drained anyway");
        }

        /// <summary>
        /// <c>pot1</c> — <c>hhp='40' hhplong='60'</c> (<c>AllData.as:3862</c>). 16 hp now, 24 banked, and
        /// the bank takes 300 ticks — ten seconds at 30 Hz.
        ///
        /// <para>The tick count is asserted with one tick of slack because 0.08 is not representable:
        /// <c>0.4f / 5f</c> rounds a hair <i>below</i> 0.08, so 300 subtractions leave a residue of about
        /// 5e-7 and a 301st tick is needed to take the bank negative. That is float arithmetic, not a
        /// behaviour — the oracle has it too — so the fixture bounds the frame count rather than pinning
        /// a number the machine's rounding owns.</para>
        /// </summary>
        [Test]
        public void Pot1BanksTwentyFourOverTenSeconds()
        {
            Assert.AreEqual(24f, BankOf(60f), 1e-5f, "pot1's bank is not hhplong * healMult");

            int ticks = TicksToEmpty(BankOf(60f));
            Assert.That(ticks, Is.EqualTo(300).Within(1),
                "pot1's timed half no longer lasts ten seconds");
            Assert.AreEqual(10f, ticks / 30f, 0.05f, "pot1's timed half is not ~10 s at 30 Hz");
        }

        /// <summary>
        /// <c>pot3</c> — <c>hhplong='400'</c> (<c>AllData.as:3864</c>). 160 banked, 2 000 ticks, 67
        /// seconds. This is the row that makes the defect unmissable: the port used to pay all 160 in the
        /// frame the potion was drunk.
        /// </summary>
        [Test]
        public void Pot3BanksOneHundredSixtyOverSixtySevenSeconds()
        {
            Assert.AreEqual(160f, BankOf(400f), 1e-5f, "pot3's bank is not hhplong * healMult");

            int ticks = TicksToEmpty(BankOf(400f));
            Assert.That(ticks, Is.EqualTo(2000).Within(1),
                "pot3's timed half no longer lasts 67 seconds");
            Assert.AreEqual(66.67f, ticks / 30f, 0.1f, "pot3's timed half is not ~67 s at 30 Hz");
        }

        /// <summary>
        /// The total is conserved: draining the bank pays out at least what was banked, never less. The
        /// sum is <i>at least</i> because of the last step's overshoot, and the fixture asserts the
        /// direction that matters — a rule that lost health on the way out would fail here.
        /// </summary>
        [Test]
        public void TheBankPaysOutEverythingItHeld()
        {
            float bank = BankOf(140f);            // pot2: 56
            float pool = bank;
            float paid = 0f;
            int guard = 0;

            while (pool > 0f && guard++ < 100000)
            {
                HealOverTimeStep step = HealOverTimeRules.Step(pool, DefaultHealMult, DefaultMetaMult);
                paid += step.Heal;
                pool = step.Pool;
            }

            Assert.That(paid, Is.GreaterThanOrEqualTo(bank - 1e-4f),
                "the bank paid out less health than it held");
            Assert.That(paid - bank, Is.LessThan(0.081f),
                "the bank paid out more than one overshoot beyond what it held");
        }
    }
}
