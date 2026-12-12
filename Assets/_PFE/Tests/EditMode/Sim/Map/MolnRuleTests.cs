using NUnit.Framework;
using PFE.Systems.Map;

namespace PFE.Tests.EditMode.Sim.Map
{
    /// <summary>
    /// Pins the arithmetic of AS3's periodic lightning emitter — <c>Box.as:554-569</c> (the countdown)
    /// and <c>Box.as:730-743</c> (<c>attMoln</c>).
    ///
    /// <para><b>Why pure.</b> The countdown is two integers and the discharge is a rectangle test; the
    /// rest of the feature is a scene full of colliders. A fixture that built a plate would throw
    /// <c>SecurityException</c> in the offline harness before the first assertion, which is how
    /// forty-seven emitters stayed inert while the room looked imported.</para>
    /// </summary>
    [TestFixture]
    public sealed class MolnRuleTests
    {
        /// <summary>
        /// The first fire is exactly <c>period</c> ticks after the phase — not one earlier, not one
        /// later.
        ///
        /// <para><b>The off-by-one is the whole risk.</b> AS3 increments, compares, then resets, so a
        /// period of 40 fires on the 40th tick after the counter was zero. A port that tested before
        /// incrementing would fire on the 39th; one that reset to 1 would fire every 39th thereafter.
        /// Both look right in a single-cycle test.</para>
        /// </summary>
        [Test]
        public void Step_FiresOnThePeriodthTick_NotBefore()
        {
            int ticks = 0;

            for (int i = 1; i <= 39; i++)
            {
                Assert.IsFalse(MolnRule.Step(ref ticks, 40), $"fired early on tick {i} of a 40-tick period");
            }

            Assert.IsTrue(MolnRule.Step(ref ticks, 40), "did not fire on the 40th tick of a 40-tick period");
            Assert.AreEqual(0, ticks, "the counter must reset to zero on the firing tick");
        }

        /// <summary>
        /// The cycle repeats at the same length for ever — the reset is to zero, not to the overshoot.
        /// </summary>
        [Test]
        public void Step_RepeatsAtTheSamePeriod()
        {
            int ticks = 0;
            int fires = 0;

            for (int i = 0; i < 120; i++)
            {
                if (MolnRule.Step(ref ticks, 40))
                {
                    fires++;
                }
            }

            Assert.AreEqual(3, fires, "120 ticks at a 40-tick period must discharge exactly three times");
        }

        /// <summary>
        /// A phase seeds the counter, so a plate authored <c>phase="15"</c> fires 25 ticks into the room
        /// rather than 40.
        ///
        /// <para><b>This is what makes the <c>moln</c> room crossable.</b> Every plate in that room
        /// authors a phase or a shorter period precisely so the row does not discharge in unison; a port
        /// that ignored the phase would make forty-seven plates fire on the same frame.</para>
        /// </summary>
        [Test]
        public void Step_AFreshPhaseShortensTheFirstCycle()
        {
            int ticks = 15;

            for (int i = 0; i < 24; i++)
            {
                Assert.IsFalse(MolnRule.Step(ref ticks, 40), $"fired early on step {i + 1} from phase 15");
            }

            Assert.IsTrue(MolnRule.Step(ref ticks, 40), "phase 15 did not shorten the first cycle to 25 ticks");
        }

        /// <summary>
        /// A period of zero fires on <b>every</b> tick, because <c>++t</c> makes <c>1 &gt;= 0</c>.
        ///
        /// <para><b>Pinned because it looks like a bug to guard against.</b> Clamping the period to 1
        /// would be a silent change to a value the data owns; no shipped plate authors zero, and the
        /// oracle's answer is unambiguous. If a future plate does author zero it is meant to be a wall
        /// of lightning.</para>
        /// </summary>
        [Test]
        public void Step_APeriodOfZeroFiresEveryTick()
        {
            int ticks = 0;

            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(MolnRule.Step(ref ticks, 0), "a zero period must fire on every tick");
                Assert.AreEqual(0, ticks);
            }
        }

        /// <summary>
        /// The default period is the oracle's declared field value, and it is not a round number in
        /// seconds by accident: 60 ticks is two seconds at 30 fps.
        /// </summary>
        [Test]
        public void DefaultPeriod_IsSixtyTicks()
        {
            Assert.AreEqual(60, MolnRule.DefaultPeriodTicks);
        }

        /// <summary>
        /// The overlap test is half-open: rectangles that share only an edge do <b>not</b> overlap.
        ///
        /// <para><b>The oracle's comparisons are all <c>&gt;=</c>/<c>&lt;=</c> against the neighbour's
        /// far edge</b> (<c>Box.as:736</c>), so a unit standing exactly on the plate's right edge is
        /// outside it. Turning any one of the four into a strict comparison would widen the plate by a
        /// pixel on that side — invisible in play, and exactly the kind of change a mutation harness is
        /// for.</para>
        /// </summary>
        [Test]
        public void Overlaps_IsHalfOpenOnAllFourEdges()
        {
            // Plate 0..10 on both axes.
            const float pMin = 0f, pMax = 10f;

            Assert.IsTrue(MolnRule.Overlaps(pMin, pMax, pMin, pMax, 2f, 8f, 2f, 8f), "a contained body must overlap");

            Assert.IsFalse(MolnRule.Overlaps(pMin, pMax, pMin, pMax, 10f, 20f, 2f, 8f), "touching the right edge must not overlap");
            Assert.IsFalse(MolnRule.Overlaps(pMin, pMax, pMin, pMax, -20f, 0f, 2f, 8f), "touching the left edge must not overlap");
            Assert.IsFalse(MolnRule.Overlaps(pMin, pMax, pMin, pMax, 2f, 8f, 10f, 20f), "touching the top edge must not overlap");
            Assert.IsFalse(MolnRule.Overlaps(pMin, pMax, pMin, pMax, 2f, 8f, -20f, 0f), "touching the bottom edge must not overlap");

            Assert.IsTrue(MolnRule.Overlaps(pMin, pMax, pMin, pMax, 9.5f, 20f, 2f, 8f), "one pixel of overlap must count");
            Assert.IsTrue(MolnRule.Overlaps(pMin, pMax, pMin, pMax, -20f, 0.5f, 2f, 8f), "one pixel of overlap on the left must count");
        }

        /// <summary>
        /// A body entirely outside on one axis does not overlap even when it spans the other.
        /// </summary>
        [Test]
        public void Overlaps_RequiresBothAxes()
        {
            Assert.IsFalse(MolnRule.Overlaps(0f, 10f, 0f, 10f, 2f, 8f, 11f, 20f),
                "a body above the plate overlapped it — the y axis was not tested");

            Assert.IsFalse(MolnRule.Overlaps(0f, 10f, 0f, 10f, 11f, 20f, 2f, 8f),
                "a body to the right of the plate overlapped it — the x axis was not tested");
        }
    }
}
