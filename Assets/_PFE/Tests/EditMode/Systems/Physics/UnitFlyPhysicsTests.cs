using NUnit.Framework;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Tests.EditMode.Systems.Physics
{
    /// <summary>
    /// Pins AS3's <c>isFly</c> arm of <c>forces()</c> (<c>Unit.as:1934-1952</c>) as pure arithmetic:
    /// the 0.7 over-cap decay, the strict brake deadzone, how both compose over a step's canonical
    /// frames, and the difference between one brake per tick and the double brake the port used to
    /// apply on top of the brain's own.
    ///
    /// <para><b>The bug behind the parity test.</b> <c>FlyerBrain.Fly</c> applied the brake before
    /// adding thrust, and then the physics driver's <c>ApplyGravity</c> applied it again to the
    /// result — <c>0.7 * (0.7 * v + thrust)</c> instead of <c>0.7 * v + thrust</c>. A bat's 6
    /// px/frame dive came out at ~3.6 instead of ~5.2, and every flyer's thrust was truncated by an
    /// extra 30 %. The fix runs the brake exactly once, pre-thrust; these tests hold the two
    /// arithmetic orders apart so the regression is visible rather than a feel change.</para>
    /// </summary>
    public class UnitFlyPhysicsTests
    {
        /// <summary><c>dx *= 0.7</c> / <c>dy *= 0.7</c> once the squared speed exceeds the cap.</summary>
        [Test]
        public void OverCapDecaysBothAxesByPointSeven()
        {
            Vector2 braked = UnitFlyPhysics.ApplyBrake(
                new Vector2(8f, 0f), maxSpeed: 5f, brake: 0.1f, rateFrames: 1f);

            Assert.AreEqual(5.6f, braked.x, 1e-5f);
            Assert.AreEqual(0f, braked.y, 1e-5f);

            // The cap is on the LENGTH, not on either axis: (4,4) is 32 > 25, so both halves decay.
            Vector2 diagonal = UnitFlyPhysics.ApplyBrake(
                new Vector2(4f, 4f), maxSpeed: 5f, brake: 0.1f, rateFrames: 1f);

            Assert.AreEqual(2.8f, diagonal.x, 1e-5f);
            Assert.AreEqual(2.8f, diagonal.y, 1e-5f);
        }

        /// <summary>
        /// The comparison is strictly <c>&gt;</c>: a velocity exactly on the cap is not decayed.
        /// <c>Unit.as:1938</c> is <c>dx*dx + dy*dy &gt; maxSpeed*maxSpeed</c>.
        /// </summary>
        [Test]
        public void AtTheCapIsNotDecayed()
        {
            Vector2 braked = UnitFlyPhysics.ApplyBrake(
                new Vector2(3f, 4f), maxSpeed: 5f, brake: 0.1f, rateFrames: 1f);

            Assert.AreEqual(3f, braked.x, 1e-5f);
            Assert.AreEqual(4f, braked.y, 1e-5f);
        }

        /// <summary>
        /// <c>dx &gt; -brake &amp;&amp; dx &lt; brake</c> — strict on both ends, per axis, and it zeroes
        /// rather than scales. A value exactly equal to the brake survives.
        /// </summary>
        [Test]
        public void DeadZoneIsStrictPerAxis()
        {
            Vector2 inside = UnitFlyPhysics.ApplyBrake(
                new Vector2(0.49f, -0.49f), maxSpeed: 5f, brake: 0.5f, rateFrames: 1f);

            Assert.AreEqual(0f, inside.x);
            Assert.AreEqual(0f, inside.y);

            Vector2 onTheBoundary = UnitFlyPhysics.ApplyBrake(
                new Vector2(0.5f, -0.5f), maxSpeed: 5f, brake: 0.5f, rateFrames: 1f);

            Assert.AreEqual(0.5f, onTheBoundary.x, 1e-6f);
            Assert.AreEqual(-0.5f, onTheBoundary.y, 1e-6f);

            // One axis can be inside the band while the other is not — each is tested alone.
            Vector2 mixed = UnitFlyPhysics.ApplyBrake(
                new Vector2(0.2f, 2f), maxSpeed: 5f, brake: 0.5f, rateFrames: 1f);

            Assert.AreEqual(0f, mixed.x);
            Assert.AreEqual(2f, mixed.y, 1e-6f);
        }

        /// <summary>
        /// The deadzone absorbs the whole hover bob at AS3's <c>brake = 1</c> (<c>0.5 &lt; 1</c>), which
        /// is what stops a flying NPC's bob from accumulating into a climb. This is why the brake value
        /// is load-bearing and not decoration.
        /// </summary>
        [Test]
        public void DeadZoneAbsorbsTheHoverBob()
        {
            Vector2 absorbed = UnitFlyPhysics.ApplyBrake(
                new Vector2(0f, 0.5f), maxSpeed: 5f, brake: 1f, rateFrames: 1f);

            Assert.AreEqual(0f, absorbed.y);

            // A brake of exactly the bob's amplitude would NOT absorb it: the comparison is strict.
            Vector2 survives = UnitFlyPhysics.ApplyBrake(
                new Vector2(0f, 0.5f), maxSpeed: 5f, brake: 0.5f, rateFrames: 1f);

            Assert.AreEqual(0.5f, survives.y, 1e-6f);
        }

        /// <summary>
        /// A step covering <c>h</c> canonical frames decays by <c>0.7^h</c>; the deadzone is a
        /// threshold, not a rate, so it still runs once.
        /// </summary>
        [Test]
        public void RateFramesExponentiatesTheDecay()
        {
            Assert.AreEqual(7f,
                UnitFlyPhysics.ApplyBrake(new Vector2(10f, 0f), 5f, 0.1f, 1f).x, 1e-5f);
            Assert.AreEqual(4.9f,
                UnitFlyPhysics.ApplyBrake(new Vector2(10f, 0f), 5f, 0.1f, 2f).x, 1e-5f);
            Assert.AreEqual(10f * Mathf.Sqrt(0.7f),
                UnitFlyPhysics.ApplyBrake(new Vector2(10f, 0f), 5f, 0.1f, 0.5f).x, 1e-5f);
        }

        /// <summary>
        /// One brake per tick is <c>0.7*v + thrust</c>; the port's old double brake produced
        /// <c>0.7*(0.7*v + thrust)</c>. Both are computed here so the difference is pinned.
        /// </summary>
        [Test]
        public void SingleBrakePerTickKeepsTheThrustTheDoubleBrakeEats()
        {
            const float thrust = 1f;
            var start = new Vector2(10f, 0f);

            Vector2 single = UnitFlyPhysics.ApplyBrake(start, maxSpeed: 5f, brake: 0.1f, rateFrames: 1f);
            single.x += thrust;

            Vector2 doubled = UnitFlyPhysics.ApplyBrake(single, maxSpeed: 5f, brake: 0.1f, rateFrames: 1f);

            Assert.AreEqual(8f, single.x, 1e-5f, "0.7 * 10 + 1");
            Assert.AreEqual(5.6f, doubled.x, 1e-5f, "the old second brake: 0.7 * 8");

            Assert.AreNotEqual(single.x, doubled.x,
                "if these ever coincide the double-brake guard has lost its meaning");
            Assert.AreEqual(0.7f * single.x, doubled.x, 1e-5f,
                "the second pass must be exactly one more 0.7 decay — no deadzone interaction");
        }

        /// <summary>
        /// A throw keeps its momentum (<c>Unit.as:1936</c>). That gate lives on the controller seam
        /// because this helper has no unit state; the defaults it resolves are still worth pinning.
        /// </summary>
        [Test]
        public void DefaultsMatchTheOracleFields()
        {
            Assert.AreEqual(10f, UnitFlyPhysics.ResolveMaxSpeed(0f), 1e-5f);
            Assert.AreEqual(7f, UnitFlyPhysics.ResolveMaxSpeed(7f), 1e-5f);
            Assert.AreEqual(1f, UnitFlyPhysics.ResolveBrake(0f), 1e-5f);
            Assert.AreEqual(0.3f, UnitFlyPhysics.ResolveBrake(0.3f), 1e-5f);
        }
    }
}
