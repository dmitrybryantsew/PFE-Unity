using NUnit.Framework;
using PFE.Sim.Units;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Pins <see cref="SneakEyeRules"/> and <see cref="PerceptionMarkerRules"/> — the two readouts the
    /// Oracle gives the player about being seen: the <c>vis.visibility</c> ring
    /// (<c>GUI.setVisibility</c>, <c>inter/GUI.as:971-984</c>) and the <c>(ʘ)</c> tag on the look-at
    /// prompt (<c>GUI.as:1446</c>).
    ///
    /// <para><b>Why this fixture exists.</b> The suspicion meter itself was already ported and pinned
    /// (<c>NoiseMath.Observation</c>, <c>NoiseMathTests</c>), but nothing read it out: the player could
    /// be three quarters of the way to being spotted with no indication at all. The <i>frame</i> the
    /// meter selects is where a plausible re-implementation goes wrong, in three separate ways — the
    /// 41-vs-81 saturation, the <c>obs &lt; 3</c> floor that skips the emptiest frames, and the double
    /// arithmetic AS3's <c>Number</c> implies. Each gets a case below.</para>
    /// </summary>
    [TestFixture]
    public sealed class SneakEyeRulesTests
    {
        /// <summary>AS3 <c>UnitPlayer.maxObs</c> (<c>:155</c>).</summary>
        private const float MaxObs = 20f;

        // ── The visibility gate ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Without <c>showObsInd</c> there is no eye at all — this is the flag a sneak plate or the
        /// <c>stealth</c> effect turns on, and the whole reason a concealment build has a HUD.
        /// </summary>
        [Test]
        public void TheEyeIsHiddenWithoutTheIndicator()
        {
            Assert.IsFalse(SneakEyeRules.IsVisible(false, 15f, false));
            Assert.IsTrue(SneakEyeRules.IsVisible(true, 15f, false));
        }

        /// <summary>
        /// <c>World.w.pip.active</c> suppresses the eye — the PipBuck covers the world, so the ring is
        /// hidden rather than drawn behind the device.
        /// </summary>
        [Test]
        public void TheEyeIsHiddenWhileThePipBuckIsOpen()
        {
            Assert.IsFalse(SneakEyeRules.IsVisible(true, 15f, true));
            Assert.IsTrue(SneakEyeRules.IsVisible(true, 15f, false));
        }

        /// <summary>
        /// <c>obs &lt; 3</c> hides it, so the boundary is <b>inclusive</b>: at exactly 3 the eye is
        /// visible. Pinned because <c>&gt;</c> is the natural tidy-up and it is off by one frame.
        /// </summary>
        [Test]
        public void TheEyeAppearsAtExactlyThreeObservation()
        {
            Assert.IsFalse(SneakEyeRules.IsVisible(true, 2.99f, false));
            Assert.IsTrue(SneakEyeRules.IsVisible(true, 3f, false), "GUI.as:977 `this.gg.obs < 3`");
        }

        // ── The frame index ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Frame 1 is the empty ring: <c>floor(0 / 20 * 40 + 1)</c>.
        /// </summary>
        [Test]
        public void AnEmptyMeterSelectsFrameOne()
        {
            Assert.That(SneakEyeRules.FrameIndex(0f, MaxObs), Is.EqualTo(1));
        }

        /// <summary>
        /// <b>The 41-vs-81 trap.</b> <c>obs</c> is clamped at <c>maxObs * 2</c>, so the formula yields
        /// up to <c>floor(2 * 40 + 1) = 81</c> — but the clip has 41 frames and <c>gotoAndStop</c>
        /// clamps. The ring is therefore <b>saturated for the whole upper half of the meter</b>, and
        /// that upper half is exactly where <c>obs &gt;= maxObs</c> has already committed the player to
        /// being spotted. Dividing by <c>maxObs * 2</c> instead would leave the ring half-full at the
        /// moment the world has seen you.
        /// </summary>
        [Test]
        public void TheRingSaturatesAtMaxObservationAndStaysThere()
        {
            Assert.That(SneakEyeRules.FrameIndex(MaxObs, MaxObs), Is.EqualTo(SneakEyeRules.FrameCount),
                "obs == maxObs is a full ring");
            Assert.That(SneakEyeRules.FrameIndex(MaxObs * 2f, MaxObs), Is.EqualTo(SneakEyeRules.FrameCount),
                "the ceiling is maxObs*2 = 40, which the 41-frame clip cannot show");
            Assert.That(SneakEyeRules.FrameIndex(19.9f, MaxObs), Is.LessThan(SneakEyeRules.FrameCount),
                "just below the commit threshold is still short of full");
        }

        /// <summary>
        /// The formula itself: <c>floor(obs / maxObs * 40 + 1)</c>.
        /// </summary>
        [Test]
        public void TheFrameFollowsTheFortyStepFormula()
        {
            Assert.That(SneakEyeRules.FrameIndex(10f, MaxObs), Is.EqualTo(21), "floor(0.5*40+1)");
            Assert.That(SneakEyeRules.FrameIndex(5f, MaxObs), Is.EqualTo(11), "floor(0.25*40+1)");
            Assert.That(SneakEyeRules.FrameIndex(15f, MaxObs), Is.EqualTo(31), "floor(0.75*40+1)");
        }

        /// <summary>
        /// <b>Double arithmetic, not float.</b> At an exact half the single-precision product lands a
        /// hair below the integer and <c>floor</c> returns one frame short — a defect invisible except
        /// at the ring's quarter marks, which is precisely where a player reads it.
        /// </summary>
        [Test]
        public void HalfTheMeterIsFrameTwentyOneNotTwenty()
        {
            Assert.That(SneakEyeRules.FrameIndex(1.5f, MaxObs), Is.EqualTo(4),
                "floor(0.075*40+1) — 2.9999998 in single precision would give 3");
            Assert.That(SneakEyeRules.FrameIndex(10f, MaxObs), Is.EqualTo(21));
        }

        /// <summary>
        /// The visible floor is frame 7, not frame 1: the <c>obs &lt; 3</c> gate hides everything below
        /// 3, so the eye pops in already about 15 % filled. The Oracle behaves this way; it is recorded
        /// so the pop is not "fixed" into a fade that the original does not have.
        /// </summary>
        [Test]
        public void TheEyeNeverDrawsItsEmptiestSixFrames()
        {
            int lowestVisible = SneakEyeRules.FrameIndex(SneakEyeRules.MinObservation, MaxObs);

            Assert.That(lowestVisible, Is.EqualTo(7), "floor(3/20*40+1)");
            Assert.That(lowestVisible, Is.GreaterThan(1),
                "frames 1..6 are unreachable in play because obs < 3 is hidden");
        }

        /// <summary>
        /// The meter's decay subtracts a flat 0.1 behind only an <c>obs &gt; 0</c> guard, so after a
        /// long drain it sits a hair below zero. <c>floor(-0.1 + 1)</c> is 0, which is not a frame;
        /// frame 1 is.
        /// </summary>
        [Test]
        public void ANegativeObservationStillYieldsFrameOne()
        {
            Assert.That(SneakEyeRules.FrameIndex(-0.05f, MaxObs), Is.EqualTo(1));
            Assert.That(SneakEyeRules.FrameIndex(-100f, MaxObs), Is.EqualTo(1));
        }

        /// <summary>
        /// A non-positive <c>maxObs</c> must not divide by zero — an authoring error is not a detection.
        /// </summary>
        [Test]
        public void AZeroMaxObservationFallsBackToFrameOne()
        {
            Assert.That(SneakEyeRules.FrameIndex(10f, 0f), Is.EqualTo(1));
            Assert.That(SneakEyeRules.FrameIndex(10f, -5f), Is.EqualTo(1));
        }

        // ── Fill fraction ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The renderer wants 0..1, and the mapping is exact at both ends and at the half.
        /// </summary>
        [Test]
        public void FillFractionIsExactAtBothEndsAndTheHalf()
        {
            Assert.That(SneakEyeRules.FillFraction(1), Is.EqualTo(0f));
            Assert.That(SneakEyeRules.FillFraction(21), Is.EqualTo(0.5f));
            Assert.That(SneakEyeRules.FillFraction(SneakEyeRules.FrameCount), Is.EqualTo(1f));
        }

        /// <summary>Frame indices outside the clip clamp rather than producing a negative or >1 fill.</summary>
        [Test]
        public void FillFractionClampsOutsideTheClip()
        {
            Assert.That(SneakEyeRules.FillFraction(0), Is.EqualTo(0f));
            Assert.That(SneakEyeRules.FillFraction(-3), Is.EqualTo(0f));
            Assert.That(SneakEyeRules.FillFraction(999), Is.EqualTo(1f));
        }

        /// <summary>The one-call path a renderer uses agrees with the two-step one.</summary>
        [Test]
        public void FillFractionForMatchesTheFrameIndex()
        {
            Assert.That(SneakEyeRules.FillFractionFor(10f, MaxObs), Is.EqualTo(0.5f));
            Assert.That(SneakEyeRules.FillFractionFor(0f, MaxObs), Is.EqualTo(0f));
            Assert.That(SneakEyeRules.FillFractionFor(MaxObs * 2f, MaxObs), Is.EqualTo(1f));
        }

        // ── The (ʘ) tag ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Nothing is tagged until the player can see the meter at all.
        /// </summary>
        [Test]
        public void NoTagWithoutTheIndicator()
        {
            Assert.IsFalse(PerceptionMarkerRules.ShouldMark(false, false, false, 5f, 0f));
            Assert.IsTrue(PerceptionMarkerRules.ShouldMark(true, false, false, 5f, 0f));
        }

        /// <summary>The player is never tagged, whatever its own observation power.</summary>
        [Test]
        public void ThePlayerIsNeverTagged()
        {
            Assert.IsFalse(PerceptionMarkerRules.ShouldMark(true, true, false, 99f, 0f));
        }

        /// <summary><c>doop</c> units are excluded — a decoy has no perception to report.</summary>
        [Test]
        public void ADoopIsNeverTagged()
        {
            Assert.IsFalse(PerceptionMarkerRules.ShouldMark(true, false, true, 99f, 0f));
        }

        /// <summary>
        /// <b>The boundary.</b> <c>observ &gt; sneak + 1</c> is strict, and with <c>sneak</c> dead at 0
        /// that is <c>observ &gt; 1</c> — so the neutral <c>observ = 1</c> unit is <i>not</i> tagged and
        /// the tag means "authored with sharp senses", not "is looking at you". <c>&gt;=</c> here would
        /// tag half the roster.
        /// </summary>
        [Test]
        public void TheTagRequiresStrictlyMoreThanOne()
        {
            Assert.IsFalse(PerceptionMarkerRules.ShouldMark(true, false, false, 1f, 0f),
                "observ == sneak + 1 is not enough");
            Assert.IsTrue(PerceptionMarkerRules.ShouldMark(true, false, false, 1.01f, 0f));
        }

        /// <summary>
        /// <c>gg.sneak</c> is never assigned in the Oracle (<c>UnitPlayer.as:151</c> declares 0 and
        /// <c>Armor.as:271</c> writes the armour object instead), so it is 0 in play — but the term is
        /// real, and this proves the rule reads it rather than hardcoding the live boundary.
        /// </summary>
        [Test]
        public void TheSneakTermIsNotHardcoded()
        {
            Assert.IsFalse(PerceptionMarkerRules.ShouldMark(true, false, false, 3f, 2f),
                "3 > 2 + 1 is false");
            Assert.IsTrue(PerceptionMarkerRules.ShouldMark(true, false, false, 3.5f, 2f));
        }
    }
}
