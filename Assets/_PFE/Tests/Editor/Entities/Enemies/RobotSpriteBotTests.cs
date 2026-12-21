using NUnit.Framework;
using PFE.Entities.Enemies.Archetypes;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Commit 6 — AS3 <c>UnitSpriteBot</c> (<c>fe/unit/UnitSpriteBot.as</c>) parity:
    ///
    /// <list type="number">
    ///   <item><description><b>0.95 coast damping.</b> <c>UnitSpriteBot.forces()</c> (<c>:41-52</c>)
    ///     replaces the base <c>isFly</c> arm (<c>Unit.as:1934-1952</c>) with pure
    ///     <c>dx *= 0.95; dy *= 0.95;</c> — no <c>maxSpeed</c> cap and no <c>brake</c> dead-zone. A
    ///     spritebot's <c>runSpeed</c> roll is <c>maxSpeed * 1.5</c> (≈ 15.6 px/f) and must not be
    ///     clamped to <c>moveSpeed</c> 8, and a slow coast below <c>brake</c> 1 must keep decaying
    ///     instead of snapping to zero.</description></item>
    ///   <item><description><b>elast = 0.8.</b> <c>UnitSpriteBot.as:30</c> — a wall hit reflects by
    ///     0.8, zero on death (<c>Unit.as:4371</c>).</description></item>
    ///   <item><description><b>alarma → zlo / setNull.</b> <c>zlo()</c> (<c>:86-94</c>) wakes the unit
    ///     (<c>vision = 1</c>, <c>aiState = 1</c>, frame 2); <c>alarma()</c> (<c>:72-80</c>) also sets
    ///     <c>aiTCh = 3</c>; <c>setNull(true)</c> (<c>:54-64</c>) returns it to <c>vision = 0.3</c>,
    ///     <c>aiState = 0</c>, frame 1 and a 5..54-tick timer.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class RobotSpriteBotTests
    {
        private const float Tolerance = 1e-4f;

        [Test]
        public void CoastDamping_PreservesFastRollsInsteadOfClampingToMoveSpeed()
        {
            Assert.AreEqual(0.95f, RobotSpriteBotRules.CoastDampingPerFrame, Tolerance,
                "UnitSpriteBot.as:45-46 — dx *= 0.95; dy *= 0.95;");
            Assert.AreEqual(0.95f, UnitFlyPhysics.SpriteBotCoastDampingPerFrame, Tolerance);

            // `move speed='8'` + the ±1 constructor jitter, runSpeed = maxSpeed * 1.5 → ~15.6 max.
            Vector2 rolled = new Vector2(15.6f, -15.6f);

            Vector2 coasted = UnitFlyPhysics.ApplyCoast(
                rolled, UnitFlyPhysics.SpriteBotCoastDampingPerFrame, 1f);
            Assert.AreEqual(15.6f * 0.95f, coasted.x, Tolerance);
            Assert.AreEqual(-15.6f * 0.95f, coasted.y, Tolerance);
            Assert.Greater(coasted.x, 8f,
                "the spritebot's run speed is above moveSpeed 8 and the 0.95 coast does not cap it");

            // The old path: UnitFlyPhysics.ApplyBrake with maxSpeed = 8 clamps the roll by 0.7.
            Vector2 oldBrake = UnitFlyPhysics.ApplyBrake(rolled, maxSpeed: 8f, brake: 1f, rateFrames: 1f);
            Assert.AreNotEqual(oldBrake.x, coasted.x);
            Assert.Less(oldBrake.x, coasted.x,
                "the flyer cap-and-decay must not trim a spritebot's roll");
        }

        [Test]
        public void CoastDamping_HasNoBrakeDeadZone()
        {
            // Below brake = 1 the base flyer arm zeroes both axes; the spritebot override does not.
            Vector2 slow = new Vector2(0.5f, -0.9f);
            Vector2 coasted = UnitFlyPhysics.ApplyCoast(slow, 0.95f, 1f);

            Assert.AreEqual(0.475f, coasted.x, Tolerance);
            Assert.AreEqual(-0.855f, coasted.y, Tolerance);
            Assert.AreNotEqual(0f, coasted.x);
            Assert.AreNotEqual(0f, coasted.y);

            Vector2 deadZoned = UnitFlyPhysics.ApplyBrake(slow, maxSpeed: 10f, brake: 1f, rateFrames: 1f);
            Assert.AreEqual(0f, deadZoned.x);
            Assert.AreEqual(0f, deadZoned.y);
        }

        [Test]
        public void CoastDamping_ExponentiatesByRateFrames()
        {
            Vector2 v = new Vector2(10f, 20f);

            Vector2 oneFrame = UnitFlyPhysics.ApplyCoast(v, 0.95f, 1f);
            Assert.AreEqual(9.5f, oneFrame.x, Tolerance);
            Assert.AreEqual(19f, oneFrame.y, Tolerance);

            Vector2 twoFrames = UnitFlyPhysics.ApplyCoast(v, 0.95f, 2f);
            Assert.AreEqual(10f * 0.95f * 0.95f, twoFrames.x, Tolerance);
            Assert.AreEqual(20f * 0.95f * 0.95f, twoFrames.y, Tolerance);

            // A 60 Hz legacy step covers 0.6 canonical 30 Hz frames.
            Vector2 sixtyHz = UnitFlyPhysics.ApplyCoast(v, 0.95f, 0.6f);
            Assert.AreEqual(10f * Mathf.Pow(0.95f, 0.6f), sixtyHz.x, 1e-3f);
            Assert.AreEqual(20f * Mathf.Pow(0.95f, 0.6f), sixtyHz.y, 1e-3f);

            Vector2 zeroFrames = UnitFlyPhysics.ApplyCoast(v, 0.95f, -1f);
            Assert.AreEqual(v.x, zeroFrames.x, Tolerance);
            Assert.AreEqual(v.y, zeroFrames.y, Tolerance);
        }

        [Test]
        public void AlarmaToZlo_WakesVisionAiStateTimerAndVisualFrame()
        {
            // `UnitSpriteBot.alarma` (:72-80) → `zlo()` (:86-94) then `aiTCh = 3` (:78).
            Assert.AreEqual(1, RobotSpriteBotRules.AwakeAiState, "zlo: aiState = 1 (:89)");
            Assert.AreEqual(1f, RobotSpriteBotRules.VisionFor(RobotSpriteBotRules.AwakeAiState), Tolerance,
                "zlo: vision = 1 (:88)");
            Assert.AreEqual(2, RobotSpriteBotRules.VisualFrameFor(RobotSpriteBotRules.AwakeAiState),
                "zlo: vis.osn.gotoAndStop(2) (:90-93)");
            Assert.AreEqual(3, RobotSpriteBotRules.AlarmTimerTicks,
                "alarma: aiTCh = 3 (:78)");
        }

        [Test]
        public void SetNull_SleepsVisionAiStateVisualAndRollsAFiveToFiftyFourTimer()
        {
            // `UnitSpriteBot.setNull(true)` (:54-64).
            Assert.AreEqual(0, RobotSpriteBotRules.AsleepAiState, "setNull: aiState = 0 (:61)");
            Assert.AreEqual(0.3f, RobotSpriteBotRules.VisionFor(RobotSpriteBotRules.AsleepAiState), Tolerance,
                "setNull: vision = 0.3 (:60)");
            Assert.AreEqual(1, RobotSpriteBotRules.VisualFrameFor(RobotSpriteBotRules.AsleepAiState),
                "setNull: vis.osn.gotoAndStop(1) (:59)");
            Assert.AreEqual(5, RobotSpriteBotRules.SetNullTimerTicks(0),
                "setNull: floor(random * 50) + 5 (:62)");
            Assert.AreEqual(54, RobotSpriteBotRules.SetNullTimerTicks(49));
            Assert.AreEqual(5, RobotSpriteBotRules.SetNullTimerTicks(-10), "roll clamped to the range");
            Assert.AreEqual(54, RobotSpriteBotRules.SetNullTimerTicks(999), "roll clamped to the range");
        }

        [Test]
        public void WallElasticity_IsPointEightAndReflectsOnBothWalls()
        {
            Assert.AreEqual(0.8f, RobotSpriteBotRules.WallElasticity, Tolerance,
                "UnitSpriteBot.as:30 — elast = 0.8");
            Assert.AreEqual(1.5f, RobotSpriteBotRules.RunSpeedMultiplier, Tolerance,
                "UnitSpriteBot.as:26 — runSpeed = maxSpeed * 1.5");

            // AS3 `dx = ±Mathf.Abs(dx) * elast` (Unit.as:2069-2080 / :2225).
            Assert.AreEqual(12.48f, UnitFlyPhysics.WallBounceVelocityX(15.6f, leftWall: true, 0.8f), Tolerance,
                "a right-moving spritebot hitting the left wall bounces back at 0.8x");
            Assert.AreEqual(-12.48f, UnitFlyPhysics.WallBounceVelocityX(15.6f, leftWall: false, 0.8f), Tolerance,
                "a right-moving spritebot hitting the right wall reverses at 0.8x");
            Assert.AreEqual(12.48f, UnitFlyPhysics.WallBounceVelocityX(-15.6f, leftWall: true, 0.8f), Tolerance);
            Assert.AreEqual(-12.48f, UnitFlyPhysics.WallBounceVelocityX(-15.6f, leftWall: false, 0.8f), Tolerance);

            Assert.AreEqual(0f, UnitFlyPhysics.WallBounceVelocityX(15.6f, leftWall: true, 0f),
                "elast = 0 is the dead stop every other unit gets");
            Assert.AreEqual(0f, UnitFlyPhysics.WallBounceVelocityX(0f, leftWall: true, 0.8f));
        }
    }
}
