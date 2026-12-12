using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins <see cref="OrganStageRules.StageFor"/> — AS3's organ trauma stage,
    /// <c>4 - Mathf.CeilToInt(hp / max * 4f)</c>, which <c>CharacterStats</c> computes on every organ
    /// write and reads back through <c>ApplyTraumaModifiers</c>.
    ///
    /// <para><b>The bug being guarded.</b> The expression was written out by hand at every organ site,
    /// so it could drift; worse, the save-load path restored organ <i>health</i> and never re-derived a
    /// single <i>stage</i>. A head-injured character therefore came back with <c>headSt = 0</c>, and
    /// <c>trauma_head</c>'s <c>mazilAdd</c> (+5° at stage 2, +15° at stage 3) disappeared with it. On a
    /// multiplayer host that is exactly the peer spread divergence: the client's sheet kept the perk,
    /// the host's simulated body did not, so the two spread cones differed for an injured player and
    /// only for an injured player.</para>
    ///
    /// <para><b>Why the numbers are literals and not <c>StageFor</c> calls.</b> A test that asserts
    /// <c>StageFor(hp, max) == expected</c> where <c>expected</c> is itself computed by the rule proves
    /// nothing under mutation — both sides move together. Every expectation below is a hand-computed
    /// integer from the oracle's own expression.</para>
    /// </summary>
    public class OrganStageRulesTests
    {
        /// <summary>The organ ceiling the shipped data uses (<c>Pers.as:847</c>, <c>inMaxHP = 200</c>).</summary>
        private const float InMaxHp = 200f;

        /// <summary>
        /// The ladder itself: full is 0, a quarter lost is 1, half is 2, three quarters is 3, empty is 4.
        /// The boundaries are where <c>Ceiling</c> decides, which is why each is pinned explicitly.
        /// </summary>
        [Test]
        public void TheStageIsTheQuarterOfTheOrganThatIsGone()
        {
            Assert.AreEqual(0, OrganStageRules.StageFor(200f, InMaxHp), "full health is stage 0");
            Assert.AreEqual(1, OrganStageRules.StageFor(150f, InMaxHp), "three quarters is stage 1");
            Assert.AreEqual(2, OrganStageRules.StageFor(100f, InMaxHp), "half is stage 2");
            Assert.AreEqual(3, OrganStageRules.StageFor(50f, InMaxHp), "one quarter is stage 3");
            Assert.AreEqual(4, OrganStageRules.StageFor(0f, InMaxHp), "an empty organ is stage 4");
        }

        /// <summary>
        /// The exact boundaries. <c>Ceiling</c> is why a stage changes AT the quarter, not past it:
        /// <c>150/200*4 = 3</c> exactly ceilings to 3 (stage 1), while <c>150.1/200*4 = 3.002</c> ceilings
        /// to 4 (stage 0). Getting this wrong by one shifts every trauma perk's rank by one, which is a
        /// 5°-15° spread difference rather than a rounding error.
        /// </summary>
        [Test]
        public void TheBoundariesAreCeilingsNotRoundings()
        {
            Assert.AreEqual(0, OrganStageRules.StageFor(199.9f, InMaxHp), "just below full still ceilings to 4");
            Assert.AreEqual(0, OrganStageRules.StageFor(150.1f, InMaxHp), "a hair above three quarters");
            Assert.AreEqual(1, OrganStageRules.StageFor(150f, InMaxHp), "exactly three quarters is stage 1");
            Assert.AreEqual(1, OrganStageRules.StageFor(149.9f, InMaxHp), "just below three quarters");
            Assert.AreEqual(2, OrganStageRules.StageFor(100f, InMaxHp), "exactly half is stage 2");
            Assert.AreEqual(3, OrganStageRules.StageFor(50f, InMaxHp), "exactly one quarter is stage 3");
            Assert.AreEqual(3, OrganStageRules.StageFor(0.1f, InMaxHp), "barely alive is still stage 3");
            Assert.AreEqual(4, OrganStageRules.StageFor(0f, InMaxHp), "only an empty organ is stage 4");
        }

        /// <summary>
        /// A negative organ value is what the damage paths can hand over before a death latch runs, and
        /// the rule deliberately does NOT clamp: AS3's expression returns <c>&gt; 4</c> there, and the
        /// clamp lives in <c>ApplyTraumaModifiers</c> (which takes <c>Mathf.Min(stage, 3)</c>). Clamping
        /// here would change what "did the stage move" compares against.
        /// </summary>
        [Test]
        public void ANegativeOrganIsNotClampedToFour()
        {
            Assert.AreEqual(8, OrganStageRules.StageFor(-200f, InMaxHp),
                "a negative organ reads past stage 4, exactly as the oracle's own expression does");
        }

        /// <summary>
        /// A ceiling of zero has no fraction. The callers all divide by <c>inMaxHP</c>, which is
        /// positive in every shipped state, so the guard exists to keep a malformed rig from producing
        /// a division result instead of an answer.
        /// </summary>
        [Test]
        public void ANonPositiveCeilingReadsAsHealthy()
        {
            Assert.AreEqual(0, OrganStageRules.StageFor(100f, 0f));
            Assert.AreEqual(0, OrganStageRules.StageFor(100f, -50f));
        }

        /// <summary>
        /// The shape a caller relies on: healing never raises the stage, damage never lowers it. Swept
        /// across the whole organ so an inverted comparison cannot pass on the five pinned points above.
        /// </summary>
        [Test]
        public void TheStageNeverRisesAsTheOrganIsHealed()
        {
            int previous = OrganStageRules.StageFor(0f, InMaxHp);
            for (int hp = 1; hp <= (int)InMaxHp; hp++)
            {
                int stage = OrganStageRules.StageFor(hp, InMaxHp);
                Assert.LessOrEqual(stage, previous,
                    $"stage rose from {previous} to {stage} while healing {hp - 1} -> {hp}");
                previous = stage;
            }

            Assert.AreEqual(0, previous, "a full organ must end at stage 0");
        }
    }
}
