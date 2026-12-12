using NUnit.Framework;
using PFE.Systems.Inventory;

namespace PFE.Tests.EditMode.Systems.Inventory
{
    /// <summary>
    /// Pins the alicorn refusal on the potion arm of <see cref="ItemUseRules.Decide"/> — AS3
    /// <c>Invent.usePotion</c>'s <c>if(World.w.alicorn)</c> block, <c>Invent.as:309-316</c>:
    /// <code>
    /// if(World.w.alicorn)
    /// {
    ///    if(pot.@tip == "pot" || pot.@tip == "him" || pot.@tip == "food")
    ///    {
    ///       World.w.gui.infoText("alicornNot",null,null,false);
    ///       return false;
    ///    }
    /// }
    /// </code>
    ///
    /// <para><b>The bug being guarded.</b> The ladder routed every <c>med</c>/<c>him</c>/<c>pot</c> row
    /// straight to <see cref="ItemUseOutcome.Potion"/> with a comment saying "no guards at all", which
    /// is true of the tip ladder but not of <c>usePotion</c> — the alicorn check lives <i>inside</i>
    /// the potion handler, below the tip dispatch. So an alicorn could drink every potion in the game.
    /// The distinction the tests below exist to protect is that <c>med</c> is <b>not</b> in the
    /// oracle's list: a stimpak still works.</para>
    /// </summary>
    public class ItemUseRulesTests
    {
        private static ItemUseDecision Decide(string id, string tip, bool alicorn)
        {
            return ItemUseRules.Decide(
                id: id,
                tip: tip,
                hasPaint: false,
                hasText: false,
                hasPet: false,
                hasDifficulty: false,
                inBattle: false,
                atBase: false,
                hardInventory: false,
                alicorn: alicorn);
        }

        /// <summary>
        /// <c>tip='pot'</c> is refused in alicorn form and allowed otherwise. <c>potion_shadow</c> is
        /// the id the audit used, because it is the one whose payload was also broken.
        /// </summary>
        [Test]
        public void PotionIsRefusedForTheAlicorn()
        {
            Assert.AreEqual(ItemUseOutcome.Refused, Decide("potion_shadow", "pot", alicorn: true).Outcome);
            Assert.AreEqual(ItemUseRules.RefusalAlicorn, Decide("potion_shadow", "pot", alicorn: true).RefusalKey);

            Assert.AreEqual(ItemUseOutcome.Potion, Decide("potion_shadow", "pot", alicorn: false).Outcome);
        }

        /// <summary>
        /// <c>tip='him'</c> — the drug channel — is refused too. <c>potion_mage</c> is a <c>pot</c>,
        /// so the id here is a plain drug name; the rule is a tip test, not an id test.
        /// </summary>
        [Test]
        public void DrugIsRefusedForTheAlicorn()
        {
            Assert.AreEqual(ItemUseOutcome.Refused, Decide("drug_x", "him", alicorn: true).Outcome);
            Assert.AreEqual(ItemUseOutcome.Potion, Decide("drug_x", "him", alicorn: false).Outcome);
        }

        /// <summary>
        /// <b><c>med</c> is not in the oracle's list.</b> This is the assertion that fails if someone
        /// "tidies" the check into <see cref="ItemUseRules.IsPotionTip"/>, which would take stimpaks
        /// and antidotes away from the alicorn — a gameplay change the oracle never makes.
        /// </summary>
        [Test]
        public void StimIsStillAllowedForTheAlicorn()
        {
            Assert.AreEqual(ItemUseOutcome.Potion, Decide("stim", "med", alicorn: true).Outcome);
            Assert.AreEqual(ItemUseOutcome.Potion, Decide("potion_purif", "med", alicorn: true).Outcome);
        }

        /// <summary>
        /// Food was already refused for the alicorn (<c>:624-633</c>) and must stay that way — the new
        /// branch must not have displaced it.
        /// </summary>
        [Test]
        public void FoodIsStillRefusedForTheAlicorn()
        {
            Assert.AreEqual(ItemUseOutcome.Refused, Decide("f_meat", "food", alicorn: true).Outcome);
            Assert.AreEqual(ItemUseOutcome.Potion, Decide("f_meat", "food", alicorn: false).Outcome);
        }

        /// <summary>
        /// A potion is usable mid-firefight — the alicorn branch must not have dragged in a battle
        /// guard on the way past. AS3's own comment is "no guards at all" and only the alicorn term
        /// was missing.
        /// </summary>
        [Test]
        public void PotionIsStillUsableInBattle()
        {
            ItemUseDecision decision = ItemUseRules.Decide(
                "potion_stim", "pot", false, false, false, false,
                inBattle: true, atBase: false, hardInventory: false, alicorn: false);

            Assert.AreEqual(ItemUseOutcome.Potion, decision.Outcome);
        }
    }
}
