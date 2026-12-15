using NUnit.Framework;
using PFE.Sim.Replication;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// Pins the shared "which downed teammate is at my feet" choice. Host revives and peer revives
    /// both call this rule, so a disagreement here shows up in play as one machine offering a prompt
    /// the other refuses.
    /// </summary>
    [TestFixture]
    public sealed class SimReviveTargetRulesTests
    {
        private const float Reach = 2f;

        private static SimReviveCandidate Candidate(float x, float y, bool downed) =>
            new SimReviveCandidate(x, y, downed);

        [Test]
        public void PicksTheNearestDownedCandidateWithinReach()
        {
            SimReviveCandidate[] candidates =
            {
                Candidate(5f, 0f, true),
                Candidate(1f, 0f, true),
                Candidate(0f, 1.5f, true),
            };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(1));
        }

        [Test]
        public void SkipsStandingCandidatesEvenWhenCloser()
        {
            SimReviveCandidate[] candidates =
            {
                Candidate(0.1f, 0f, false),
                Candidate(1.5f, 0f, true),
            };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(1));
        }

        [Test]
        public void RefusesTargetsOutsideReachOrWithNoReach()
        {
            SimReviveCandidate[] candidates = { Candidate(3f, 0f, true) };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(-1));
            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, 0f), Is.EqualTo(-1));
            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, -1f), Is.EqualTo(-1));
        }

        [Test]
        public void ExactReachBoundaryIsInside()
        {
            SimReviveCandidate[] candidates = { Candidate(2f, 0f, true) };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(0));
        }

        [Test]
        public void ATieResolvesToTheLowestIndexDeterministically()
        {
            SimReviveCandidate[] candidates =
            {
                Candidate(1f, 0f, true),
                Candidate(-1f, 0f, true),
                Candidate(0f, 1f, true),
            };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(0));
            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(0),
                "the same inputs must pick the same teammate on every tick");
        }

        [Test]
        public void NonFinitePositionsAreSkippedNotAllowedToWin()
        {
            SimReviveCandidate[] candidates =
            {
                Candidate(float.NaN, 0f, true),
                Candidate(1f, 0f, true),
                Candidate(float.PositiveInfinity, 0f, true),
            };

            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, candidates, Reach), Is.EqualTo(1));
            Assert.That(SimReviveTargetRules.FindNearest(float.NaN, 0f, candidates, Reach), Is.EqualTo(-1));
        }

        [Test]
        public void NullOrEmptyCandidatesReturnNoTarget()
        {
            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, null, Reach), Is.EqualTo(-1));
            Assert.That(SimReviveTargetRules.FindNearest(0f, 0f, new SimReviveCandidate[0], Reach),
                Is.EqualTo(-1));
        }
    }
}
