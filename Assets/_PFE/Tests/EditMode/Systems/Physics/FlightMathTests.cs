using NUnit.Framework;
using PFE.Systems.Physics;

namespace PFE.Tests.EditMode.Systems.Physics
{
    /// <summary>
    /// Pins <see cref="FlightMath"/> against <c>UnitPlayer.as</c>'s <c>isFly</c> arms —
    /// <c>:2500-2515</c> (the movement block), <c>:734-756</c> (the damping and the bob) and
    /// <c>:2825-2835</c> (the free vertical).
    ///
    /// <para><b>The bug being guarded.</b> <c>potion_fly</c> is a single stat
    /// (<c>&lt;sk id='ableFly' v1='1'/&gt;</c>, <c>AllData.as:6149</c>) and the port had no reader for
    /// it: no flight state, no wings, no gravity change. The potion was a coloured bottle. These
    /// constants are the oracle's own numbers, so a "tidy" 1.5× or a 0.5 bob divisor goes red here
    /// instead of becoming a feel change nobody can attribute.</para>
    /// </summary>
    public class FlightMathTests
    {
        /// <summary>littlepip's authored walk speed (<c>AllData.as:22</c>, <c>speed='7'</c>).</summary>
        private const float LittlepipWalkSpeed = 7f;

        /// <summary>
        /// <c>levidy = accel * 0.25</c> (<c>:361</c>) with <c>accel = 3.5</c> — i.e. 0.875 px/frame
        /// per held frame, which is half the swim's <c>plavdy</c> (1.75).
        /// </summary>
        [Test]
        public void VerticalImpulseIsAQuarterOfAcceleration()
        {
            Assert.AreEqual(0.875f, FlightMath.VerticalImpulsePixelsPerFrame(LittlepipWalkSpeed), 1e-5f);

            // The swim's impulse is exactly twice the flight's, because plavdy is accel*0.5 and
            // levidy is accel*0.25 on the same row. Pinned as a ratio so the two cannot drift apart
            // without one of the two files being edited.
            Assert.AreEqual(
                SwimMath.UpImpulsePixelsPerFrame(LittlepipWalkSpeed),
                FlightMath.VerticalImpulsePixelsPerFrame(LittlepipWalkSpeed) * 2f, 1e-5f);
        }

        /// <summary>
        /// <c>maxSpeed *= 1.3</c> and <c>_loc4_ = 0.5 * accel</c> (<c>:2502</c>, <c>:2514</c>): the
        /// potion is faster at the top end and slower to get there.
        /// </summary>
        [Test]
        public void SpeedUpAndAccelerationDown()
        {
            Assert.AreEqual(1.3f, FlightMath.SpeedMultiplier, 1e-5f);
            Assert.AreEqual(0.5f, FlightMath.AccelMultiplier, 1e-5f);
        }

        /// <summary>
        /// The two damping constants. They are exported for the record even though the port's motor
        /// owns drag itself — see the class doc for why applying both would be two drags in series.
        /// </summary>
        [Test]
        public void DampingIsTighterWithRunHeld()
        {
            Assert.AreEqual(0.96f, FlightMath.DampPerFrame(true), 1e-5f);
            Assert.AreEqual(0.9f, FlightMath.DampPerFrame(false), 1e-5f);

            // `dy *= 0.96` decays MORE slowly than `* 0.9`, which is the point: holding run keeps
            // the drift, releasing it bleeds it off.
            Assert.Greater(FlightMath.DampPerFrame(true), FlightMath.DampPerFrame(false));
        }

        /// <summary>
        /// The hover bob: <c>t_fly += 0.1</c> per frame, <c>dy += sin(t_fly) / 5</c> — so the bob's
        /// amplitude is 0.2 px/frame and its period is 20π frames (~2.1 s at 30 Hz).
        /// </summary>
        [Test]
        public void BobIsASineOverFive()
        {
            Assert.AreEqual(0f, FlightMath.Bob(0f), 1e-5f);
            Assert.AreEqual(0.2f, FlightMath.Bob((float)(System.Math.PI / 2)), 1e-5f);
            Assert.AreEqual(-0.2f, FlightMath.Bob((float)(-System.Math.PI / 2)), 1e-5f);

            // One step per frame, so the phase is a frame count and the period is 20π frames.
            Assert.AreEqual(0.1f, FlightMath.AdvanceFlightTime(0f), 1e-5f);
            Assert.AreEqual(1f, FlightMath.AdvanceFlightTime(0.9f), 1e-5f);
        }

        /// <summary>
        /// The toggle gate: <c>dJump &amp;&amp; ableFly &amp;&amp; loc.levitOn</c> (<c>:2713</c>), where
        /// the port answers <c>dJump</c> by being in the air-jump branch already. So this predicate
        /// is <c>ableFly</c> minus the one state that cancels flight outright.
        /// </summary>
        [Test]
        public void OnlyAbleFlyTogglesAndNeverUnderwater()
        {
            Assert.IsTrue(FlightMath.TogglesFlight(1, false));
            Assert.IsFalse(FlightMath.TogglesFlight(0, false), "No potion, no flight.");
            Assert.IsFalse(FlightMath.TogglesFlight(1, true), "Water cancels flight (UnitPlayer.as:1364).");
            Assert.IsFalse(FlightMath.TogglesFlight(0, true));
        }
    }
}
