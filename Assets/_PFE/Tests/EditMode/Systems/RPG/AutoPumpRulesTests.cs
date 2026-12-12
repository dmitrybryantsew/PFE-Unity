using NUnit.Framework;
using PFE.Systems.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins the arithmetic of AS3 <c>Pers.autoPump()</c> (<c>Pers.as:1326-1391</c>) — the "Random
    /// skills" rule. The loop and the mutations live in <c>CharacterStats.AutoPump</c>; everything that
    /// can be got wrong silently is here: which pool, how many points, and the clamps.
    ///
    /// <para><b>The draws are lazy, and that is a test, not a detail.</b> The oracle's post-skill
    /// branch is <c>if(pool.length == 0 || level &gt;= postPersLevel &amp;&amp; Math.random() &lt; 0.2)</c>,
    /// so an empty normal pool consumes no random number and a level below 20 consumes none either. A
    /// port that rolled first would still look right in isolation and would desynchronise every later
    /// draw of the run — the ordered-stream rule this project keeps re-learning.</para>
    /// </summary>
    [TestFixture]
    public sealed class AutoPumpRulesTests
    {
        [Test]
        public void TheOraclesConstantsAreTheOnesInForce()
        {
            Assert.That(AutoPumpRules.MaxSkillLevel, Is.EqualTo(20), "Pers.maxSkLvl = 20 (Pers.as:11)");
            Assert.That(AutoPumpRules.MaxPostSkillLevel, Is.EqualTo(100), "Pers.maxPostSkLvl = 100 (:13)");
            Assert.That(AutoPumpRules.PostLevelThreshold, Is.EqualTo(20), "Pers.postPersLevel = 20 (:17)");
            Assert.That(AutoPumpRules.PostSkillChance, Is.EqualTo(0.2f), "Math.random() < 0.2 (:1344)");
            Assert.That(AutoPumpRules.TwoPointChance, Is.EqualTo(0.5f), "random() < 0.5 ? 2 : 1 (:1359)");
            Assert.That(AutoPumpRules.ThreePointChance, Is.EqualTo(0.15f), "random() < 0.15 (:1360)");
            Assert.That(AutoPumpRules.SkillIterationGuard, Is.EqualTo(1000), "_loc1_ = 1000 (:1333)");
            Assert.That(AutoPumpRules.PerkIterationGuard, Is.EqualTo(100), "_loc1_ = 100 (:1378)");
        }

        [Test]
        public void AnEmptyNormalPoolFallsThroughWithoutDrawing()
        {
            int draws = 0;

            bool usePost = AutoPumpRules.UsePostSkillPool(5, 0, () => { draws++; return 0.9f; });

            Assert.That(usePost, Is.True, "with nothing normal left to train, the post pool is the only one");
            Assert.That(draws, Is.EqualTo(0),
                "the oracle short-circuits on an empty pool, so no number is consumed here");
        }

        [Test]
        public void BelowLevelTwentyThePostBranchIsNotReachedAndNotDrawn()
        {
            int draws = 0;

            bool usePost = AutoPumpRules.UsePostSkillPool(19, 3, () => { draws++; return 0.0f; });

            Assert.That(usePost, Is.False);
            Assert.That(draws, Is.EqualTo(0),
                "`level >= 20` is tested BEFORE the roll; a draw here would be a number the oracle " +
                "never consumed");
        }

        [Test]
        public void AtLevelTwentyThePostBranchTakesExactlyOneDraw()
        {
            int draws = 0;

            Assert.That(AutoPumpRules.UsePostSkillPool(20, 3, () => { draws++; return 0.19f; }), Is.True);
            Assert.That(draws, Is.EqualTo(1));

            Assert.That(AutoPumpRules.UsePostSkillPool(20, 3, () => { draws++; return 0.2f; }), Is.False,
                "0.2 is not under 0.2");
            Assert.That(draws, Is.EqualTo(2));
        }

        [TestCase(0.49f, 0.99f, 2, TestName = "TwoPoints_UnderAHalf")]
        [TestCase(0.5f, 0.99f, 1, TestName = "OnePoint_AtExactlyAHalf")]
        [TestCase(0.9f, 0.14f, 3, TestName = "ThreePoints_TheUpgradeWins")]
        [TestCase(0.0f, 0.0f, 3, TestName = "ThreePoints_BothRollsLow")]
        public void RollAmountIsTwoOrOneThenUpgradedToThree(float twoOrOne, float three, int expected)
        {
            Assert.That(AutoPumpRules.RollAmount(twoOrOne, three), Is.EqualTo(expected));
        }

        [Test]
        public void ClampTakesTheSmallestOfPointsLeftAmountAndRoom()
        {
            Assert.That(AutoPumpRules.ClampAmount(10, 3, 0, 20), Is.EqualTo(3), "room is the only bound");
            Assert.That(AutoPumpRules.ClampAmount(2, 3, 0, 20), Is.EqualTo(2), "points left bound it");
            Assert.That(AutoPumpRules.ClampAmount(10, 3, 19, 20), Is.EqualTo(1), "one point of room left");
            Assert.That(AutoPumpRules.ClampAmount(10, 3, 20, 20), Is.EqualTo(0), "already capped");
            Assert.That(AutoPumpRules.ClampAmount(10, 3, 99, 100), Is.EqualTo(1), "post skills cap at 100");
        }

        [Test]
        public void PickIndexStaysInsideThePool()
        {
            Assert.That(AutoPumpRules.PickIndex(0f, 3), Is.EqualTo(0));
            Assert.That(AutoPumpRules.PickIndex(0.99f, 3), Is.EqualTo(2));
            Assert.That(AutoPumpRules.PickIndex(1f, 3), Is.EqualTo(2),
                "a generator that returned 1.0 must not index past the end");
            Assert.That(AutoPumpRules.PickIndex(0.5f, 0), Is.EqualTo(-1), "an empty pool has no index");
        }
    }
}
