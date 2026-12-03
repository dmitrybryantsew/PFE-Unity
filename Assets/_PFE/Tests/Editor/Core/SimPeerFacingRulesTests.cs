using NUnit.Framework;
using PFE.Sim.Replication;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Behaviour of <see cref="SimPeerFacingRules"/> — the rule that lets a host draw a peer facing the
    /// way the peer's own screen does.
    ///
    /// <para><b>Why this is executable and not a source lint.</b> The failure mode is numeric, not
    /// structural: a deadzone that is too small turns a peer whose stick rests at centre, and one that
    /// is too large leaves the body frozen facing one way. A lint can only prove the call site exists;
    /// only the values can say whether the rule is right. The rule lives in the sim layer rather than
    /// beside its caller in <c>Assets/PfeNet</c> for exactly this reason — that assembly is
    /// Assembly-CSharp, which this harness never compiles.</para>
    /// </summary>
    public sealed class SimPeerFacingRulesTests
    {
        [Test]
        public void AFullLeftIntentFacesLeft()
        {
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(-127, 1),
                "A peer holding full left must be drawn facing left. This is the reported symptom: " +
                "the client walks and fires left, the host draws it facing right.");
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(-14, 1),
                "One count past the deadzone must already turn the body.");
        }

        [Test]
        public void AFullRightIntentFacesRight()
        {
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(127, -1),
                "A peer holding full right must be drawn facing right, from a left-facing body.");
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(14, -1),
                "One count past the deadzone must already turn the body.");
        }

        /// <summary>
        /// The deadzone is the same one the local screen uses: <c>PlayerLocomotionController</c> calls an
        /// axis moving at <c>|input| &gt; 0.1</c> of full deflection, and the wire carries the axis as an
        /// <c>sbyte</c> against 127, so the boundary is <c>0.1 × 127 = 12.7</c>.
        /// </summary>
        [Test]
        public void TheDeadzoneIsTheOneTheLocalScreenUses()
        {
            Assert.AreEqual(13, SimPeerFacingRules.FacingDeadzone,
                "0.1 of full deflection against a ±127 axis is 12.7 counts, i.e. 13. Changing this " +
                "number makes the two screens disagree at the edge of the stick.");

            // The boundary assertions flip the HELD facing on purpose. With the held facing agreeing
            // with the intent, `>` and `>=` return the same value and the test cannot tell them
            // apart — a control that cannot fail is not a control. Holding the opposite facing makes
            // the boundary observable: at exactly 13 the body must still be facing the other way.
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(13, -1),
                "Exactly at the boundary is not past it: the local rule is `> 0.1`, not `>=`, so a " +
                "body holding left must not turn right at exactly 13 counts.");
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(-13, 1),
                "Exactly at the boundary is not past it, on the left too: a body holding right must " +
                "not turn left at exactly -13 counts.");
        }

        /// <summary>
        /// Inside the deadzone the facing HOLDS. A body that snapped to a default whenever the stick
        /// centred would flicker every time the player stopped, and the local rule it mirrors only
        /// changes facing while there is horizontal velocity to follow.
        /// </summary>
        [Test]
        public void InsideTheDeadzoneTheFacingHolds()
        {
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(0, -1),
                "A centred stick must not turn a left-facing body right.");
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(0, 1),
                "A centred stick must not turn a right-facing body left.");
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(12, -1),
                "Twelve counts is inside the deadzone and must hold the existing facing.");
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(-12, 1),
                "Twelve counts is inside the deadzone on the left too.");
        }

        /// <summary>
        /// The absent-facing case: a body that was never given one reads 0 from the record, and the rule
        /// must normalise it to the record's own default (+1) rather than propagating the zero into
        /// <c>localScale.x</c>, which would collapse the rig to a zero-width transform.
        /// </summary>
        [Test]
        public void AZeroFacingNormalisesToTheRecordDefault()
        {
            Assert.AreEqual(1, SimPeerFacingRules.FacingFromIntent(0, 0),
                "Zero is not a facing. Passing it through would set localScale.x = 0 and collapse the " +
                "sprite to nothing.");
            Assert.AreEqual(-1, SimPeerFacingRules.FacingFromIntent(0, -7),
                "Any negative value is left; only the sign is meaningful. A non-unit value must not " +
                "be propagated into localScale.x either — it would squash the rig by a factor of 7.");
        }
    }
}
