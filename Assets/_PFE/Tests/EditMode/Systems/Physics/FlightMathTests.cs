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
        /// The sky room's two ceiling multipliers — <c>if(loc.sky) maxSpeed *= 3;</c>
        /// (<c>UnitPlayer.as:2463-2466</c>, before the isFly block) and the boost arm's own
        /// <c>if(loc.sky) maxSpeed *= 2;</c> (<c>:2507-2510</c>). In the Thunder Head arena the
        /// potion flies at <c>7 * 3 * 1.3 = 27.3</c> px/frame; the boost REPLACES that ceiling with
        /// <c>runSpeed * alicornFlyMult * 2</c> rather than compounding with the ×3.
        /// </summary>
        [Test]
        public void SkyRoomMultipliesTheFlyingCeiling()
        {
            Assert.AreEqual(3f, FlightMath.SkySpeedMultiplier, 1e-5f);
            Assert.AreEqual(2f, FlightMath.SkyBoostMultiplier, 1e-5f);

            float skyPotion = LittlepipWalkSpeed * FlightMath.SpeedMultiplier * FlightMath.SkySpeedMultiplier;
            Assert.AreEqual(27.3f, skyPotion, 1e-4f);

            // Boost in sky: runSpeed * alicornFlyMult * 2, never * 3 * 2.
            float runSpeed = LittlepipWalkSpeed * 2f;
            float skyBoost = FlightMath.AlicornFlySpeed(runSpeed, 1f) * FlightMath.SkyBoostMultiplier;
            Assert.AreEqual(28f, skyBoost, 1e-4f);
            Assert.AreNotEqual(
                FlightMath.AlicornFlySpeed(runSpeed, 1f) * FlightMath.SkySpeedMultiplier * FlightMath.SkyBoostMultiplier,
                skyBoost);
        }

        /// <summary>
        /// <c>_loc4_ = accel</c> in the boost arm (<c>:2505</c>) versus <c>0.5 * accel</c> otherwise
        /// (<c>:2514</c>): the Alicorn boost flies at full acceleration ramp, the potion at half.
        /// </summary>
        [Test]
        public void BoostRestoresTheFullAccelerationRamp()
        {
            Assert.AreEqual(1f, FlightMath.AccelMultiplierFor(true), 1e-5f);
            Assert.AreEqual(0.5f, FlightMath.AccelMultiplierFor(false), 1e-5f);
            Assert.AreEqual(FlightMath.AccelMultiplier, FlightMath.AccelMultiplierFor(false), 1e-5f);
        }

        /// <summary>
        /// <see cref="FlightMath.DampOverFrames"/> re-expresses the per-frame damp over a step's
        /// canonical frames: one frame is the raw factor, two frames its square.
        /// </summary>
        [Test]
        public void DampingComposesOverTheStepsFrames()
        {
            Assert.AreEqual(0.9f, FlightMath.DampOverFrames(false, 1f), 1e-5f);
            Assert.AreEqual(0.96f, FlightMath.DampOverFrames(true, 1f), 1e-5f);
            Assert.AreEqual(0.81f, FlightMath.DampOverFrames(false, 2f), 1e-5f);
            Assert.AreEqual(0.9216f, FlightMath.DampOverFrames(true, 2f), 1e-5f);
        }

        /// <summary>
        /// <c>t_fly += 0.1</c> per canonical frame, so a step covering half a frame advances the
        /// phase by 0.05 — the bob's period stays 20π frames at 60 Hz instead of halving.
        /// </summary>
        [Test]
        public void FlightTimeAdvancesByTheStepsFrames()
        {
            Assert.AreEqual(0.05f, FlightMath.AdvanceFlightTime(0f, 0.5f), 1e-6f);
            Assert.AreEqual(1f, FlightMath.AdvanceFlightTime(0.9f, 1f), 1e-6f);
            Assert.AreEqual(1f, FlightMath.AdvanceFlightTime(0.9f), 1e-6f);
        }

        /// <summary>
        /// The hover recurrence the player's flight actually integrates, with the damp the player
        /// arm applies (<c>UnitPlayer.as:734-756</c>): <c>dy = d*dy + Bob(t)</c>, <c>t += 0.1</c>.
        ///
        /// <para><b>The bug this guards.</b> Before <c>PlayerController.IsFlying</c> overrode the
        /// base virtual, the player's flyer arm never ran and nothing damped <c>dy</c>; the bob then
        /// accumulated into a steady climb (~2 px/frame, ~1200 px over 600 frames). Damped, the
        /// same bob is a bounded oscillation around a fixed level: peak |dy| ≈ 1.45 px/frame
        /// (d = 0.9), a ~29 px peak-to-peak position swing, zero mean velocity over time.</para>
        /// </summary>
        [Test]
        public void DampedHoverBobIsBoundedAndDoesNotDrift()
        {
            float t = 0f;
            float dy = 0f;
            float y = 0f;
            float maxAbsDy = 0f;
            float minY = float.MaxValue;
            float maxY = float.MinValue;
            float sumDyTail = 0f;
            const int TailFrames = 1000;

            for (int frame = 1; frame <= 3000; frame++)
            {
                dy *= FlightMath.DampOverFrames(false, 1f);
                t = FlightMath.AdvanceFlightTime(t);
                dy += FlightMath.Bob(t);
                y += dy;

                if (frame > 200)
                {
                    if (System.Math.Abs(dy) > maxAbsDy) maxAbsDy = System.Math.Abs(dy);
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }

                if (frame > 3000 - TailFrames) sumDyTail += dy;
            }

            // Bounded vertical speed: the analytic peak of the damped sine series is ~1.451.
            Assert.Less(maxAbsDy, 1.46f, "damped hover speed must stay bounded");
            Assert.Greater(maxAbsDy, 1.40f, "the bob must still be the oracle's 0.2 px/frame sine");

            // Position oscillates around a fixed level: y stays between ~5 and ~35 px, a ~29 px
            // peak-to-peak swing, never climbing away.
            Assert.Less(y, 40f);
            Assert.Less(maxY - minY, 30f);
            Assert.Greater(maxY - minY, 28f);
            Assert.Less(minY, 6f);
            Assert.Greater(maxY, 34f);

            // Zero mean velocity: no net climb over the tail.
            float meanDy = sumDyTail / TailFrames;
            Assert.Less(System.Math.Abs(meanDy), 0.05f, "hover must not drift upward");

            // Control: the same recurrence with NO damping climbs without bound.
            float undampedDy = 0f, undampedY = 0f, undampedT = 0f;
            for (int frame = 1; frame <= 600; frame++)
            {
                undampedT += 0.1f;
                undampedDy += (float)System.Math.Sin(undampedT) / 5f;
                undampedY += undampedDy;
            }
            Assert.Greater(undampedY, 1000f, "control: undamped bob is the reported constant pull-up");
        }

        /// <summary>
        /// The flying ceiling is the oracle's LADDER then the <c>isFly</c> multiply — not a flat
        /// <c>walkSpeed * 1.3</c>. <c>UnitPlayer.as:2463-2466</c> sky ×3, then <c>:2472-2474</c>
        /// <c>if(isRun &amp;&amp; stay) maxSpeed = runSpeed</c> (an assignment that replaces the ×3),
        /// then <c>:2500-2502</c> <c>if(isFly) maxSpeed *= 1.3</c>.
        ///
        /// <para><b>The bug this guards.</b> Once flight is on (<c>isFly</c> is a toggle, the
        /// Alicorn Armour grants <c>ableFly</c>), the port's flying branch assigned
        /// <c>walkSpeed * 1.3</c> and never read the run key, so holding Shift on the ground with
        /// flight on gave 9.1 px/frame instead of the oracle's 18.2 — sprinting was dead while
        /// flying. These are the oracle's own numbers for littlepip (walk 7, run 14).</para>
        /// </summary>
        [Test]
        public void FlyingCeilingKeepsTheRunKeyWhileGrounded()
        {
            float runSpeed = LittlepipWalkSpeed * 2f;

            // Grounded + run held: runSpeed * 1.3 — the run assignment replaces walk (and the sky x3).
            Assert.AreEqual(18.2f,
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: true, inSky: false), 1e-4f);
            Assert.AreEqual(18.2f,
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: true, inSky: true), 1e-4f,
                "isRun && stay is an assignment: a grounded runner in a sky room does NOT get x3");

            // Not running, normal room: walkSpeed * 1.3 — the run key is what makes the difference.
            Assert.AreEqual(9.1f,
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: false, inSky: false), 1e-4f);
            Assert.Greater(
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: true, inSky: false),
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: false, inSky: false) * 1.9f,
                "a grounded flyer holding Shift must run at ~2x the walk ceiling, not the same 1.3x");

            // Not running, sky room: the `:2463-2466` x3 sits before the isFly x1.3.
            Assert.AreEqual(27.3f,
                FlightMath.FlyingCeiling(LittlepipWalkSpeed, runSpeed, running: false, inSky: true), 1e-4f);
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
