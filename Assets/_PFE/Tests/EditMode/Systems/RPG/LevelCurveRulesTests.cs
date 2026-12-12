using NUnit.Framework;
using PFE.Systems.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins the two numbers the new-game rules move on the level curve — AS3 <c>Pers.as:665-676</c>.
    ///
    /// <para><b>Absolute, not multiplicative.</b> <c>fastxp</c> assigns <c>xpDelta = 3000</c> and
    /// <c>hardskills</c> assigns <c>levelSkAdd = 3</c>, whatever the asset says. The port's curve is a
    /// shared <c>ScriptableObject</c>, so these resolvers are also the test that says when a runtime
    /// copy is needed at all: an asset already at 3000 under <c>fastxp</c> must NOT be cloned, because
    /// cloning it would only add an object and change nothing.</para>
    /// </summary>
    [TestFixture]
    public sealed class LevelCurveRulesTests
    {
        [Test]
        public void TheOraclesValuesAreTheOnesInForce()
        {
            Assert.That(LevelCurveRules.FastXpDelta, Is.EqualTo(3000), "Pers.as:667 — xpDelta = 3000");
            Assert.That(LevelCurveRules.SlowLearnerSkillPoints, Is.EqualTo(3), "Pers.as:675 — levelSkAdd = 3");
        }

        [Test]
        public void WithoutTheRulesTheAssetIsTheAnswer()
        {
            Assert.That(LevelCurveRules.ResolveXpDelta(5000, false), Is.EqualTo(5000));
            Assert.That(LevelCurveRules.ResolveSkillPoints(5, false), Is.EqualTo(5));
            Assert.That(LevelCurveRules.NeedsOverride(5000, 5, false, false), Is.False);
        }

        [Test]
        public void FasterLevelUpsForcesThreeThousand()
        {
            Assert.That(LevelCurveRules.ResolveXpDelta(5000, true), Is.EqualTo(3000));
            Assert.That(LevelCurveRules.NeedsOverride(5000, 5, true, false), Is.True);
        }

        [Test]
        public void SlowLearnerForcesThreePoints()
        {
            Assert.That(LevelCurveRules.ResolveSkillPoints(5, true), Is.EqualTo(3));
            Assert.That(LevelCurveRules.NeedsOverride(5000, 5, false, true), Is.True);
        }

        [Test]
        public void BothRulesTogetherMoveBothNumbers()
        {
            Assert.That(LevelCurveRules.ResolveXpDelta(5000, true), Is.EqualTo(3000));
            Assert.That(LevelCurveRules.ResolveSkillPoints(5, true), Is.EqualTo(3));
            Assert.That(LevelCurveRules.NeedsOverride(5000, 5, true, true), Is.True);
        }

        [Test]
        public void AnAssetAlreadyCarryingTheValueNeedsNoCopy()
        {
            Assert.That(LevelCurveRules.NeedsOverride(3000, 5, true, false), Is.False,
                "the delta is already 3000 — cloning would change nothing");
            Assert.That(LevelCurveRules.NeedsOverride(5000, 3, false, true), Is.False,
                "the skill points are already 3 — cloning would change nothing");
            Assert.That(LevelCurveRules.NeedsOverride(3000, 3, true, true), Is.False);
        }
    }
}
