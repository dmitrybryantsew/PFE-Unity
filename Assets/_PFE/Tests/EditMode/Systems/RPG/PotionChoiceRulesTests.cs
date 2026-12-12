using System.Collections.Generic;
using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins the three "choose a medicine" selectors against AS3: <c>Invent.usePotion()</c> with no id
    /// (<c>Invent.as:231-260</c>), <c>usePotion("mana")</c> (<c>:268-296</c>) and <c>Invent.getMed</c>
    /// (<c>:152-196</c>).
    ///
    /// <para><b>Why this needed a fixture and not just a port.</b> Each selector is a loop that keeps
    /// the <i>closest</i> held row, and every interesting property is in the details: which attributes
    /// count, whether <c>healMult</c> applies, where the organ selector's <c>+25</c> sits, and what a
    /// tie does. All four are silent when wrong — the player gets a potion, just not the right one, and
    /// nothing logs. The numbers below are the shipped rows (<c>AllData.as:3862-3868</c>,
    /// <c>:3871-3873</c>), so a fixture that passes here is describing the real item table.</para>
    /// </summary>
    public class PotionChoiceRulesTests
    {
        /// <summary><c>Pers.healMult</c>'s declaration value (<c>Pers.as:321</c>).</summary>
        private const float HealMult = 0.4f;

        // ── The shipped rows ─────────────────────────────────────────────────

        /// <summary><c>pot1</c>: <c>hhp='40' hhplong='60'</c> → 100 raw, 40 after <c>healMult</c>.</summary>
        private static PotionCandidate Pot1(int held = 1) =>
            new PotionCandidate("pot1", "hp", 40f, 60f, 0f, 0f, 0, held);

        /// <summary><c>pot2</c>: <c>hhp='60' hhplong='140'</c> → 200 raw, 80 after <c>healMult</c>.</summary>
        private static PotionCandidate Pot2(int held = 1) =>
            new PotionCandidate("pot2", "hp", 60f, 140f, 0f, 0f, 0, held);

        /// <summary><c>pot3</c>: <c>hhp='100' hhplong='400'</c> → 500 raw, 200 after <c>healMult</c>.</summary>
        private static PotionCandidate Pot3(int held = 1) =>
            new PotionCandidate("pot3", "hp", 100f, 400f, 0f, 0f, 0, held);

        /// <summary><c>sars</c>: <c>hhplong='50'</c> and no <c>hhp</c> — the one food the health
        /// selector can pick (<c>AllData.as:3919</c>). 20 after <c>healMult</c>.</summary>
        private static PotionCandidate Sars(int held = 1) =>
            new PotionCandidate("sars", "hp", 0f, 50f, 0f, 0f, 0, held);

        /// <summary><c>potm1</c>/<c>potm2</c>/<c>potm3</c>: <c>hmana</c> 200/400/800, unscaled.</summary>
        private static PotionCandidate PotM(int tier, int held = 1) =>
            new PotionCandidate("potm" + tier, "mana", 0f, 0f, 200f * tier, 0f, 0, held);

        /// <summary><c>firstaid</c>: <c>horgan='150' minmed='2'</c> (<c>AllData.as:3871</c>).</summary>
        private static PotionCandidate FirstAid(int held = 1) =>
            new PotionCandidate("firstaid", "organ", 0f, 0f, 0f, 150f, 2, held);

        /// <summary><c>doctor</c>: <c>horgan='400' minmed='3'</c> (<c>AllData.as:3872</c>).</summary>
        private static PotionCandidate Doctor(int held = 1) =>
            new PotionCandidate("doctor", "organ", 0f, 0f, 0f, 400f, 3, held);

        /// <summary><c>surgeon</c>: <c>horgan='1000' minmed='4'</c> (<c>AllData.as:3873</c>).</summary>
        private static PotionCandidate Surgeon(int held = 1) =>
            new PotionCandidate("surgeon", "organ", 0f, 0f, 0f, 1000f, 4, held);

        private static List<PotionCandidate> Bag(params PotionCandidate[] rows) =>
            new List<PotionCandidate>(rows);

        // ── The health selector ──────────────────────────────────────────────

        /// <summary>
        /// <c>pot1</c> is worth 40 to the selector, not 16: <c>usePotion</c> adds <b>both</b> halves
        /// (<c>Invent.as:236-243</c>) before comparing. A selector reading <c>@hhp</c> alone would
        /// value <c>pot3</c> at 40 too and hand a nearly-full player the biggest potion in the bag.
        /// </summary>
        [Test]
        public void HealthValueCountsBothHalves()
        {
            // 40 hp missing: pot1 is exactly right.
            Assert.AreEqual("pot1", PickHealth(Bag(Pot1(), Pot2(), Pot3()), 40f));

            // 80 missing: pot2 (60 + 140 = 200 raw → 80). Had `@hhplong` been ignored, pot2 would be
            // worth 24 and pot3 (40) would have won.
            Assert.AreEqual("pot2", PickHealth(Bag(Pot1(), Pot2(), Pot3()), 80f));

            // 200 missing: pot3.
            Assert.AreEqual("pot3", PickHealth(Bag(Pot1(), Pot2(), Pot3()), 200f));
        }

        /// <summary>
        /// <c>sars</c> carries <c>@hhplong</c> and no <c>@hhp</c> at all — the row that proves the two
        /// halves are summed rather than the second one being ignored as a trailing attribute.
        /// </summary>
        [Test]
        public void HealthValueAdmitsAPlongOnlyRow()
        {
            Assert.AreEqual("sars", PickHealth(Bag(Sars()), 20f));
            Assert.AreEqual("sars", PickHealth(Bag(Sars()), 5f), "an exact match is not required");
        }

        /// <summary>
        /// A row the player has none of is not a candidate, however well it fits —
        /// <c>this.items[pot.@id].kol &gt; 0</c> (<c>Invent.as:236</c>).
        /// </summary>
        [Test]
        public void UnheldRowsAreNotCandidates()
        {
            Assert.AreEqual("pot2", PickHealth(Bag(Pot1(), Pot2(), Pot3(held: 0)), 200f),
                "an empty pot3 was chosen");
        }

        /// <summary>
        /// A tie goes to the row that comes first in <c>AllData</c> — the oracle's <c>&lt;</c> rather
        /// than <c>&lt;=</c> (<c>Invent.as:248</c>). Two identical rows must therefore resolve to the
        /// earlier one, not to whichever the bag happened to enumerate first.
        /// </summary>
        [Test]
        public void TiesGoToTheFirstRowInDocumentOrder()
        {
            var twins = new PotionCandidate("aaa", "hp", 40f, 60f, 0f, 0f, 0, 1);
            var second = new PotionCandidate("zzz", "hp", 40f, 60f, 0f, 0f, 0, 1);

            Assert.AreEqual("aaa", PickHealth(Bag(twins, second), 40f));

            // Reversing the list reverses the answer, which is what proves the rule reads the ORDER
            // and not the id.
            Assert.AreEqual("zzz", PickHealth(Bag(second, twins), 40f));
        }

        /// <summary>
        /// A family with no held row answers <c>""</c> — the caller prints <c>noSuitablePot</c> and
        /// consumes nothing. Rows of another family must not be picked as a fallback.
        /// </summary>
        [Test]
        public void NoRowOfTheFamilyReturnsEmpty()
        {
            Assert.AreEqual(string.Empty, PickHealth(Bag(PotM(1), FirstAid()), 40f));
            Assert.AreEqual(string.Empty, PickHealth(Bag(), 40f));
            Assert.AreEqual(string.Empty, PickHealth(Bag(Pot1(held: 0)), 40f));
        }

        /// <summary>
        /// AS3's <c>minRazn = 10000</c> seed is kept, so a row exactly 10000 away is not chosen
        /// (<c>Invent.as:236,248</c>). Unreachable with shipped data; pinned so a "cleanup" that
        /// started from <c>float.MaxValue</c> is visible.
        /// </summary>
        [Test]
        public void TheUnreachableSentinelIsStillASentinel()
        {
            var far = new PotionCandidate("far", "hp", 25000f, 0f, 0f, 0f, 0, 1);
            Assert.AreEqual(string.Empty, PickHealth(Bag(far), 0f),
                "a row 10000 away was accepted; the oracle's `razn < minRazn` rejects it");
        }

        // ── The mana selector ────────────────────────────────────────────────

        /// <summary>
        /// The mana value is <b>bare <c>@hmana</c></b> — neither <c>healMult</c> nor
        /// <c>healManaMult</c> is applied when choosing (<c>Invent.as:286</c>).
        ///
        /// <para>The case is built so the two readings disagree: with <c>healMult</c> 0.4 a scaled
        /// <c>potm1</c> would be worth 80, and a 200-point deficit would then be closest to
        /// <c>potm2</c> (400 × 0.4 = 160). The oracle picks <c>potm1</c>.</para>
        /// </summary>
        [Test]
        public void ManaValueIsUnscaledHmana()
        {
            Assert.AreEqual("potm1", PickMana(Bag(PotM(1), PotM(2), PotM(3)), 200f));
            Assert.AreEqual("potm2", PickMana(Bag(PotM(1), PotM(2), PotM(3)), 400f));
            Assert.AreEqual("potm3", PickMana(Bag(PotM(1), PotM(2), PotM(3)), 800f));
        }

        /// <summary>The families do not bleed: a health potion is never a mana cell.</summary>
        [Test]
        public void ManaIgnoresHealthRows()
        {
            Assert.AreEqual(string.Empty, PickMana(Bag(Pot1(), Pot2()), 200f));
        }

        // ── The organ selector ───────────────────────────────────────────────

        /// <summary>
        /// The <c>+ 25</c> sits <b>inside</b> the absolute value — <c>|horgan - need + 25|</c> is
        /// <c>|horgan - (need - 25)|</c> (<c>Invent.as:179</c>), so the game deliberately prefers a
        /// kit that heals slightly <i>less</i> than the deficit.
        ///
        /// <para><b>The case is chosen so the two readings disagree.</b> A 280-point wound is 130 from
        /// <c>firstaid</c> (150) and 120 from <c>doctor</c> (400), so the unbiased reading picks the
        /// doctor; with the bias the target is 255, making firstaid 105 away and the doctor 145 — so
        /// the oracle picks the field bandage. That is the whole point: a nearly-whole organ must not
        /// burn a 400-point kit.</para>
        /// </summary>
        [Test]
        public void OrganBiasPrefersTheSmallerKit()
        {
            Assert.AreEqual("firstaid", PickOrgan(Bag(FirstAid(), Doctor(), Surgeon()), 280f, medic: 4));
        }

        /// <summary>
        /// <c>@minmed</c> gates the organ selector against <c>pers.medic</c> (<c>Invent.as:179</c>).
        /// A character below a kit's requirement must be offered a smaller one, not nothing.
        /// </summary>
        [Test]
        public void MinMedicGatesTheOrganSelector()
        {
            // Medic 2 can use firstaid (minmed 2) but not the doctor (3) or the surgeon (4).
            Assert.AreEqual("firstaid", PickOrgan(Bag(FirstAid(), Doctor(), Surgeon()), 1000f, medic: 2),
                "a kit above the player's Medic level was chosen");

            // Medic 4 unlocks all three, and the bias then picks the closest to 1000 - 25.
            Assert.AreEqual("surgeon", PickOrgan(Bag(FirstAid(), Doctor(), Surgeon()), 1000f, medic: 4));
        }

        /// <summary>A kit with no <c>@minmed</c> is usable at any Medic level.</summary>
        [Test]
        public void AbsentMinMedicMeansNoRequirement()
        {
            var plain = new PotionCandidate("plain", "organ", 0f, 0f, 0f, 150f, 0, 1);
            Assert.AreEqual("plain", PickOrgan(Bag(plain), 150f, medic: 0));
        }

        /// <summary>Nothing held means nothing chosen, and the caller says <c>noSuitablePot</c>.</summary>
        [Test]
        public void OrganSelectorReturnsEmptyWhenNothingIsHeld()
        {
            Assert.AreEqual(string.Empty, PickOrgan(Bag(FirstAid(held: 0), Doctor(held: 0)), 200f, medic: 4));
        }

        // ── The need and its gate ────────────────────────────────────────────

        /// <summary>
        /// <c>need1 - gg.healhp</c> (<c>Invent.as:219-220</c>): a bank that is already draining is
        /// health the player is about to get, so the selector must not count the same deficit twice.
        /// </summary>
        [Test]
        public void HealthNeedSubtractsThePotionBank()
        {
            Assert.AreEqual(40f, PotionChoiceRules.HealthNeed(100f, 60f, 0f, 0f), 1e-4f);
            Assert.AreEqual(16f, PotionChoiceRules.HealthNeed(100f, 60f, 0f, 24f), 1e-4f);
            Assert.AreEqual(6f, PotionChoiceRules.HealthNeed(100f, 60f, 10f, 24f), 1e-4f);
        }

        /// <summary>
        /// <c>if(need2 &lt; 1)</c> refuses (<c>Invent.as:221</c>) — so exactly 1 is still a need, and a
        /// bank that covers the whole deficit is not.
        /// </summary>
        [Test]
        public void AutoHealRefusesBelowOnePointOfNeed()
        {
            Assert.IsFalse(PotionChoiceRules.CanAutoHeal(0.99f));
            Assert.IsFalse(PotionChoiceRules.CanAutoHeal(0f));
            Assert.IsFalse(PotionChoiceRules.CanAutoHeal(-5f), "a bank larger than the deficit is not a need");
            Assert.IsTrue(PotionChoiceRules.CanAutoHeal(1f));
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static string PickHealth(List<PotionCandidate> items, float need) =>
            PotionChoiceRules.Nearest(items, PotionNeed.Health, need, HealMult, medic: 0);

        private static string PickMana(List<PotionCandidate> items, float need) =>
            PotionChoiceRules.Nearest(items, PotionNeed.Mana, need, HealMult, medic: 0);

        private static string PickOrgan(List<PotionCandidate> items, float need, int medic) =>
            PotionChoiceRules.Nearest(items, PotionNeed.Organ, need, HealMult, medic);
    }
}
