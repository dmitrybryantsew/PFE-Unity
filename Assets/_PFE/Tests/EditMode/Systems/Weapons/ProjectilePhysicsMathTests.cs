using System.IO;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Pins the AS3 px/frame → Unity per-second conversions for projectile physics.
    ///
    /// <para><b>Why these tests exist.</b> Before this fixture nothing asserted any of these numbers,
    /// which is exactly how the port accumulated four separate divergent gravity/acceleration
    /// literals — three of them fixed years apart. Every assertion below names the wrong value it is
    /// guarding against, so a regression fails with the reason attached rather than as an opaque
    /// number mismatch.</para>
    ///
    /// <para>They are pure-arithmetic tests: <see cref="ProjectilePhysicsMath"/> takes its inputs as
    /// arguments, so no GameObject, pool or running engine is needed. What they do <i>not</i> cover is
    /// the call site — <c>Projectile.Initialize</c> assigns the result in one line, and exercising that
    /// would require PlayMode.</para>
    ///
    /// <para>AS3 authority: <c>fe/weapon/Weapon.as</c> (bullets) and <c>fe/weapon/Trasser.as</c>
    /// (thrown objects).</para>
    /// </summary>
    [TestFixture]
    public class ProjectilePhysicsMathTests
    {
        /// <summary>
        /// Values here are far apart (0.3 vs 9 vs 18), so a loose delta still catches every real
        /// regression while tolerating float32 rounding in <c>0.01f * 30f * 30f</c>.
        /// </summary>
        private const float Tolerance = 1e-4f;

        // ── The two conversion factors ───────────────────────────────────────────────────────

        [Test]
        public void AccelerationScale_IsNine_NotTheVelocityFactor()
        {
            Assert.AreEqual(9f, ProjectilePhysicsMath.AccelerationScale, Tolerance,
                "A per-frame² acceleration converts by fps²/PPU = 9.");

            // The two idioms, spelled out. Getting these confused is the port's most common bug.
            Assert.AreEqual(0.3f, ProjectilePhysicsMath.VelocityScale, Tolerance,
                "A per-frame velocity converts by fps/PPU = 0.3.");
            Assert.AreEqual(30f, ProjectilePhysicsMath.AccelerationScale / ProjectilePhysicsMath.VelocityScale,
                Tolerance, "The acceleration factor is exactly fps = 30 times the velocity factor.");

            // `Is.Not.EqualTo(...).Within(...)` rather than the classic AreNotEqual: NUnit has no
            // AreNotEqual(double, double, double, string) overload, so that call silently binds to
            // AreNotEqual(object, object, string, params object[]) and fails to compile.
            Assert.That(ProjectilePhysicsMath.AccelerationScale, Is.Not.EqualTo(30f).Within(Tolerance),
                "`× SimClock.FramesPerSecond` is the VELOCITY idiom; using it on an acceleration is 3.33× too strong.");
            Assert.That(ProjectilePhysicsMath.AccelerationScale, Is.Not.EqualTo(0.3f).Within(Tolerance),
                "`× SimClock.FramesPerSecond / PPU` is also the velocity idiom; using it on an acceleration is 30× too weak.");
        }

        [Test]
        public void AccelerationScale_MatchesTheCanonicalTileQueryConstant()
        {
            // Not a tautology in intent: it pins the weapon path to the SAME constant the motor uses,
            // so the two cannot drift apart the way the port's three gravity literals did.
            Assert.AreEqual(TileQueryConstants.PerFrameAccelerationToUnitsPerSecondSquared,
                ProjectilePhysicsMath.AccelerationScale, Tolerance);
            Assert.AreEqual(TileQueryConstants.GravityUnitsPerSecondSquared,
                ProjectilePhysicsMath.AccelerationScale, Tolerance,
                "World.ddy is 1 px/frame², so gravity and the bare acceleration factor coincide.");
        }

        // ── BulletAcceleration: Weapon.as:1524-1558 ──────────────────────────────────────────

        [Test]
        public void BulletAcceleration_WithNoTerms_IsZero()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 0f, 0f, 0);
            Assert.AreEqual(0f, a.x, Tolerance);
            Assert.AreEqual(0f, a.y, Tolerance, "AS3 zeroes ddx/ddy at Weapon.as:1524.");
        }

        [Test]
        public void BulletAcceleration_GravityOnly_IsDownwardNine()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 1f, 0f, 0);
            Assert.AreEqual(0f, a.x, Tolerance);
            Assert.AreEqual(-9f, a.y, Tolerance,
                "Weapon.as:1558 `b.ddy += World.ddy * grav` = 1 × 9, downward (negative in Y-up).");

            Assert.That(a.y, Is.Not.EqualTo(-18f).Within(Tolerance),
                "The port used a 0.6 ddy literal here, making gravity 2× too strong.");
        }

        [Test]
        public void BulletAcceleration_GravityScalesLinearly()
        {
            Vector2 half = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 0.5f, 0f, 0);
            Assert.AreEqual(-4.5f, half.y, Tolerance,
                "`grav` is a MULTIPLIER on World.ddy, not a ddy itself.");
        }

        [Test]
        public void BulletAcceleration_FlameStrong_IsSevenPointTwo_NotTwentyFour()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.up, 0f, 0f, 1);
            Assert.AreEqual(0f, a.x, Tolerance);
            Assert.AreEqual(7.2f, a.y, Tolerance,
                "Weapon.as:1545 lift is 0.8 px/frame² upward → 0.8 × 9 = 7.2 units/s².");

            Assert.That(a.y, Is.Not.EqualTo(24f).Within(Tolerance),
                "0.8 × SimClock.FramesPerSecond = 24 is the velocity idiom: 3.33× too strong.");
        }

        [Test]
        public void BulletAcceleration_FlameWeak_IsOnePointEight_NotSix()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.up, 0f, 0f, 2);
            Assert.AreEqual(1.8f, a.y, Tolerance,
                "Weapon.as:1551 lift is 0.2 px/frame² upward → 0.2 × 9 = 1.8 units/s².");

            Assert.That(a.y, Is.Not.EqualTo(6f).Within(Tolerance),
                "0.2 × SimClock.FramesPerSecond = 6 is the velocity idiom: 3.33× too strong.");
        }

        [Test]
        public void BulletAcceleration_FlameAndGravity_AccumulateRatherThanOverwrite()
        {
            // THE regression guard for the structural half of the bug. AS3 adds all three terms
            // (Weapon.as:1536-1558); the port ASSIGNED in the flame branch, which discarded gravity.
            // 7.2 + (-9.0) = -1.8. A port that overwrote would report +7.2.
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.up, 1f, 0f, 1);

            Assert.AreEqual(-1.8f, a.y, Tolerance,
                "Flame lift ADDS to gravity (AS3 uses `+=` throughout), so a flame weapon with grav=1 "
                + "nets -1.8, not +7.2. Assigning instead of adding silently drops gravity.");

            Assert.That(a.y, Is.Not.EqualTo(7.2f).Within(Tolerance),
                "Overwriting rather than accumulating is the bug this pins.");
        }

        [Test]
        public void BulletAcceleration_Thrust_ScalesByNine_NotThirty()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 0f, 1f, 0);
            Assert.AreEqual(9f, a.x, Tolerance,
                "Weapon.as:1536 `b.ddx += cos(rot) * accel` is px/frame² → 1 × 9.");

            Assert.That(a.x, Is.Not.EqualTo(30f).Within(Tolerance),
                "`accel × SimClock.FramesPerSecond` = 30 is the velocity idiom: 3.33× too strong.");
        }

        [Test]
        public void BulletAcceleration_ThrustAndGravity_Compose()
        {
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 1f, 1f, 0);
            Assert.AreEqual(9f, a.x, Tolerance, "Horizontal thrust is unaffected by gravity.");
            Assert.AreEqual(-9f, a.y, Tolerance,
                "A rocket accelerating along +x still falls at full gravity until it gains lift.");
        }

        [Test]
        public void BulletAcceleration_ThrustFollowsTheAimDirection()
        {
            // 45° up-right, accel 0.7 px/frame²: 0.7 × 9 / √2 ≈ 4.4548 on each axis.
            var dir = new Vector2(1f, 1f).normalized;
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(dir, 0f, 0.7f, 0);

            Assert.AreEqual(4.4548f, a.x, 1e-3f);
            Assert.AreEqual(4.4548f, a.y, 1e-3f);
        }

        [Test]
        public void BulletAcceleration_AllThreeTerms_SumAsAs3Does()
        {
            // 1 × 9 (thrust +x) + 7.2 (flame 1) - 9 (gravity) = (9, -1.8).
            Vector2 a = ProjectilePhysicsMath.BulletAcceleration(Vector2.right, 1f, 1f, 1);
            Assert.AreEqual(9f, a.x, Tolerance);
            Assert.AreEqual(-1.8f, a.y, Tolerance);
        }

        // ── Thrown objects: Trasser.as:74-204 ───────────────────────────────────────────────

        [Test]
        public void SlidingFriction_IsEighteen_NotFour()
        {
            Assert.AreEqual(18f, ProjectilePhysicsMath.SlidingFriction(2f), Tolerance,
                "Trasser.as:78/82 applies `dx -= brake` once per frame, so brake (2, Trasser.as:45) "
                + "is a px/frame² quantity → 2 × 9 = 18 units/s².");

            Assert.That(ProjectilePhysicsMath.SlidingFriction(2f), Is.Not.EqualTo(4f).Within(Tolerance),
                "The port's `brake / SimClock.FramesPerSecond * 60f` = 4 was neither idiom: 4.5× too weak.");
        }

        [Test]
        public void SlidingFriction_ScalesLinearlyWithBrake()
        {
            Assert.AreEqual(9f, ProjectilePhysicsMath.SlidingFriction(1f), Tolerance);
            Assert.AreEqual(0f, ProjectilePhysicsMath.SlidingFriction(0f), Tolerance);
        }

        [Test]
        public void SettleThresholdVelocity_UsesTheVelocityIdiom()
        {
            // The trap in miniature: this threshold is compared against `dy`, which is a VELOCITY,
            // so it converts by ×0.3. Using the acceleration idiom would give 18 — 30× too high.
            Assert.AreEqual(0.6f, ProjectilePhysicsMath.SettleThresholdVelocity, Tolerance,
                "Trasser.as:204 `else if(this.dy > 2)`: 2 px/frame × 0.3 = 0.6 units/s.");

            Assert.That(ProjectilePhysicsMath.SettleThresholdVelocity, Is.Not.EqualTo(1f).Within(Tolerance),
                "The port's `0.5f / SimClock.FramesPerSecond * 60f` = 1.0 was 1.667× too high.");
            Assert.That(ProjectilePhysicsMath.SettleThresholdVelocity, Is.Not.EqualTo(18f).Within(Tolerance),
                "2 × 9 would be the acceleration idiom, applied to a velocity.");
        }

        [Test]
        public void SettleThreshold_IsExactlyTheAs3ThresholdInVelocityUnits()
        {
            Assert.AreEqual(
                ProjectilePhysicsMath.SettleThresholdPxPerFrame * ProjectilePhysicsMath.VelocityScale,
                ProjectilePhysicsMath.SettleThresholdVelocity, Tolerance);
        }

        // ── Thrown-object constants: WThrow overrides the bullet class's own defaults ─────────

        [Test]
        public void ThrowBounceRetention_IsWThrowsValue_NotTheBulletClassDefault()
        {
            Assert.AreEqual(0.4f, ProjectilePhysicsMath.ThrowBounceRetention, Tolerance,
                "WThrow.as:22 declares skok = 0.4 and WThrow.as:188 assigns it onto the bullet.");

            Assert.That(ProjectilePhysicsMath.ThrowBounceRetention, Is.Not.EqualTo(0.5f).Within(Tolerance),
                "0.5 is PhisBullet.as:23's own default, which WThrow overrides. Shipping it made every "
                + "bounce 25% more energetic than AS3.");
        }

        [Test]
        public void ThrowFloorDamping_IsWThrowsValue_NotTheBulletClassDefault()
        {
            Assert.AreEqual(0.6f, ProjectilePhysicsMath.ThrowFloorDamping, Tolerance,
                "WThrow.as:24 declares tormoz = 0.6 and WThrow.as:189 assigns it onto the bullet.");

            Assert.That(ProjectilePhysicsMath.ThrowFloorDamping, Is.Not.EqualTo(0.7f).Within(Tolerance),
                "0.7 is PhisBullet.as:25's own default, which WThrow overrides. Shipping it damped "
                + "horizontal speed 17% harder than AS3.");
        }

        [Test]
        public void BrakePxPerFrame2_IsTwo()
        {
            // Both classes that apply `dx -= brake` declare it as 2, and WThrow assigns 2 either way,
            // so unlike skok/tormoz this one was already correct — pinned so it stays that way.
            Assert.AreEqual(2f, ProjectilePhysicsMath.BrakePxPerFrame2, Tolerance,
                "Trasser.as:45 and WThrow.as:20 both declare brake = 2.");
        }

        // ── The bullet view's stretch (Bullet.as:213-226) ─────────────────────
        //
        // The block the port never implemented at all: `springMode` was imported, stored on the
        // WeaponDefinition and read by nothing, so a `spring='2'` laser drew an ordinary round. The
        // three branches are pinned individually because two of them are easy to confuse — the beam
        // measures DISTANCE FROM THE ORIGIN and the smear measures VELOCITY.

        [Test]
        public void ViewStretch_IsTheOraclesOwnDivisor_NotAUnitConversion()
        {
            // Both AS3 branches end in `/100`, and that 100 is the length the art is authored at. It is
            // NOT PixelToUnit's inverse, even though that is also 100 — the two agree numerically and
            // must not be conflated, because one would survive a PPU change and the other would not.
            Assert.AreEqual(100f, ProjectilePhysicsMath.ViewStretchReferencePx, Tolerance,
                "Bullet.as:215 `... / 100` and Bullet.as:221 `vis.scaleX = this.vel / 100`.");
        }

        [Test]
        public void ViewStretch_WithABeamChild_ScalesByDistanceFromTheOrigin()
        {
            // `if(vis.laser && this.spring >= 2) vis.laser.scaleX = dist / 100`. 250px of travel is a
            // 2.5x beam; at the muzzle it is zero-length, which is what makes it grow out of the gun.
            Assert.AreEqual(2.5f,
                ProjectilePhysicsMath.BulletViewScaleX(hasBeamChild: true, spring: 2,
                                                       velocityPxPerFrame: 999f,
                                                       distanceFromOriginPx: 250f), Tolerance,
                "the beam spans the distance travelled — Bullet.as:215");

            Assert.AreEqual(0f,
                ProjectilePhysicsMath.BulletViewScaleX(true, 2, 999f, 0f), Tolerance,
                "…and is zero-length at the instant of firing, not velocity-sized");
        }

        [Test]
        public void ViewStretch_WithNoBeamChild_FallsThroughToTheOtherBranches()
        {
            // The gate is the CHILD's existence as well as `spring`. This is the rule the port relied
            // on while every bullet lacked the child — and it is still the rule, because the call site
            // now decides what "the child" is (Projectile.BeamTransform: the named child, else the
            // visual itself for spring>=2, since the extracted art IS the beam). The function stays
            // ignorant of that: given no beam it must NOT stretch by distance, or ordinary rounds
            // would be smeared as if they were beams.
            Assert.AreEqual(1f,
                ProjectilePhysicsMath.BulletViewScaleX(hasBeamChild: false, spring: 2,
                                                       velocityPxPerFrame: 50f,
                                                       distanceFromOriginPx: 250f), Tolerance,
                "no `laser` child means no beam, whatever spring says — Bullet.as:213");
        }

        /// <summary>
        /// <b>The anchor that makes the beam reach the gun.</b> AS3 scales a child whose down-range end
        /// sits on the registration point, so it grows backwards. The port's beam art is exported
        /// centre-pivoted, so without this shift a 2.5x beam hangs half in front of the round and never
        /// reaches the muzzle — the owner-reported "laser beams spawn far away from the character".
        /// </summary>
        [Test]
        public void BeamAnchor_PushesTheCentreBackByHalfTheScaledLength()
        {
            // One unit of art at 2.5x is 2.5 units long, so its centre goes back 1.25 and the sprite
            // spans [-2.5, 0] in the round's local space: far end on the round, near end on the muzzle.
            Assert.AreEqual(-1.25f, ProjectilePhysicsMath.BeamAnchorOffsetX(1f, 2.5f), Tolerance,
                "a beam's far end belongs on the round, not at the round's centre");

            // Control: the offset is a function of the SCALED length, not a constant. At the instant of
            // firing the beam is zero-length and must not be shifted at all — otherwise every laser
            // would start one unit behind the gun.
            Assert.AreEqual(0f, ProjectilePhysicsMath.BeamAnchorOffsetX(1f, 0f), Tolerance,
                "a zero-length beam is not displaced — the shift scales with scaleX");
        }

        [Test]
        public void BeamMuzzleShift_SlidesTheBeamOntoTheGunOnlyDuringTheFade()
        {
            Vector2 firedFrom = new Vector2(1f, 0.5f);
            Vector2 walkedTo  = new Vector2(1.4f, 0.5f);

            // AS3 `Bullet.as:233-237` — during `liv < 4` the view is moved by (bulX − begx, bulY − begy),
            // i.e. by how far the muzzle has travelled since the shot left. A gun that walked 0.4 units
            // to the right pulls its beam's tail 0.4 units after it.
            Vector2 slide = ProjectilePhysicsMath.BeamMuzzleShift(4, true, walkedTo, firedFrom);
            Assert.AreEqual(0.4f, slide.x, Tolerance, "the beam follows the barrel by the muzzle's displacement");
            Assert.AreEqual(0f,   slide.y, Tolerance, "no vertical muzzle travel, no vertical slide");

            // The same call with the gun standing still is a no-op, not a 0.4 shift.
            Vector2 still = ProjectilePhysicsMath.BeamMuzzleShift(4, true, firedFrom, firedFrom);
            Assert.AreEqual(0f, still.x, Tolerance, "a stationary gun must not move its beam");
            Assert.AreEqual(0f, still.y, Tolerance);

            // ⚠ THE GATE. In flight (fade counter 0) AS3 keeps `begx/begy` frozen — a missed laser's
            // streak stays pointing at where the shot was taken for its whole 100-frame life. Widening
            // this to "while flying" is the obvious-looking improvement and it is a different game, so
            // the flight case is asserted to be zero even though the muzzle HAS moved.
            Vector2 inFlight = ProjectilePhysicsMath.BeamMuzzleShift(0, true, walkedTo, firedFrom);
            Assert.AreEqual(0f, inFlight.x, Tolerance,
                "in flight the tail is frozen at the firing point — Bullet.as only re-anchors under liv<4");
            Assert.AreEqual(0f, inFlight.y, Tolerance);

            // `if(this.weap)` — a round with no weapon behind it (an explosion's throwaway bullet, a
            // test rig) has no muzzle to read and keeps the tail it was fired with.
            Vector2 noGun = ProjectilePhysicsMath.BeamMuzzleShift(4, false, walkedTo, firedFrom);
            Assert.AreEqual(0f, noGun.x, Tolerance, "no muzzle source means no re-anchor — AS3's `if(this.weap)` guard");
            Assert.AreEqual(0f, noGun.y, Tolerance);
        }

        [Test]
        public void BeamFade_CountsDownFromOpaqueOverFourFrames()
        {
            // AS3 `Bullet.as:385-388` caps `liv` at 4 when a round detonates, and `:229-231` writes
            // `vis.alpha = liv / 4`. So the beam is drawn at full strength on the impact frame, then
            // 75 %, 50 %, 25 %, and released — four frames, 133 ms at 30 Hz.
            Assert.AreEqual(1f,    ProjectilePhysicsMath.BeamFadeAlpha(4), Tolerance, "impact frame: unchanged");
            Assert.AreEqual(0.75f, ProjectilePhysicsMath.BeamFadeAlpha(3), Tolerance);
            Assert.AreEqual(0.5f,  ProjectilePhysicsMath.BeamFadeAlpha(2), Tolerance);
            Assert.AreEqual(0.25f, ProjectilePhysicsMath.BeamFadeAlpha(1), Tolerance, "last visible frame");

            // 0 is "released", and the count is decremented in a loop, so the clamp is load-bearing
            // rather than defensive: without it a single overshoot would write a negative alpha.
            Assert.AreEqual(0f, ProjectilePhysicsMath.BeamFadeAlpha(0),  Tolerance, "released");
            Assert.AreEqual(0f, ProjectilePhysicsMath.BeamFadeAlpha(-3), Tolerance, "cannot go below zero");

            Assert.AreEqual(4, ProjectilePhysicsMath.BeamFadeFrames,
                "the fade length is AS3's `liv` cap, not a tunable");
        }

        [Test]
        public void DefaultLifetime_IsAs3sHundredFrames_NotThirtySeconds()
        {
            // `weapon/Bullet.as:27` — `liv = 100`, counted down once per 30 Hz step. The port stored
            // `30f` seconds here (900 frames, 9x the oracle) and the visible result was a laser fired
            // into the void leaving a full-screen muzzle-to-round streak for half a minute; several of
            // them stack into a bundle of beams, which is the owner's "it lives for too long".
            Assert.AreEqual(100, ProjectilePhysicsMath.DefaultLifetimeFrames,
                "the frame count is the oracle's, and it is what the seconds are derived from");

            Assert.AreEqual(100f / 30f, ProjectilePhysicsMath.DefaultLifetimeSeconds, Tolerance,
                "3.33 s at the canonical tick rate");

            // The regression this pins is an order of magnitude, not a percent: anything at or above
            // ten seconds is the old behaviour wearing a new expression.
            Assert.Less(ProjectilePhysicsMath.DefaultLifetimeSeconds, 10f,
                "a round that never hits anything must not outlive a few seconds");
        }

        [Test]
        public void ViewStretch_FastSpringOneRound_IsSmearedByVelocity_NotByDistance()
        {
            // `else if(this.spring == 1 && this.vel > 100) vis.scaleX = this.vel / 100`. The threshold
            // is on the AS3-space speed in px/frame, so 100 is inclusive-exclusive at the boundary:
            // vel == 100 must NOT smear (the oracle's `>` is strict), and the distance must be ignored.
            Assert.AreEqual(2f,
                ProjectilePhysicsMath.BulletViewScaleX(false, 1, 200f, 0f), Tolerance,
                "a fast spring-1 round smears by velocity — Bullet.as:221");

            Assert.AreEqual(1f,
                ProjectilePhysicsMath.BulletViewScaleX(false, 1, 100f, 0f), Tolerance,
                "vel == 100 is NOT > 100, so it stays unstretched");

            Assert.AreEqual(2f,
                ProjectilePhysicsMath.BulletViewScaleX(false, 1, 200f, 9999f), Tolerance,
                "…and the smear does not depend on how far the round has flown");
        }

        // ── Which transform the stretch writes (Bullet.as:213-227) ───────────────

        /// <summary>
        /// The beam arm targets the CHILD; the smear and the reset target the WHOLE VIEW. These are
        /// different transforms, so a rule that returned only a value could not express the block.
        /// </summary>
        [Test]
        public void ViewStretchTarget_BeamGoesToTheChild_TheOtherArmsToTheView()
        {
            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.BeamChild,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: true, spring: 2,
                                                            velocityPxPerFrame: 0f, hasDetonated: false),
                "a beam stretches `vis.laser` — Bullet.as:215");

            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.View,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: false, spring: 1,
                                                            velocityPxPerFrame: 200f, hasDetonated: false),
                "a smear stretches the whole view — Bullet.as:221");

            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.View,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: false, spring: 0,
                                                            velocityPxPerFrame: 0f, hasDetonated: false),
                "and everything else resets the view to natural size — Bullet.as:226");
        }

        /// <summary>
        /// <b>The one arm that writes nothing.</b> AS3's smear branch is
        /// <c>else if(spring == 1 &amp;&amp; vel &gt; 100) { if(!babah) vis.scaleX = vel/100; }</c> — so a round
        /// that has already detonated falls through the inner <c>if</c> and out of the chain entirely,
        /// leaving the last smear standing. Resetting it to 1 instead would be a visible pop.
        ///
        /// <para>The paired assertion is the control: the <i>same</i> inputs with <c>babah</c> false
        /// must target the view, or "None" would be indistinguishable from "this arm never runs".</para>
        /// </summary>
        [Test]
        public void ViewStretchTarget_DetonatedRoundInTheSmearArm_WritesNothing_NotAReset()
        {
            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.None,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: false, spring: 1,
                                                            velocityPxPerFrame: 200f, hasDetonated: true),
                "babah inside the smear arm leaves the previous smear alone — Bullet.as:219");

            // Control: identical but alive ⇒ the view, so `None` is not just "unreachable".
            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.View,
                ProjectilePhysicsMath.BulletViewScaleTarget(false, 1, 200f, hasDetonated: false),
                "…and the very same inputs with a live round DO write the view");
        }

        /// <summary>
        /// The beam arm wins on ORDER, and it is gated on the child as well as on <c>spring</c> — so a
        /// <c>spring &gt;= 2</c> weapon with no <c>laser</c> child must fall through to the view reset
        /// rather than being stretched by distance.
        /// </summary>
        [Test]
        public void ViewStretchTarget_SpringTwoWithNoBeamChild_FallsThroughToTheViewReset()
        {
            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.View,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: false, spring: 2,
                                                            velocityPxPerFrame: 999f, hasDetonated: false),
                "no `laser` child means no beam, whatever spring says — Bullet.as:213");

            // The velocity does not smuggle it into the smear arm either: that arm requires spring == 1.
            Assert.AreEqual(1f,
                ProjectilePhysicsMath.BulletViewScaleX(hasBeamChild: false, spring: 2,
                                                       velocityPxPerFrame: 999f, distanceFromOriginPx: 0f),
                Tolerance, "spring 2 with no child is a plain reset, not a velocity smear");
        }

        /// <summary>
        /// The beam arm outranks the smear arm: with a child and <c>spring &gt;= 2</c>, a speed above the
        /// smear threshold must still stretch the child by distance.
        /// </summary>
        [Test]
        public void ViewStretchTarget_BeamOutranksTheSmear()
        {
            Assert.AreEqual(ProjectilePhysicsMath.ViewScaleTarget.BeamChild,
                ProjectilePhysicsMath.BulletViewScaleTarget(hasBeamChild: true, spring: 2,
                                                            velocityPxPerFrame: 999f, hasDetonated: true),
                "the first matching branch wins, and `babah` only guards the smear — Bullet.as:213");
        }

        // ── The thrown object's spin ─────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>WThrow.as:192</c> — <c>dr = this.throwTip == 2 ? 0 : b.dx</c>. A sticky throwable
        /// (<c>throwTip == 2</c>: the dynamite/bomb family) is given no spin at all, and nothing later
        /// can start one, so the two other inputs must not be able to override it.
        /// </summary>
        [Test]
        public void Spin_StickyThrowable_NeverSpins_WhateverItsVelocity()
        {
            Assert.AreEqual(0f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(true, false, 18f, 18f), Tolerance,
                "a throwTip==2 object is spawned with dr = 0 — WThrow.as:192");

            Assert.AreEqual(0f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(true, true, 18f, 9f), Tolerance,
                "…and settling must not start a spin it was never given");
        }

        /// <summary>
        /// AS3 <c>PhisBullet.as:73</c> — <c>if(stay) { …this.dr = dx }</c>, i.e. while resting the spin
        /// follows the brake-decayed horizontal speed, which is what lets a grenade stop rolling.
        /// </summary>
        [Test]
        public void Spin_WhileResting_FollowsTheDecayingHorizontalSpeed()
        {
            // In flight: the spawn value. Resting: the live value, which the resting brake is shrinking.
            Assert.AreEqual(18f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(false, false, 18f, 7f), Tolerance,
                "in flight dr is the SPAWN dx, not the live one — WThrow.as:192");

            Assert.AreEqual(7f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(false, true, 18f, 7f), Tolerance,
                "once resting dr follows the live dx — PhisBullet.as:73");
        }

        /// <summary>
        /// The regression this function exists to prevent: a bounce flips the sign of <c>dx</c>, and
        /// AS3 does <b>not</b> refresh <c>dr</c> when it does. Recomputing the spin from the live
        /// velocity every frame would reverse the spin at every wall — a visible difference.
        /// </summary>
        [Test]
        public void Spin_AfterABounce_KeepsTheSpawnSign_NotTheLiveOne()
        {
            // Spawned travelling right (+18). It hits a wall and rebounds, so the live dx is now -18.
            // The oracle keeps spinning the way it started.
            Assert.AreEqual(18f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(false, false, 18f, -18f), Tolerance,
                "dr is NOT refreshed on a bounce — the sign stays as spawned");

            // The control: the same live value, once resting, IS used — so the test above is not
            // passing merely because the function ignores its last argument.
            Assert.AreEqual(-18f,
                ProjectilePhysicsMath.ThrownSpinDeltaDegrees(false, true, 18f, -18f), Tolerance,
                "…but the resting branch does read it, so the argument is not ignored");
        }

        // ── Room / sky bounds exit (Bullet.as:419-431) ────────────────────────────────────────

        // x ∈ [100, 500), y ∈ (200, 500] in Unity's Y-up world pixels.
        private static readonly Rect RoomRectPx = new Rect(100f, 200f, 400f, 300f);

        [Test]
        public void RoomBounds_XEdgesAreHalfOpen_AsInAs3()
        {
            // AS3 `X < 0 || X >= loc.spaceX * Tile.tileX`: the low edge is inside, the high edge
            // outside — the x axis is not flipped between AS3 and Unity.
            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(100f, 300f), RoomRectPx),
                "x == xMin is inside — AS3's `X < 0` is strict.");
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(99.9f, 300f), RoomRectPx),
                "x below xMin is outside — AS3's left edge.");
            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(499.9f, 300f), RoomRectPx));
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(500f, 300f), RoomRectPx),
                "x == xMax is outside — AS3's `X >= loc.spaceX * Tile.tileX`.");
        }

        [Test]
        public void RoomBounds_YEdgesAreFlippedForUnityYUp_AsInAs3()
        {
            // AS3 room-local Y is Y-down: `Y < 0` (above the room) is strict and `Y >= limY` (the
            // bottom) is outside. Flipped onto Unity's Y-up rect the interval is (yMin, yMax]: the
            // Unity bottom edge yMin is OUTSIDE, the Unity top edge yMax is INSIDE.
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(300f, 200f), RoomRectPx),
                "y == yMin is outside — AS3 `Y >= loc.spaceY * Tile.tileY` is inclusive on the bottom edge.");
            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(300f, 200.1f), RoomRectPx),
                "just above yMin is inside.");
            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(300f, 500f), RoomRectPx),
                "y == yMax is inside — AS3 `Y < 0` is strict, so the room's top edge belongs to it.");
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(300f, 500.1f), RoomRectPx),
                "above yMax is outside — AS3's sky edge.");
        }

        [Test]
        public void RoomBounds_MatchesTheAs3SpaceRectWithOrigin()
        {
            // A room 1200 x 800 px at world origin (500, 1000) — AS3 `loc.spaceX * Tile.tileX` /
            // `loc.spaceY * Tile.tileY`, which is `RoomTileQuery.WorldBoundsPx` here.
            var bounds = new Rect(500f, 1000f, 1200f, 800f);

            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(500f, 1800f), bounds),
                "the AS3 top-left corner (X = 0, Y = 0) is inside — yMax here.");
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(1700f, 1200f), bounds),
                "X >= limX (x == xMax) is outside.");
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(900f, 1000f), bounds),
                "Y >= limY (the room's bottom, y == yMin here) is outside.");
            Assert.IsTrue(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(900f, 1800.1f), bounds),
                "Y < 0 (above the room, y > yMax here) is outside.");
            Assert.IsFalse(ProjectilePhysicsMath.OutOfRoomBoundsPx(new Vector2(900f, 1799f), bounds),
                "one pixel below the sky edge is inside.");
        }

        // ── The `distExpl` proximity fuse (Weapon.as:1509-1513, Bullet.as:597-603) ─────────────

        [Test]
        public void DistExpl_ConstantsMatchTheOracle()
        {
            Assert.AreEqual(50f, ProjectilePhysicsMath.DistExplHalfWidthPx, Tolerance,
                "Bullet.as:599 `Math.abs(this.celX - X) < 50`.");
            Assert.AreEqual(200f, ProjectilePhysicsMath.DistExplHalfHeightPx, Tolerance,
                "Bullet.as:599 `Math.abs(this.celY - Y) < 200`.");
            Assert.AreEqual(0.3f, ProjectilePhysicsMath.DistExplChance, Tolerance,
                "Bullet.as:599 `Math.random() < 0.3`.");
        }

        [Test]
        public void DistExpl_BoxIsStrictOnBothAxes_InPixels()
        {
            var target = new Vector2(1000f, 1000f);

            Assert.IsTrue(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(1000f, 1000f), target),
                "dead on the target is inside the box.");
            Assert.IsTrue(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(950.1f, 1000f), target),
                "49.9 px horizontally is inside the 50 px half-width.");
            Assert.IsFalse(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(950f, 1000f), target),
                "50 px is NOT < 50 — the oracle's comparison is strict.");
            Assert.IsTrue(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(1000f, 1199.9f), target),
                "199.9 px vertically is inside the 200 px half-height.");
            Assert.IsFalse(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(1000f, 1200f), target),
                "200 px is NOT < 200 — strict.");
            Assert.IsTrue(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(950.1f, 1199.9f), target),
                "both axes must be inside for the AND to hold.");
            Assert.IsFalse(ProjectilePhysicsMath.WithinDistExplBoxPx(new Vector2(1000f, 799.9f), target),
                "the box is symmetric vertically; a 200 px miss below is outside.");
        }

        [Test]
        public void DistExpl_Eligibility_RequiresARealTargetAndAnExplosiveRadius()
        {
            var pos    = new Vector2(1000f, 1000f);
            var target = new Vector2(1010f, 1100f);

            Assert.IsTrue(ProjectilePhysicsMath.DistExplFuseEligible(true, 300f, pos, target));

            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseEligible(false, 300f, pos, target),
                "no target (AS3's celX/celY = -100000 sentinel, Bullet.as:47-49) disarms the fuse.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseEligible(true, 0f, pos, target),
                "explRadius == 0 means no blast and no fuse — Bullet.as:597 gates on explRadius > 0.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseEligible(true, -1f, pos, target));
            Assert.IsFalse(
                ProjectilePhysicsMath.DistExplFuseEligible(true, 300f, pos, new Vector2(1050f, 1100f)),
                "the box gate is part of eligibility so the caller does not draw a roll outside it.");
        }

        [Test]
        public void DistExpl_RollTriggersStrictlyBelowPointThree()
        {
            Assert.IsTrue(ProjectilePhysicsMath.DistExplFuseRollTriggers(0f), "roll 0 always detonates.");
            Assert.IsTrue(ProjectilePhysicsMath.DistExplFuseRollTriggers(0.2999f));
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseRollTriggers(0.3f),
                "0.3 is NOT < 0.3 — AS3's comparison is strict.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseRollTriggers(0.3001f));
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseRollTriggers(0.9999f));
        }

        [Test]
        public void DistExpl_CompositePredicate_ShortCircuitsLikeTheOracle()
        {
            var pos     = new Vector2(1000f, 1000f);
            var inside  = new Vector2(1020f, 1150f);
            var outside = new Vector2(1050f, 1000f);   // exactly 50 px away

            Assert.IsTrue(ProjectilePhysicsMath.DistExplFuseTriggers(true, 300f, pos, inside, 0.29f),
                "inside the box and a roll under 0.3 detonates.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseTriggers(true, 300f, pos, inside, 0.31f),
                "inside the box but a roll over 0.3 does not.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseTriggers(true, 300f, pos, outside, 0f),
                "outside the box never detonates however small the roll.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseTriggers(true, 0f, pos, inside, 0f),
                "no explosion radius never detonates.");
            Assert.IsFalse(ProjectilePhysicsMath.DistExplFuseTriggers(false, 300f, pos, inside, 0f),
                "no target never detonates.");
        }

        // ── Homing (weapon/SmartBullet.as:14-55, Weapon.as:1465-1468) ─────────────────────────

        private const float Dt30Hz = 1f / 30f;

        [Test]
        public void SmartBullet_ConstantsMatchTheOracle()
        {
            Assert.AreEqual(3f, ProjectilePhysicsMath.SmartBulletDefaultManeuverPxPerFrame, Tolerance,
                "SmartBullet.as:14 `public var manevr:Number = 3`.");
            Assert.AreEqual(150f, ProjectilePhysicsMath.SmartBulletMaxVelocityPxPerFrame, Tolerance,
                "SmartBullet.as:16 `public var maxVel:* = 150`.");
            Assert.AreEqual(45f, ProjectilePhysicsMath.SmartBulletMaxVelocityUnitsPerSecond, 1e-3f,
                "150 px/frame × 0.3 (the velocity idiom) = 45 units/s.");
            Assert.AreEqual(150f * ProjectilePhysicsMath.VelocityScale,
                ProjectilePhysicsMath.SmartBulletMaxVelocityUnitsPerSecond, Tolerance,
                "maxVel is a velocity, so it converts with ×0.3 — not ×9.");
        }

        [Test]
        public void ClampLength_IsNorma_ClampsLongerVectorsOnly_AndLeavesZeroAlone()
        {
            // Obj.as:248-257 — `norma(p, r)` shrinks only when |p|² > r²; it is a clamp, not a normalise.
            Vector2 shortVec = ProjectilePhysicsMath.ClampLength(new Vector2(5f, 0f), 10f);
            Assert.AreEqual(5f, shortVec.x, Tolerance, "a short vector is not grown to the cap.");
            Assert.AreEqual(0f, shortVec.y, Tolerance);

            Vector2 longVec = ProjectilePhysicsMath.ClampLength(new Vector2(20f, 0f), 10f);
            Assert.AreEqual(10f, longVec.x, Tolerance, "a longer vector is clamped to r.");
            Assert.AreEqual(0f, longVec.y, Tolerance);

            Vector2 diag = ProjectilePhysicsMath.ClampLength(new Vector2(3f, 4f), 2.5f);
            Assert.AreEqual(2.5f, diag.magnitude, Tolerance);
            Assert.AreEqual(1.5f, diag.x, Tolerance);
            Assert.AreEqual(2f, diag.y, Tolerance);

            Assert.AreEqual(Vector2.zero, ProjectilePhysicsMath.ClampLength(Vector2.zero, 10f),
                "the oracle's |p|² > r² guard leaves zero zero — no division by zero.");
            Assert.AreEqual(Vector2.zero, ProjectilePhysicsMath.ClampLength(new Vector2(3f, 4f), 0f),
                "maxLength 0 clamps to zero, as AS3's r=0 still multiplies by 0/len.");
        }

        [Test]
        public void SmartBulletStep_FarTarget_AddsTheFullManeuverVectorTowardTheTarget()
        {
            // Position (0,0), target 100 units = 10 000 px away to the upper right; velocity 20 px/frame
            // = 6 u/s along +x. norma clamps the 10 000 px delta to the 5 px/frame maneuver, so the
            // steered vector is (20,0) + 5·(cos45°, sin45°) px/frame, then norma(p, 20) clamps it.
            var pos = Vector2.zero;
            var target = new Vector2(100f, 100f);
            var velocity = new Vector2(20f * ProjectilePhysicsMath.VelocityScale, 0f);
            float speed = 20f * ProjectilePhysicsMath.VelocityScale;

            var r = ProjectilePhysicsMath.SmartBulletStep(
                pos, velocity, speed, target, maneuverPxPerFrame: 5f,
                accelPxPerFrame2: 0f, dt: Dt30Hz);

            Assert.Greater(r.Velocity.y, 0f, "steering turns the round toward the target (+y).");
            Assert.Greater(r.Velocity.x, 0f);
            Assert.AreEqual(speed, r.Speed, Tolerance);
            Assert.AreEqual(speed, r.Velocity.magnitude, 1e-4f,
                "the steered vector is clamped to the scalar speed `vel` (SmartBullet.as:45).");

            float steer = 5f / Mathf.Sqrt(2f);
            float expectedAngle = Mathf.Atan2(steer, 20f + steer) * Mathf.Rad2Deg;
            Assert.AreEqual(expectedAngle,
                Mathf.Atan2(r.Velocity.y, r.Velocity.x) * Mathf.Rad2Deg, 1e-2f,
                "only the 5 px/frame maneuver (not the 10 000 px distance) is added — the clamp is in px/frame.");
        }

        [Test]
        public void SmartBulletStep_TurnRatePerFrame_IsTheManeuverOverSpeed()
        {
            // Target straight above 100 units away; velocity 20 px/frame = 6 u/s along +x; manevr 5 px/frame.
            // p = (20,0) + (0,5) = (20,5) px/frame. Its length 20.616 is BELOW the new scalar speed
            // (20 + 0.65 = 20.65 px/frame), so norma leaves it unclamped: the turn is exactly atan(5/20).
            var velocity = new Vector2(20f * ProjectilePhysicsMath.VelocityScale, 0f);
            float speed = 20f * ProjectilePhysicsMath.VelocityScale;
            var r = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, speed, new Vector2(0f, 100f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);

            float expectedTurn = Mathf.Atan2(5f, 20f) * Mathf.Rad2Deg;
            float actualTurn = Vector2.SignedAngle(velocity, r.Velocity);
            Assert.AreEqual(expectedTurn, actualTurn, 1e-2f,
                "per-frame turn is atan(manevr / speed) — SmartBullet adds the maneuver vector to dx/dy.");
            Assert.AreEqual((20f + 0.65f) * ProjectilePhysicsMath.VelocityScale, r.Speed, 1e-3f,
                "vel += accel at 30 Hz: 0.65 px/frame² × 0.3 = 0.195 units/s, so 20.65 px/frame = 6.195 u/s.");

            // A smaller navod (ttweap6's 4) is a shallower turn: atan(4/20) < atan(5/20).
            var r4 = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, speed, new Vector2(0f, 100f),
                maneuverPxPerFrame: 4f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);
            Assert.AreEqual(Mathf.Atan2(4f, 20f) * Mathf.Rad2Deg,
                Vector2.SignedAngle(velocity, r4.Velocity), 1e-2f,
                "navod is the maneuver: 5 turns harder than 4.");
        }

        [Test]
        public void SmartBulletStep_AccelerationFollowsTheSteeredVelocity_NotTheSpawnDirection()
        {
            // Spawned along +x at 20 px/frame (6 u/s), target straight above, ttweap5's accel (0.65).
            // Step 25 frames holding the target far above. The x component must decay toward zero as
            // the round turns: SmartBulletStep has no spawn-direction input at all, and SmartBullet
            // clamps the entire steered vector to the scalar speed every frame.
            var velocity = new Vector2(6f, 0f);
            float speed = 6f;
            var target = new Vector2(0f, 100f);
            const float accel = 0.65f;

            for (int i = 0; i < 25; i++)
            {
                var r = ProjectilePhysicsMath.SmartBulletStep(
                    Vector2.zero, velocity, speed, target,
                    maneuverPxPerFrame: 5f, accelPxPerFrame2: accel, dt: Dt30Hz);
                velocity = r.Velocity;
                speed = r.Speed;
            }

            Vector2 dir = velocity.normalized;
            Assert.Greater(dir.y, 0.98f,
                "after 25 frames the round points at the target — the steering turned it upward.");
            Assert.Less(Mathf.Abs(dir.x), 0.2f,
                "no residual +x drift: fixed spawn-direction ddx/ddy thrust is withheld for navod > 0.");
            Assert.AreEqual((20f + 25f * accel) * ProjectilePhysicsMath.VelocityScale, speed, 1e-3f,
                "scalar `vel` grows by accel per frame independently of the turn: 20 → 36.25 px/frame.");
            Assert.AreEqual(speed, velocity.magnitude, 1e-3f,
                "once aligned, norma clamps the vector to the scalar speed.");
        }

        [Test]
        public void SmartBulletStep_SpeedCap_Is150PxPerFrame_AndStopsAccelerating()
        {
            // 148 px/frame + 5 px/frame² one step would read 153 > 150; the declared ceiling wins
            // here so the step lands exactly on 150 px/frame.
            float speedAt148 = 148f * ProjectilePhysicsMath.VelocityScale;
            var velocity = new Vector2(speedAt148, 0f);
            var r = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, speedAt148, new Vector2(100f, 0f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 5f, dt: Dt30Hz);

            Assert.AreEqual(45f, r.Speed, 1e-3f,
                "SmartBullet.as:16 maxVel = 150 px/frame × 0.3 = 45 units/s.");
            Assert.AreEqual(45f, r.Velocity.magnitude, 1e-3f,
                "norma clamps the steered vector to the capped speed.");

            // At the cap, accel no longer adds: AS3's `if(vel < maxVel)` is false.
            float cap = ProjectilePhysicsMath.SmartBulletMaxVelocityUnitsPerSecond;
            var atCap = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, new Vector2(cap, 0f), cap, new Vector2(100f, 0f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 5f, dt: Dt30Hz);
            Assert.AreEqual(cap, atCap.Speed, Tolerance, "no acceleration once `vel` reaches maxVel.");

            // Repeated stepping from ttweap5's spawn speed converges to and stops at the 45 u/s cap.
            float speed = 15f * ProjectilePhysicsMath.VelocityScale;   // 15 px/frame = 4.5 u/s
            var vel = new Vector2(speed, 0f);
            for (int i = 0; i < 500; i++)
            {
                var step = ProjectilePhysicsMath.SmartBulletStep(
                    Vector2.zero, vel, speed, new Vector2(100f, 0f),
                    maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);
                vel = step.Velocity;
                speed = step.Speed;
            }
            Assert.AreEqual(45f, speed, 1e-3f,
                "ttweap5's 0.65 px/frame² accelerates from 4.5 u/s to the 45 u/s ceiling and stops.");
            Assert.AreEqual(45f, vel.magnitude, 1e-3f);
        }

        [Test]
        public void SmartBulletStep_ZeroDistance_AndNonPositiveGates_AreSafe()
        {
            // Target dead on the round: p = 0, `norma(0, manevr)` leaves it zero (Obj.as:251's
            // guard), p += velocity, and the result is the velocity clamped to the scalar speed.
            var velocity = new Vector2(6f, 0f);
            var r = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, 6f, Vector2.zero,
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0f, dt: Dt30Hz);
            Assert.IsFalse(float.IsNaN(r.Velocity.x) || float.IsNaN(r.Velocity.y), "no 0/0 from a zero delta.");
            Assert.AreEqual(velocity.x, r.Velocity.x, Tolerance);
            Assert.AreEqual(velocity.y, r.Velocity.y, Tolerance);
            Assert.AreEqual(6f, r.Speed, Tolerance);

            // Zero delta AND zero velocity stays zero; accel still grows the scalar speed from zero.
            var still = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, Vector2.zero, 0f, Vector2.zero,
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);
            Assert.AreEqual(Vector2.zero, still.Velocity, "zero state stays zero, not NaN.");
            Assert.AreEqual(0.65f * ProjectilePhysicsMath.AccelerationScale * Dt30Hz, still.Speed, Tolerance);

            // SmartBullet.as:34 — `manevr > 0`: a zero maneuver skips the whole block, including the
            // scalar-speed growth.
            var off = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, 6f, new Vector2(100f, 100f),
                maneuverPxPerFrame: 0f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);
            Assert.AreEqual(velocity.x, off.Velocity.x, Tolerance);
            Assert.AreEqual(velocity.y, off.Velocity.y, Tolerance);
            Assert.AreEqual(6f, off.Speed, Tolerance, "manevr == 0 skips the whole block — SmartBullet.as:34.");

            // dt == 0 changes nothing either.
            var noDt = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, 6f, new Vector2(100f, 100f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: 0f);
            Assert.AreEqual(velocity.x, noDt.Velocity.x, Tolerance);
            Assert.AreEqual(velocity.y, noDt.Velocity.y, Tolerance);
            Assert.AreEqual(6f, noDt.Speed, Tolerance);
        }

        [Test]
        public void SmartBulletStep_ScalesPerFrameIncrementsByDt_AtHalfStep()
        {
            // A 60 Hz tick is half a 30 Hz frame: frameScale = dt × 30 = 0.5, so both the maneuver cap
            // and the accel increment halve. At canonical dt = 1/30 frameScale is 1 and AS3 is matched 1:1.
            var velocity = new Vector2(6f, 0f);   // 20 px/frame
            float speed = 6f;

            var at30 = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, speed, new Vector2(0f, 100f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: Dt30Hz);
            var at60 = ProjectilePhysicsMath.SmartBulletStep(
                Vector2.zero, velocity, speed, new Vector2(0f, 100f),
                maneuverPxPerFrame: 5f, accelPxPerFrame2: 0.65f, dt: Dt30Hz * 0.5f);

            Assert.AreEqual(5f,
                20f * Mathf.Tan(Vector2.SignedAngle(velocity, at30.Velocity) * Mathf.Deg2Rad), 1e-2f);
            Assert.AreEqual(2.5f,
                20f * Mathf.Tan(Vector2.SignedAngle(velocity, at60.Velocity) * Mathf.Deg2Rad), 1e-2f,
                "steering clamp scales with dt×fps: half a frame turns by atan(2.5 / 20).");
            Assert.AreEqual(6f + 0.65f * ProjectilePhysicsMath.AccelerationScale * Dt30Hz, at30.Speed, 1e-3f);
            Assert.AreEqual(6f + 0.65f * ProjectilePhysicsMath.AccelerationScale * (Dt30Hz * 0.5f), at60.Speed, 1e-3f,
                "accel growth is units/s² × dt: half a frame adds half.");
        }

        // ── Wiring / source lints (these run offline; the Tick path itself needs the engine) ──

        private const string ProjectilePath               = "Entities/Weapons/Projectile.cs";
        private const string WeaponDefinitionPath         = "Data/Definitions/WeaponDefinition.cs";
        private const string WeaponStatsPath              = "Sim/Combat/IWeaponStats.cs";
        private const string ShotPlanPath                 = "Sim/Weapons/ShotPlan.cs";
        private const string RangedControllerPath         = "Sim/Weapons/Controllers/RangedWeaponController.cs";
        private const string ProjectileFactoryPath        = "Systems/Combat/ProjectileFactory.cs";
        private const string ProjectileSpawnerPath        = "Systems/Weapons/ProjectileSpawner.cs";

        [Test]
        public void Projectile_SimTick_DetonatesOnLifetimeExpiry_BeforeReturningToPool()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void SimTick(int tickIndex)");

            Assert.That(tick, Does.Contain("_lifetimeTimer <= 0f"));
            Assert.That(tick, Does.Contain("Detonate(expiryImpactWorld);"),
                "AS3 Bullet.as:252-255: `if(this.liv <= 0 && !this.vse && this.explRadius > 0) this.explosion();` " +
                "— an explosive round whose lifetime runs out must detonate.");
            Assert.That(tick, Does.Contain("EmitExplosionVisuals(expiryImpactWorld);"),
                "explosion() runs explRun() → explVis() (Bullet.as:705-720), so the blast's visuals fire too.");
            Assert.That(tick, Does.Contain("_explRadius > 0f && !_hasDetonated"),
                "the oracle gates the blast on explRadius > 0 and explosion() itself on !isExpl.");

            int expiryGate = tick.IndexOf("_lifetimeTimer <= 0f", System.StringComparison.Ordinal);
            int detonate   = tick.IndexOf("Detonate(expiryImpactWorld);", System.StringComparison.Ordinal);
            int release    = tick.IndexOf("_pendingReturnToPool = true;", System.StringComparison.Ordinal);
            Assert.That(detonate, Is.GreaterThan(expiryGate),
                "the detonation must sit inside the lifetime-expiry branch, not before it.");
            Assert.That(release, Is.GreaterThan(detonate),
                "AS3 removes the bullet in the same step (vse → loc.remObj, Bullet.as:256-262), so the " +
                "blast fires BEFORE the pool release is deferred.");
        }

        [Test]
        public void Projectile_SimTick_PopsTheRoundAtRoomBounds_AndRunsTheDistExplFuse()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void SimTick(int tickIndex)");

            // Bullet.as:419-431 — the bounds check runs at the top of run(), right after the move.
            Assert.That(tick, Does.Contain("_hasRoomBounds &&"));
            Assert.That(tick, Does.Contain("ProjectilePhysicsMath.OutOfRoomBoundsPx("));
            Assert.That(tick, Does.Contain("Detonate(boundsImpactWorld);"),
                "popadalo(0) calls explosion() when explRadius is set (Bullet.as:331-333).");
            Assert.That(tick, Does.Contain("EmitExplosionVisuals(boundsImpactWorld);"));
            Assert.That(tick, Does.Contain("StartImpactAnimation();"),
                "popadalo sets babah and caps liv at 4 (Bullet.as:385-389) — the port's stop path.");

            int lifetimeStep = tick.IndexOf("_lifetimeTimer -= dt;", System.StringComparison.Ordinal);
            int boundsCheck  = tick.IndexOf("OutOfRoomBoundsPx(", System.StringComparison.Ordinal);
            Assert.That(boundsCheck, Is.LessThan(lifetimeStep),
                "AS3 checks bounds inside run() BEFORE step() decrements liv, so a round that leaves the " +
                "room is popped on the same tick rather than flying its remaining lifetime.");

            // Bullet.as:597-603 — `distExpl` proximity fuse.
            Assert.That(tick, Does.Contain("ProjectilePhysicsMath.DistExplFuseEligible("),
                "the box/radius/target gate must go through the pure rule (50 x 200 px, explRadius > 0).");
            Assert.That(tick, Does.Contain("ProjectilePhysicsMath.DistExplFuseRollTriggers("),
                "the 30% roll is a pure rule too.");
            Assert.That(tick, Does.Contain("FuseRng().NextFloat()"),
                "the roll must come from the deterministic combat stream, not UnityEngine.Random.");
            Assert.That(tick, Does.Contain("Detonate(fuseImpactWorld);"),
                "popadalo(100) explodes (Bullet.as:331-333) — the fuse detonates.");
            Assert.That(tick, Does.Contain("EmitExplosionVisuals(fuseImpactWorld);"));

            int eligible = tick.IndexOf("DistExplFuseEligible(", System.StringComparison.Ordinal);
            int roll     = tick.IndexOf("FuseRng().NextFloat()", System.StringComparison.Ordinal);
            Assert.That(roll, Is.GreaterThan(eligible),
                "AS3's `&&` short-circuits, so the RNG is drawn only after the box test passes — " +
                "otherwise a round outside the box would advance the combat stream.");
        }

        [Test]
        public void Projectile_Initialize_CapturesTheSpawnRoomBounds_AndReceivesDistExpl()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);
            Assert.That(source, Does.Contain("bool distExpl      = false"),
                "Initialize must accept the distExpl flag (Weapon.as:767-770 → :172).");
            Assert.That(source, Does.Contain("Vector2? distExplTarget = null"),
                "Initialize must accept the snapshotted aim target (Weapon.as:1509-1513).");

            string init = SourceLint.MethodBody(
                source, "public void Initialize(float damage, float speed, Vector2 direction,");

            Assert.That(init, Does.Contain("_hasDistExplTarget = distExpl && distExplTarget.HasValue;"),
                "the port's stand-in for the -10000 sentinel: no target means the fuse is disarmed.");
            Assert.That(init, Does.Contain("_distExplTargetWorld = distExplTarget.GetValueOrDefault();"));
            Assert.That(init, Does.Contain("_physicsWorld.TryGetRoomTileQueryAt("),
                "the room's WorldBoundsPx must be captured at spawn (Bullet.as:419-431 binds the Location).");
            Assert.That(init, Does.Contain("room.WorldBoundsPx"));
            Assert.That(init, Does.Contain("_hasRoomBounds = true;"));
            Assert.That(init, Does.Contain("_hasRoomBounds = false;"),
                "no physics world or a spawn outside every room must leave the round unbounded — " +
                "isolated test rigs have no room and must keep working.");
        }

        [Test]
        public void Projectile_ResetProjectile_ClearsFuseAndRoomBoundsState()
        {
            string reset = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void ResetProjectile()");

            Assert.That(reset, Does.Contain("_distExpl            = false;"));
            Assert.That(reset, Does.Contain("_hasDistExplTarget   = false;"));
            Assert.That(reset, Does.Contain("_distExplTargetWorld = Vector2.zero;"));
            Assert.That(reset, Does.Contain("_hasRoomBounds       = false;"));
            Assert.That(reset, Does.Contain("_roomBoundsPx        = default;"));
            Assert.That(reset, Does.Contain("_combatRng           = null;"),
                "a pooled round must not carry the previous shot's fuse target, room or stream cache.");
        }

        [Test]
        public void WeaponDefinitionAndStats_CarryDistExpl()
        {
            string definition = SourceLint.ReadStripped(WeaponDefinitionPath);
            Assert.That(definition, Does.Contain("public bool distExpl;"));
            Assert.That(definition, Does.Contain("bool IWeaponStats.distExpl => distExpl;"));

            string stats = SourceLint.ReadStripped(WeaponStatsPath);
            Assert.That(stats, Does.Contain("bool distExpl { get; }"));
            Assert.That(stats, Does.Contain("public bool distExpl { get; set; }"));

            Assert.IsFalse(new PFE.Systems.Combat.WeaponSpec().distExpl,
                "the pure data container defaults to no fuse; only a distexpl weapon turns it on.");
        }

        [Test]
        public void ShotPlanAndRangedController_CarryDistExplAndTheAimTarget()
        {
            string plan = SourceLint.ReadStripped(ShotPlanPath);
            Assert.That(plan, Does.Contain("public readonly bool DistExpl;"));
            Assert.That(plan, Does.Contain("public readonly Vector2 DistExplTarget;"));
            Assert.That(plan, Does.Contain("bool distExpl         = false"),
                "optional with a false default, so every other controller's plan stays fuse-free.");

            string shoot = SourceLint.MethodBody(
                SourceLint.ReadStripped(RangedControllerPath), "private void Shoot()");
            Assert.That(shoot, Does.Contain("distExpl:       _def.distExpl"),
                "Weapon.as:1509-1513 — the weapon's distExpl flag reaches the plan.");
            Assert.That(shoot, Does.Contain("distExplTarget: _lastAimTarget"),
                "Weapon.as:1511-1512 — `b.celX = owner.celX; b.celY = owner.celY`; the controller's " +
                "aim target is the port's owner.celX/celY.");
        }

        [Test]
        public void SpawnerAndFactory_PlumbTheDistExplTarget()
        {
            string spawn = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileSpawnerPath), "private void SpawnProjectile(ShotPlan plan)");
            Assert.That(spawn, Does.Contain("distExplTarget: plan.DistExpl ? plan.DistExplTarget : (Vector2?)null"),
                "only a distExpl shot may hand the fuse a target — the rest keep AS3's sentinel.");

            string create = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileFactoryPath), "public Projectile Create(WeaponDefinition weapon");
            Assert.That(create, Does.Contain("distExpl:       weapon.distExpl"));
            Assert.That(create, Does.Contain("distExplTarget: distExplTarget"));
        }

        [Test]
        public void Ttweap4Asset_IsTheOnlyWeaponCarryingDistExpl()
        {
            // The AS3 oracle: exactly one weapon row carries `<phis distexpl>` — ttweap4,
            // `AllData.as:2014` (`<phis speed='50' deviation='15' distexpl='1' drot='6'/>`).
            string weaponsDir = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Weapons");
            Assert.IsTrue(Directory.Exists(weaponsDir), "weapons resource directory missing: " + weaponsDir);

            var carrying = new System.Collections.Generic.List<string>();
            foreach (string file in Directory.GetFiles(weaponsDir, "*.asset", SearchOption.TopDirectoryOnly))
            {
                string text = File.ReadAllText(file);
                if (text.Contains("distExpl: 1")) carrying.Add(Path.GetFileName(file));
            }

            CollectionAssert.AreEqual(new[] { "ttweap4.asset" }, carrying,
                "AS3 AllData.as:2014 is the only `distexpl` row; the imported assets must agree, and " +
                "ttweap4 must have it set (its asset lacked the field before this change).");
        }

        // ── Water entry / exit (Bullet.as:432-475) ─────────────────────────────────────────────

        [Test]
        public void IsExtinguishedByWater_IsExactlyTheFiveOracleTypes()
        {
            // Bullet.as:448 — D_FIRE, D_LASER, D_PLASMA, D_SPARK, D_ACID, and nothing else.
            var expected = new[]
            {
                DamageType.Fire,
                DamageType.Laser,
                DamageType.Plasma,
                DamageType.Spark,
                DamageType.Acid,
            };

            foreach (DamageType type in System.Enum.GetValues(typeof(DamageType)))
            {
                bool isExpected = System.Array.IndexOf(expected, type) >= 0;
                Assert.AreEqual(isExpected, ProjectilePhysicsMath.IsExtinguishedByWater(type),
                    $"Bullet.as:448: {type} {(isExpected ? "must" : "must not")} be extinguished by water.");
            }
        }

        [Test]
        public void EmitsWaterSplash_IsExactlyTheThreeBallisticTypes()
        {
            // Bullet.as:437 / :463 — D_BUL, D_PHIS, D_BLADE. Not D_EXPL, not the elemental types.
            var expected = new[]
            {
                DamageType.PhysicalBullet,
                DamageType.PhysicalMelee,
                DamageType.Blade,
            };

            foreach (DamageType type in System.Enum.GetValues(typeof(DamageType)))
            {
                bool isExpected = System.Array.IndexOf(expected, type) >= 0;
                Assert.AreEqual(isExpected, ProjectilePhysicsMath.EmitsWaterSplash(type),
                    $"Bullet.as:437: {type} {(isExpected ? "must" : "must not")} emit the `kap` splash.");
            }
        }

        [Test]
        public void StepWater_DryToWet_Ballistic_SplashesAndConsumesPartEmit()
        {
            // inWater == 0 (already sampled dry) → water tile: kap + sound(11), latch partEmit false,
            // inWater = 1, nothing extinguished.
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(0, water: true, partEmit: true, DamageType.PhysicalBullet);

            Assert.AreEqual(1, r.NextInWater, "inWater becomes 1 — Bullet.as:457.");
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.Entry, r.Splash,
                "a dry→wet ballistic round emits the entry `kap` — Bullet.as:437-439.");
            Assert.IsTrue(r.ConsumePartEmit, "`this.partEmit = false` — Bullet.as:445.");
            Assert.IsFalse(r.EmitSteam);
            Assert.IsFalse(r.Extinguish);
        }

        [Test]
        public void StepWater_DryToWet_Ballistic_WithPartEmitSpent_IsSilent()
        {
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(0, water: true, partEmit: false, DamageType.Blade);

            Assert.AreEqual(1, r.NextInWater);
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash);
            Assert.IsFalse(r.ConsumePartEmit);
            Assert.IsFalse(r.Extinguish);
        }

        [Test]
        public void StepWater_FromUnsampledMinusOne_Ballistic_DoesNotSplash()
        {
            // THE AS3 SUBTLETY: inWater is declared -1 (Bullet.as:51) and the entry splash branch
            // tests `this.inWater == 0`. A round spawned already inside water is still -1 on its
            // first step, so it must NOT splash there — only `inWater == 0` qualifies.
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(-1, water: true, partEmit: true, DamageType.PhysicalBullet);

            Assert.AreEqual(1, r.NextInWater, "inWater still latches to 1 on that first wet sample.");
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash,
                "inWater == -1 is NOT == 0, so the entry splash does not fire — Bullet.as:435.");
            Assert.IsFalse(r.ConsumePartEmit, "partEmit stays armed because no splash fired.");
            Assert.IsFalse(r.Extinguish);
        }

        [Test]
        public void StepWater_WetToWet_Ballistic_DoesNotRepeatTheSplash()
        {
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(1, water: true, partEmit: true, DamageType.PhysicalBullet);

            Assert.AreEqual(1, r.NextInWater);
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash,
                "the entry splash belongs to the inWater == 0 edge only — Bullet.as:435.");
            Assert.IsFalse(r.ConsumePartEmit);
        }

        [Test]
        public void StepWater_WetToDry_Ballistic_SplashesOnExit_WithNonNegatedSpray()
        {
            // Bullet.as:461-474 — `inWater == 1` exiting to dry emits `kap` + sound(11) and sets 0.
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(1, water: false, partEmit: true, DamageType.PhysicalMelee);

            Assert.AreEqual(0, r.NextInWater, "inWater becomes 0 — Bullet.as:474.");
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.Exit, r.Splash,
                "leaving water emits the exit `kap` — Bullet.as:463-465.");
            Assert.IsTrue(r.ConsumePartEmit);
            Assert.IsFalse(r.EmitSteam);
            Assert.IsFalse(r.Extinguish);
        }

        [Test]
        public void StepWater_WetToDry_Ballistic_WithPartEmitSpent_IsSilent()
        {
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(1, water: false, partEmit: false, DamageType.PhysicalBullet);

            Assert.AreEqual(0, r.NextInWater);
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash);
            Assert.IsFalse(r.ConsumePartEmit);
        }

        [Test]
        public void StepWater_DryToDry_And_UnsampledToDry_DoNothing()
        {
            foreach (int previous in new[] { -1, 0 })
            {
                ProjectilePhysicsMath.WaterStepResult r =
                    ProjectilePhysicsMath.StepWater(previous, water: false, partEmit: true,
                                                    DamageType.PhysicalBullet);

                Assert.AreEqual(0, r.NextInWater, "dry keeps/sets inWater = 0 — Bullet.as:474.");
                Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash);
                Assert.IsFalse(r.EmitSteam);
                Assert.IsFalse(r.Extinguish);
                Assert.IsFalse(r.ConsumePartEmit);
            }
        }

        [Test]
        public void StepWater_EnergyEntry_ExtinguishesAndSteams_ForEveryOracleType()
        {
            // Bullet.as:448-456: the deadliest branch — independent of the previous latch, and it
            // does NOT care about inWater == 0. Steam once (partEmit), then popadalo(0).
            var types = new[]
            {
                DamageType.Fire, DamageType.Laser, DamageType.Plasma,
                DamageType.Spark, DamageType.Acid,
            };

            foreach (DamageType type in types)
            {
                foreach (int previous in new[] { -1, 0, 1 })
                {
                    ProjectilePhysicsMath.WaterStepResult r =
                        ProjectilePhysicsMath.StepWater(previous, water: true, partEmit: true, type);

                    Assert.AreEqual(1, r.NextInWater, $"{type} in water: latch becomes 1.");
                    Assert.IsTrue(r.Extinguish,
                        $"{type} dies on any wet sample (Bullet.as:448-456), even when inWater was {previous}.");
                    Assert.IsTrue(r.EmitSteam,
                        $"{type} emits steam while partEmit is armed — Bullet.as:450-452.");
                    Assert.IsTrue(r.ConsumePartEmit, "steam clears partEmit — Bullet.as:453.");
                    Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash,
                        $"{type} is an energy type, never the ballistic kap.");
                }

                ProjectilePhysicsMath.WaterStepResult spent =
                    ProjectilePhysicsMath.StepWater(0, water: true, partEmit: false, type);

                Assert.IsTrue(spent.Extinguish, "extinguish is not gated on partEmit — Bullet.as:448.");
                Assert.IsFalse(spent.EmitSteam, "steam is gated on partEmit — Bullet.as:450.");
                Assert.IsFalse(spent.ConsumePartEmit);
            }
        }

        [Test]
        public void StepWater_EnergyOnDryTile_DoesNothing()
        {
            ProjectilePhysicsMath.WaterStepResult r =
                ProjectilePhysicsMath.StepWater(1, water: false, partEmit: true, DamageType.Fire);

            Assert.AreEqual(0, r.NextInWater);
            Assert.IsFalse(r.Extinguish, "only a wet sample extinguishes fire — Bullet.as:433/448.");
            Assert.IsFalse(r.EmitSteam);
            Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, r.Splash);
            Assert.IsFalse(r.ConsumePartEmit);
        }

        [Test]
        public void StepWater_OtherDamageTypes_CrossWaterUntouched()
        {
            // Venom / EMP / Cryo / Explosive etc. take neither the kap branch nor the extinguish
            // branch: they simply latch inWater.
            var others = new[]
            {
                DamageType.Explosive, DamageType.Venom, DamageType.EMP, DamageType.Cryo,
                DamageType.Poison, DamageType.Bleed, DamageType.Balefire, DamageType.Pink,
            };

            foreach (DamageType type in others)
            {
                ProjectilePhysicsMath.WaterStepResult wet =
                    ProjectilePhysicsMath.StepWater(0, water: true, partEmit: true, type);

                Assert.AreEqual(1, wet.NextInWater, $"{type}: inWater becomes 1.");
                Assert.AreEqual(ProjectilePhysicsMath.WaterSplashEdge.None, wet.Splash,
                    $"{type} is neither ballistic nor extinguishable.");
                Assert.IsFalse(wet.EmitSteam, $"{type} is not in the steam set.");
                Assert.IsFalse(wet.Extinguish, $"{type} crosses water.");
                Assert.IsFalse(wet.ConsumePartEmit);
            }
        }

        [Test]
        public void WaterSplash_ParticleCountTranscribesTheOracleFormula()
        {
            // `Math.floor(Math.random() * 5 + this.damage / 5)` — Bullet.as:442 / :468.
            Assert.AreEqual(0, ProjectilePhysicsMath.WaterSplashParticleCount(0f, 0f),
                "roll 0, damage 0 → floor(0) = 0; AS3 treats kol 0 as the default of 1.");
            Assert.AreEqual(5, ProjectilePhysicsMath.WaterSplashParticleCount(0f, 25f),
                "damage 25 / 5 = 5 with roll 0 → floor(5) = 5.");
            Assert.AreEqual(6, ProjectilePhysicsMath.WaterSplashParticleCount(0.99f, 7f),
                "floor(0.99 * 5 + 1.4) = floor(6.35) = 6.");
            Assert.AreEqual(3, ProjectilePhysicsMath.WaterSplashParticleCount(0.5f, 5f),
                "floor(2.5 + 1) = 3.");

            Assert.AreEqual(5f, ProjectilePhysicsMath.WaterSplashKolSpan, Tolerance,
                "Bullet.as:442 `Math.random() * 5`.");
            Assert.AreEqual(5f, ProjectilePhysicsMath.WaterSplashDamageDivisor, Tolerance,
                "Bullet.as:442 `this.damage / 5`.");
            Assert.AreEqual(10f, ProjectilePhysicsMath.WaterSplashSpeedPxPerFrame, Tolerance,
                "Bullet.as:440 `... / this.vel * 10`.");
        }

        [Test]
        public void WaterSplash_VelocityOverride_NegatesOnEntry_KeepsOnExit_AndMirrorsForAs3Space()
        {
            var right = new Vector2(100f, 0f);
            var up    = new Vector2(0f, 100f);

            // Entry: AS3 `-dx/vel*10`, `-dy/vel*10`.
            Vector2 entryRight = ProjectilePhysicsMath.WaterSplashVelocityOverride(
                ProjectilePhysicsMath.WaterSplashEdge.Entry, right);
            Assert.AreEqual(-10f, entryRight.x, Tolerance, "entry spray is opposite the travel direction.");
            Assert.AreEqual(0f, entryRight.y, Tolerance);

            // Exit: AS3 `+dx/vel*10`, `+dy/vel*10` — same direction as travel.
            Vector2 exitRight = ProjectilePhysicsMath.WaterSplashVelocityOverride(
                ProjectilePhysicsMath.WaterSplashEdge.Exit, right);
            Assert.AreEqual(10f, exitRight.x, Tolerance, "exit spray keeps the travel direction.");
            Assert.AreEqual(0f, exitRight.y, Tolerance);

            // Unity velocity +Y is UP; AS3 particle space runs Y DOWN. An upward-moving round has
            // a negative AS3 dy, so the entry override is +10 in AS3 space (sprayed downward).
            Vector2 entryUp = ProjectilePhysicsMath.WaterSplashVelocityOverride(
                ProjectilePhysicsMath.WaterSplashEdge.Entry, up);
            Assert.AreEqual(0f, entryUp.x, Tolerance);
            Assert.AreEqual(10f, entryUp.y, Tolerance,
                "AS3 particle space is Y-down, so upward travel maps to negative AS3 dy.");

            Vector2 exitUp = ProjectilePhysicsMath.WaterSplashVelocityOverride(
                ProjectilePhysicsMath.WaterSplashEdge.Exit, up);
            Assert.AreEqual(-10f, exitUp.y, Tolerance, "exit keeps the AS3 travel direction (up = -Y).");

            Assert.AreEqual(Vector2.zero,
                ProjectilePhysicsMath.WaterSplashVelocityOverride(
                    ProjectilePhysicsMath.WaterSplashEdge.Entry, Vector2.zero),
                "a stationary round has no normalised direction; the override is zero.");
            Assert.AreEqual(Vector2.zero,
                ProjectilePhysicsMath.WaterSplashVelocityOverride(
                    ProjectilePhysicsMath.WaterSplashEdge.None, right),
                "no splash edge → no override.");
        }

        [Test]
        public void Projectile_SimTick_StepsWaterBeforeUnitAndTileContacts()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void SimTick(int tickIndex)");

            Assert.That(tick, Does.Contain("StepWaterAlongSegment("),
                "SimTick must walk the water rule along the flight (Bullet.as:432-475).");
            Assert.That(tick, Does.Contain("waterSampledPx"),
                "the per-tick sub-step walk tracks how far it has already sampled.");
            Assert.That(tick, Does.Contain("waterLimitPx"), "the final walk stops at the tile contact or segment end.");

            int waterBeforeUnit = tick.IndexOf("StepWaterAlongSegment(", System.StringComparison.Ordinal);
            int resolveUnit     = tick.IndexOf("ResolveUnitImpact(", System.StringComparison.Ordinal);
            Assert.That(resolveUnit, Is.GreaterThan(waterBeforeUnit),
                "AS3 checks water BEFORE the unit test at the same point (Bullet.as:433-475 precedes the " +
                "unit loop): the water walk must run before a unit impact resolves.");

            int waterBeforeTile = tick.LastIndexOf("StepWaterAlongSegment(", System.StringComparison.Ordinal);
            int resolveTile     = tick.IndexOf("ResolveTileImpact(", System.StringComparison.Ordinal);
            Assert.That(resolveTile, Is.GreaterThan(waterBeforeTile),
                "AS3 checks water BEFORE the tile collision at the same point — water precedes ResolveTileImpact.");

            Assert.That(tick, Does.Contain("TryTileContact("),
                "the tile sweep stays and its distance feeds the water walk's clamp.");
        }

        [Test]
        public void Projectile_ApplyWaterSample_UsesThePureRuleAndHandlesItsEffects()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "private bool ApplyWaterSample(");

            Assert.That(body, Does.Contain(
                "ProjectilePhysicsMath.StepWater(_inWater, water > 0, _partEmit, _damageType)"),
                "the water edge/latch rule must come from the pure table, not be re-derived inline.");
            Assert.That(body, Does.Contain("EmitWaterSplash(samplePx, outcome.Splash)"),
                "ballistic entry/exit emits `kap` + sound(11) — Bullet.as:439-444 / :465-471.");
            Assert.That(body, Does.Contain("EmitWaterSteam(samplePx)"),
                "energy types emit `steam` — Bullet.as:452.");
            Assert.That(body, Does.Contain("_partEmit = false;"),
                "the splash/steam latch clears once — Bullet.as:445/453/471.");
            Assert.That(body, Does.Contain("_inWater = outcome.NextInWater;"),
                "the inWater latch is written after the sample — Bullet.as:457/474.");
            Assert.That(body, Does.Contain("Detonate(impactWorld);"),
                "popadalo(0) explodes an explosive round (explRadius > 0) — Bullet.as:331-333.");
            Assert.That(body, Does.Contain("EmitExplosionVisuals(impactWorld, previousInWater > 0);"),
                "explVis reads inWater BEFORE the entry latch is set — Bullet.as:455 vs :457.");
            Assert.That(body, Does.Contain("StartImpactAnimation();"),
                "non-explosive energy rounds (and every extinguished round) take the stop path — " +
                "popadalo(0) sets babah and caps liv at 4 (Bullet.as:385-389).");
        }

        [Test]
        public void Projectile_WaterSplash_EmitsKapWithOracleOverridesAndHitWaterSound()
        {
            string source = SourceLint.StripCommentsKeepStrings(
                File.ReadAllText(Path.Combine(
                    SourceLint.ProjectRoot(), "Assets", "_PFE", ProjectilePath)));

            Assert.That(source, Does.Contain("WaterSplashParticleId = \"kap\""),
                "the splash particle id is AS3's `kap` — Bullet.as:439/465.");
            Assert.That(source, Does.Contain("WaterSteamParticleId = \"steam\""),
                "the energy extinguish particle id is AS3's `steam` — Bullet.as:452.");

            string splash = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "private void EmitWaterSplash(");
            Assert.That(splash, Does.Contain("WaterSplashVelocityOverride(edge, _velocity)"),
                "`{dx: ±dx/vel*10, dy: ±dy/vel*10}` comes from the pure helper.");
            Assert.That(splash, Does.Contain("WaterSplashParticleCount(roll, _remainingDamage)"),
                "`kol: Math.floor(random*5 + damage/5)` uses the round's current damage.");
            Assert.That(splash, Does.Contain("PresentationRng()"),
                "the unseeded presentation stream, not UnityEngine.Random (RngSimLintTests).");
            Assert.That(splash, Does.Contain("EmitAt(WaterSplashParticleId,"),
                "emits through the room particle adapter (null-safe).");
            Assert.That(splash, Does.Contain(
                "PlayImpactSound(PFE.Systems.Audio.SurfaceMaterial.Water, worldPos, surfaceSound: true)"),
                "`this.sound(11)` → the hit_water surface entry (SurfaceMaterial.Water / material 7).");

            string steam = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "private void EmitWaterSteam(");
            Assert.That(steam, Does.Contain("EmitAt(WaterSteamParticleId, as3Local)"),
                "`Emitter.emit(\"steam\", loc, X, Y)` with no overrides — Bullet.as:452.");
        }

        [Test]
        public void Projectile_WaterAtPx_QueriesTheRoomTileWaterFlag()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "private int WaterAtPx(");

            Assert.That(body, Does.Contain("_physicsWorld.TryGetRoomTileQueryAt("),
                "`loc.getAbsTile(X, Y).water` resolves through the mirrored room query.");
            Assert.That(body, Does.Contain("query == null || query.Room == null"),
                "null-tolerant: a stub or torn-down room answers dry, never throws.");
            Assert.That(body, Does.Contain("worldPx - query.OriginPixel"),
                "world pixels must be made room-local before PixelToTile (the origin is not always 0).");
            Assert.That(body, Does.Contain("WorldCoordinates.PixelToTile(localPx)"),
                "the same world→room-local→tile conversion TryGridTileAt uses.");
            Assert.That(body, Does.Contain("query.Classify(coord) & TileQueryFlags.Water"),
                "Classify is the single seam that reads TileData.hasWater (UnifiedTileQueryService.cs:196).");
        }

        [Test]
        public void Projectile_InitializeAndReset_ClearTheWaterLatchAndPartEmit()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            string init = SourceLint.MethodBody(
                source, "public void Initialize(float damage, float speed, Vector2 direction,");
            Assert.That(init, Does.Contain("_inWater  = -1;"),
                "AS3 Bullet.as:51 declares inWater = -1; a fresh shot starts unsampled, not dry.");
            Assert.That(init, Does.Contain("_partEmit = true;"),
                "AS3 Bullet.as:55 declares partEmit = true — the splash/steam latch starts armed.");

            string reset = SourceLint.MethodBody(source, "public void ResetProjectile()");
            Assert.That(reset, Does.Contain("_inWater             = -1;"),
                "a pooled round must not inherit the previous shot's wet latch.");
            Assert.That(reset, Does.Contain("_partEmit            = true;"),
                "a pooled round must not inherit the previous shot's spent splash latch.");
        }

        [Test]
        public void Projectile_NewWaterFields_CarryAuthorityMarkers()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            Assert.That(HasMarkerAbove(source, "private int        _inWater = -1;", "[Authoritative]"),
                "_inWater is tick-mutated flight state that drives the extinguish decision — " +
                "it must carry [Authoritative].");
            Assert.That(HasMarkerAbove(source, "private bool       _partEmit = true;", "[LocalOnly]"),
                "_partEmit only gates splash/steam presentation — it must carry [LocalOnly].");
        }

        // ── Homing wiring / lints (SmartBullet.as:14-55, Weapon.as:1465-1468) ──────────────────

        [Test]
        public void Projectile_Initialize_WithholdsSpawnThrustForHoming_AndStoresHomingState()
        {
            string init = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void Initialize(float damage, float speed, Vector2 direction,");

            Assert.That(init, Does.Contain("_homingAccel  = navod > 0f ? accel : 0f;"),
                "SmartBullet.as:41-44 applies `accel` along the steered velocity; keep it separately.");
            Assert.That(init, Does.Contain("_homingSpeed  = navod > 0f ? speed : 0f;"),
                "AS3 `b.vel` (Bullet.as:25) is SmartBullet's scalar speed, seeded from the spawn speed.");
            Assert.That(init, Does.Contain("float spawnThrustPxPerFrame2 = navod > 0f ? 0f : accel;"),
                "Weapon.as:1536-1537's spawn-direction thrust must NOT enter ddx/ddy for a homing round — " +
                "it drifted a turned round sideways; gravity/flame stay because they are truly fixed-direction.");
            Assert.That(init, Does.Contain("ProjectilePhysicsMath.BulletAcceleration("),
                "non-homing acceleration still goes through the pure AS3 accumulation rule.");
            Assert.That(init, Does.Contain("dir, gravityScale, spawnThrustPxPerFrame2, flame)"),
                "gravity/flame lift remain in ddx/ddy while the accel argument becomes spawnThrustPxPerFrame2.");
        }

        [Test]
        public void Projectile_ApplyHoming_UsesPureSmartBulletStep_BodyCentre_AndNonAllocQuery()
        {
            string homing = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "private void ApplyHoming(float dt, Vector2 selfPosition)");

            Assert.That(homing, Does.Contain("Physics2D.OverlapCircle("),
                "use the fixed-buffer OverlapCircle overload, not a per-tick allocating query.");
            Assert.That(homing, Does.Contain("_homingBuffer"),
                "results go into the reusable [LocalOnly] buffer.");
            Assert.That(homing, Does.Not.Contain("OverlapCircleAll"),
                "OverlapCircleAll allocates a Collider2D[] every tick.");
            Assert.That(homing, Does.Contain("hit.bounds.center"),
                "SmartBullet.as:36-37 aims at cel.X, (cel.Y1 + cel.Y2) / 2 — the body centre, not feet.");
            Assert.That(homing, Does.Not.Contain("hit.transform.position"),
                "the old transform.position aim point was the unit's feet in this port.");
            Assert.That(homing, Does.Contain("dmg.IsAlive"),
                "a corpse is shootable but must never be tracked (CorpseDamageWiringLintTests).");
            Assert.That(homing, Does.Contain("FactionRule.CanHitDirectly(OwnerFaction, candidate.Faction)"),
                "never steer toward a unit this round cannot hit — own faction is excluded.");
            Assert.That(homing, Does.Contain("ProjectilePhysicsMath.SmartBulletStep("),
                "the steering + velocity-aligned accel + maxVel cap must come from the pure, tested rule.");
            Assert.That(homing, Does.Contain("_homingSpeed"),
                "the scalar AS3 `vel` is read/written across frames, not re-derived from |velocity|.");
            Assert.That(homing, Does.Contain("_homingAccel"),
                "AS3 accel (raw px/frame²) is handed to the pure step.");
            Assert.That(homing, Does.Contain("_navod"),
                "AS3 manevr is the navod value passed to setCel (Weapon.as:1468).");
            Assert.That(homing, Does.Contain("_hasDetonated"),
                "SmartBullet.as:34 gates steering on `!babah`.");
        }

        [Test]
        public void Projectile_SimTick_HomingRunsBeforeFixedAcceleration()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void SimTick(int tickIndex)");

            int homingGate = tick.IndexOf("if (_navod > 0f)", System.StringComparison.Ordinal);
            int homingCall = tick.IndexOf("ApplyHoming(dt, _simPosition);", System.StringComparison.Ordinal);
            int accelX     = tick.IndexOf("_velocity.x += _ddx * dt;", System.StringComparison.Ordinal);
            int accelY     = tick.IndexOf("_velocity.y += _ddy * dt;", System.StringComparison.Ordinal);

            Assert.That(homingGate, Is.GreaterThanOrEqualTo(0));
            Assert.That(homingCall, Is.GreaterThan(homingGate));
            Assert.That(accelX, Is.GreaterThan(homingCall),
                "AS3 SmartBullet.step() steers BEFORE super.step() adds ddy/ddx (Bullet.as:176-177): " +
                "a homing round with authored gravity/flame lifts only after it steers.");
            Assert.That(accelY, Is.GreaterThan(accelX));
        }

        [Test]
        public void Projectile_ResetProjectile_ClearsHomingState()
        {
            string reset = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void ResetProjectile()");

            Assert.That(reset, Does.Contain("_homingAccel  = 0f;"),
                "a pooled round must not inherit the previous shot's SmartBullet thrust.");
            Assert.That(reset, Does.Contain("_homingSpeed  = 0f;"),
                "a pooled round must not inherit the previous shot's scalar speed.");
        }

        [Test]
        public void Projectile_HomingFields_CarryAuthorityMarkers()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            Assert.That(HasMarkerAbove(source, "private float   _homingAccel;", "[Authoritative]"),
                "_homingAccel is tick-consumed shot state — it must carry [Authoritative].");
            Assert.That(HasMarkerAbove(source, "private float   _homingSpeed;", "[Authoritative]"),
                "_homingSpeed is SmartBullet's tick-mutated scalar speed — it must carry [Authoritative].");
            Assert.That(HasMarkerAbove(source, "private readonly List<Collider2D> _homingBuffer = new List<Collider2D>(32);", "[LocalOnly]"),
                "_homingBuffer is per-call broadphase scratch — it must carry [LocalOnly].");
        }

        [Test]
        public void ProjectileFactory_PassesBothHomingAccelAndNavod()
        {
            string create = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileFactoryPath), "public Projectile Create(WeaponDefinition weapon");

            Assert.That(create, Does.Contain("accel:    weapon.bulletAccel"),
                "phis.@accel reaches Initialize; Projectile stores it as _homingAccel for navod > 0.");
            Assert.That(create, Does.Contain("navod:    weapon.bulletNavod"),
                "phis.@navod reaches Initialize as SmartBullet's manevr (Weapon.as:1465-1468).");
        }

        [Test]
        public void HomingWeapons_AreExactlyTtweap5AndTtweap6_WithOracleValues()
        {
            // AllData.as:2019-2025 — ttweap5 `<phis speed='15' accel='0.65' deviation='1' navod='5' drot='10'/>`.
            // AllData.as:2026-2032 — ttweap6 `<phis speed='50' accel='0.2' deviation='8' navod='4' drot='1'/>`.
            string weaponsDir = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Weapons");
            Assert.IsTrue(Directory.Exists(weaponsDir), "weapons resource directory missing: " + weaponsDir);

            var carrying = new System.Collections.Generic.List<string>();
            foreach (string file in Directory.GetFiles(weaponsDir, "*.asset", SearchOption.TopDirectoryOnly))
            {
                string text = File.ReadAllText(file);
                if (!text.Contains("bulletNavod: 0")) carrying.Add(Path.GetFileName(file));
            }
            carrying.Sort(System.StringComparer.Ordinal);
            CollectionAssert.AreEqual(new[] { "ttweap5.asset", "ttweap6.asset" }, carrying,
                "AS3 AllData.as:2021/2028 are the only `navod` weapon rows; a new navod weapon must be deliberate.");

            string tt5 = File.ReadAllText(Path.Combine(weaponsDir, "ttweap5.asset"));
            Assert.That(tt5, Does.Contain("bulletNavod: 5"), "ttweap5 manevr = navod 5 px/frame.");
            Assert.That(tt5, Does.Contain("bulletAccel: 0.65"), "ttweap5 accel = 0.65 px/frame².");
            Assert.That(tt5, Does.Contain("bulletGravity: 0"), "no gravity term for either homing weapon.");
            Assert.That(tt5, Does.Contain("bulletFlame: 0"), "no flame lift for either homing weapon.");

            string tt6 = File.ReadAllText(Path.Combine(weaponsDir, "ttweap6.asset"));
            Assert.That(tt6, Does.Contain("bulletNavod: 4"), "ttweap6 manevr = navod 4 px/frame.");
            Assert.That(tt6, Does.Contain("bulletAccel: 0.2"), "ttweap6 accel = 0.2 px/frame².");
        }

        // ── In-wall spawn latch & initial-overlap classification ──────────────────────────────

        [Test]
        public void ShouldArmInWall_IsTrueOnlyWhenFromWallAndSpawnCellIsSolid()
        {
            Assert.IsTrue(ProjectilePhysicsMath.ShouldArmInWall(fromWall: true, spawnCellSolid: true),
                "Weapon.as:1479-1491 arms Bullet.inWall only when `fromWall` is set and the spawn " +
                "cell's phis is truthy.");
            Assert.IsFalse(ProjectilePhysicsMath.ShouldArmInWall(fromWall: true, spawnCellSolid: false),
                "A fromWall shot spawned in air must not arm inWall — otherwise its first real wall " +
                "would be ignored.");
            Assert.IsFalse(ProjectilePhysicsMath.ShouldArmInWall(fromWall: false, spawnCellSolid: true),
                "An ordinary shot spawned in a wall resolves that wall normally; inWall is " +
                "fromWall-only (Weapon.as:1479).");
            Assert.IsFalse(ProjectilePhysicsMath.ShouldArmInWall(fromWall: false, spawnCellSolid: false));
        }

        [Test]
        public void StepInWallTileGate_SuppressesHitsInsideTheSpawnWall_AndClearsOnEnteringAir()
        {
            // AS3 Weapon.as:1483-1485: `if(loc.getAbsTile(bulX,bulY).phis) b.inWall = true`.
            bool inWall = ProjectilePhysicsMath.ShouldArmInWall(fromWall: true, spawnCellSolid: true);
            Assert.IsTrue(inWall, "Precondition: the spawn latch is armed inside a solid cell.");

            // Bullet.as:476-492 — the tile condition holds, but `if(!this.inWall)` is false: no hit.
            Assert.IsFalse(ProjectilePhysicsMath.StepInWallTileGate(ref inWall, cellIsSolid: true),
                "While inWall is true, a solid cell must suppress the tile hit (Bullet.as:478).");
            Assert.IsTrue(inWall, "The latch stays armed while the round remains inside the spawn wall.");

            // A second solid tick still suppresses.
            Assert.IsFalse(ProjectilePhysicsMath.StepInWallTileGate(ref inWall, cellIsSolid: true));
            Assert.IsTrue(inWall);

            // Bullet.as:494-496 — the tile condition fails in air, so the else branch clears inWall.
            Assert.IsFalse(ProjectilePhysicsMath.StepInWallTileGate(ref inWall, cellIsSolid: false),
                "An air cell reports no hit; it clears inWall (Bullet.as:496).");
            Assert.IsFalse(inWall, "After exiting the spawn wall the latch is cleared.");

            // Bullet.as:478 — the next wall now satisfies `!this.inWall` and reports the hit.
            Assert.IsTrue(ProjectilePhysicsMath.StepInWallTileGate(ref inWall, cellIsSolid: true),
                "Once in open air, the next wall must report a normal tile hit.");
            Assert.IsFalse(inWall, "The hit does not re-arm the latch.");

            // Control: an ordinary round (never armed) hits its first solid cell immediately.
            bool ordinary = false;
            Assert.IsTrue(ProjectilePhysicsMath.StepInWallTileGate(ref ordinary, cellIsSolid: true));
            Assert.IsFalse(ordinary);
            Assert.IsFalse(ProjectilePhysicsMath.StepInWallTileGate(ref ordinary, cellIsSolid: false),
                "Air never reports a hit for an ordinary round.");
        }

        [Test]
        public void StepInWallTileGate_FromWallSpawnedInAir_NeverArms_SoFirstSolidHits()
        {
            bool inWall = ProjectilePhysicsMath.ShouldArmInWall(fromWall: true, spawnCellSolid: false);
            Assert.IsFalse(inWall, "Precondition: a fromWall shot in an air spawn cell does not arm inWall.");

            Assert.IsTrue(ProjectilePhysicsMath.StepInWallTileGate(ref inWall, cellIsSolid: true),
                "A fromWall weapon not spawned inside a wall must still hit the first wall it enters.");
        }

        [Test]
        public void InitialOverlap_CentreInAir_NoForwardSolid_IsRearTailOnly_AndMustBeIgnored()
        {
            // Firing away from a wall behind the shooter: only the 46.5 px rear cap overlaps that
            // wall while the centre is in air and nothing solid lies along the forward half. AS3's
            // point bullet at fromPx is moving away and must not detonate at the muzzle.
            Assert.AreEqual(ProjectilePhysicsMath.InitialOverlapOutcome.Ignore,
                ProjectilePhysicsMath.ClassifyInitialOverlap(centreIsSolid: false, forwardHalfHasSolid: false));
        }

        [Test]
        public void InitialOverlap_CentreInAir_ForwardSolid_ResolvesTheForwardWall()
        {
            // Leading tip of the 93 px capsule reached a wall ahead while fromPx is in air. The hit
            // must resolve to that wall, never the air cell at the centre.
            Assert.AreEqual(ProjectilePhysicsMath.InitialOverlapOutcome.HitForward,
                ProjectilePhysicsMath.ClassifyInitialOverlap(centreIsSolid: false, forwardHalfHasSolid: true));
        }

        [Test]
        public void InitialOverlap_CentreInSolid_ResolvesTheCentreTile()
        {
            Assert.AreEqual(ProjectilePhysicsMath.InitialOverlapOutcome.HitCentre,
                ProjectilePhysicsMath.ClassifyInitialOverlap(centreIsSolid: true, forwardHalfHasSolid: false));
            Assert.AreEqual(ProjectilePhysicsMath.InitialOverlapOutcome.HitCentre,
                ProjectilePhysicsMath.ClassifyInitialOverlap(centreIsSolid: true, forwardHalfHasSolid: true),
                "A solid centre always wins over the forward probe — the spawn tile is the first contact.");
        }

        [Test]
        public void InitialOverlap_ProbeStep_SamplesTheForwardHalfFinelyEnough()
        {
            // The capsule's forward half is 46.5 px (93/2); a probe step coarser than a tile could
            // step over a wall cell entirely. 2 px gives >20 samples across that reach.
            Assert.That(ProjectilePhysicsMath.InitialOverlapProbeStepPx, Is.GreaterThan(0f));
            Assert.That(ProjectilePhysicsMath.InitialOverlapProbeStepPx, Is.LessThan(10f),
                "the forward probe must not skip a 40 px tile cell.");
        }

        // ── fromWall / inWall wiring lints (Weapon.as:1479-1491, Bullet.as:478-496) ──────────

        private const string WeaponRuntimeStatePath    = "Sim/Weapons/WeaponRuntimeState.cs";
        private const string MagicControllerPath       = "Sim/Weapons/Controllers/MagicWeaponController.cs";
        private const string ProjectileFactoryContract = "Systems/Combat/IProjectileFactory.cs";
        private const string EnemyWeaponMountPath      = "Systems/Weapons/EnemyWeaponMount.cs";
        private const string AlicornControllerPath     = "Entities/Enemies/Archetypes/Alicorn/AlicornController.cs";

        [Test]
        public void Projectile_Initialize_AcceptsFromWall_AndArmsInWallAtSpawn()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);
            Assert.That(source, Does.Contain("bool  fromWall     = false"),
                "Initialize must accept an optional fromWall flag (Weapon.as:1479-1491), default " +
                "false so every existing caller stays source-compatible.");

            string init = SourceLint.MethodBody(
                source, "public void Initialize(float damage, float speed, Vector2 direction,");
            Assert.That(init, Does.Contain("ProjectilePhysicsMath.ShouldArmInWall("),
                "the spawn latch must come from the pure Weapon.as:1479-1491 rule.");
            Assert.That(init, Does.Contain("ProjectileOcclusionRule.BlocksProjectile(spawnTile)"),
                "the spawn cell test is the projectile occluder predicate, matching the chain mirror.");
            Assert.That(init, Does.Contain("_inWall        = false;"),
                "Initialize clears the latch before the pure rule may arm it.");
        }

        [Test]
        public void Projectile_ResetProjectile_ClearsInWall()
        {
            string reset = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void ResetProjectile()");
            Assert.That(reset, Does.Contain("_inWall              = false;"),
                "a pooled round must not inherit the previous shot's in-wall latch.");

            string source = SourceLint.ReadStripped(ProjectilePath);
            Assert.That(HasMarkerAbove(source, "private bool _inWall;", "[Authoritative]"),
                "_inWall is tick-mutated flight state that suppresses tile hits — it must carry " +
                "[Authoritative].");
        }

        [Test]
        public void Projectile_TryTileContact_UsesTheInWallGate_AndInitialOverlapClassifier()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath),
                "private bool TryTileContact(Vector2 fromPx, Vector2 deltaPx, out Vector2 contactPx)");

            Assert.That(body, Does.Contain("ProjectilePhysicsMath.StepInWallTileGate(ref _inWall, centreSolid)"),
                "the inWall state machine must come from the pure Bullet.as:478-496 gate.");
            Assert.That(body, Does.Contain("ProjectilePhysicsMath.ClassifyInitialOverlap(centreSolid, forwardSolid)"),
                "an initial overlap must be classified by the pure rear-cap/forward-wall rule.");
            Assert.That(body, Does.Contain("ProjectilePhysicsMath.InitialOverlapOutcome.Ignore"),
                "a rear-cap-only overlap must not stop the shot.");
            Assert.That(body, Does.Contain("TryFindSolidTileAlongForwardHalf("),
                "a leading-tip overlap in air must resolve to the forward solid tile.");
        }

        [Test]
        public void Projectile_TryGridTileAt_ForwardProbesAir_AndGridImpactNeverDamagesAir()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            string grid = SourceLint.MethodBody(
                source,
                "private bool TryGridTileAt(Vector2 contactPx, out TileData tile, out RoomInstance room)");
            Assert.That(grid, Does.Contain("TryFindSolidTileAlongForwardHalf("),
                "an initial overlap whose centre is in Air must probe the forward half for the real wall.");
            Assert.That(grid, Does.Contain("!ProjectileOcclusionRule.BlocksProjectile(tile)"),
                "the forward probe only runs when the centre cell is not a projectile occluder.");

            string gridImpact = SourceLint.MethodBody(
                source,
                "private void HandleGridTileImpact(TileData tile, RoomInstance room, Vector3 impactWorld)");
            Assert.That(gridImpact, Does.Contain("!ProjectileOcclusionRule.BlocksProjectile(tile)"),
                "HandleGridTileImpact must never damage an Air/Platform/Stair cell.");

            string resolve = SourceLint.MethodBody(source, "private void ResolveTileImpact(Vector2 contactPx)");
            Assert.That(resolve, Does.Contain("!ProjectileOcclusionRule.BlocksProjectile(tile)"),
                "ResolveTileImpact must reject non-blocking cells before damage.");
        }

        [Test]
        public void FromWall_IsPlumbedFromTheAlicornWeaponToTheProjectile()
        {
            string state = SourceLint.ReadStripped(WeaponRuntimeStatePath);
            Assert.That(state, Does.Contain("public bool FromWall;"),
                "WeaponRuntimeState must carry the per-instance AS3 Weapon.fromWall flag.");

            string plan = SourceLint.ReadStripped(ShotPlanPath);
            Assert.That(plan, Does.Contain("public readonly bool FromWall;"));
            Assert.That(plan, Does.Contain("bool fromWall         = false"),
                "the plan constructor takes fromWall optionally so existing callers stay unchanged.");
            Assert.That(plan, Does.Contain("FromWall       = fromWall;"));

            string shoot = SourceLint.MethodBody(
                SourceLint.ReadStripped(RangedControllerPath), "private void Shoot()");
            Assert.That(shoot, Does.Contain("fromWall:       State.FromWall"),
                "the ranged shot plan must carry the weapon's fromWall flag.");

            string magicShoot = SourceLint.MethodBody(
                SourceLint.ReadStripped(MagicControllerPath), "private void Shoot()");
            Assert.That(magicShoot, Does.Contain("fromWall:      State.FromWall"),
                "WMagic inherits Weapon.shoot, so its plan carries fromWall too.");

            string spawn = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileSpawnerPath), "private void SpawnProjectile(ShotPlan plan)");
            Assert.That(spawn, Does.Contain("fromWall: plan.FromWall"),
                "the spawner must hand the plan's fromWall flag to the factory.");

            string factorySource = SourceLint.ReadStripped(ProjectileFactoryPath);
            Assert.That(factorySource, Does.Contain("bool fromWall = false"));
            string create = SourceLint.MethodBody(factorySource, "public Projectile Create(WeaponDefinition weapon");
            Assert.That(create, Does.Contain("fromWall:       fromWall"),
                "ProjectileFactory passes fromWall into Initialize (Weapon.as:1479-1491).");

            string contract = SourceLint.ReadStripped(ProjectileFactoryContract);
            Assert.That(contract, Does.Contain("bool fromWall = false"));

            string mount = SourceLint.ReadStripped(EnemyWeaponMountPath);
            Assert.That(mount, Does.Contain("public void MarkFromWall()"),
                "EnemyWeaponMount mirrors MarkAutomaticTrigger with MarkFromWall for the alicorn's alilight.");
            Assert.That(mount, Does.Contain("_controller.State.FromWall = true;"));

            string alicorn = SourceLint.StripCommentsKeepStrings(
                File.ReadAllText(Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", AlicornControllerPath)));
            string equip = SourceLint.MethodBody(alicorn, "private void EquipAlicornWeapons()");
            Assert.That(equip, Does.Contain("EquipWeapon(\"alilight\")?.MarkFromWall();"),
                "AS3 UnitAlicorn.as:150 sets currentWeapon.fromWall = true on alilight.");
        }

        // ── Flame rounds: brake radius, lifetime, lift & deceleration ─────────────────────────
        //
        // Weapon.as:1540-1560 rolls a flame round's brake radius and lift at spawn and derives
        // `liv = brakeR / 7`; Bullet.as:182-188 then decelerates it 10 % per 30 Hz frame once it has
        // flown past `brakeR`. Every quantity is a pure function of the roll so it can be pinned here
        // without a GameObject, and the spawn site passes a real deterministic draw.

        [Test]
        public void FlameBrakeRadius_MatchesTheOracleRanges_PerFlameType()
        {
            // `if(this.flame > 0)` sets a brake radius only for flame 1 / 2 (Weapon.as:1540-1555);
            // every other flame value leaves brakeR at 0, which Bullet.as:182 treats as "no brake".
            Assert.AreEqual(0f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(0, 0.5f), Tolerance,
                "flame == 0 has no brake radius — Boolean(brakeR) stays false.");

            // Weapon.as:1546 — `b.brakeR = 180 + Math.random() * 40`.
            Assert.AreEqual(180f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(1, 0f), Tolerance);
            Assert.AreEqual(200f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(1, 0.5f), Tolerance);
            Assert.AreEqual(220f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(1, 1f), Tolerance);

            // Weapon.as:1552 — `b.brakeR = 100 + Math.random() * 40`.
            Assert.AreEqual(100f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(2, 0f), Tolerance);
            Assert.AreEqual(120f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(2, 0.5f), Tolerance);
            Assert.AreEqual(140f, ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(2, 1f), Tolerance);

            // Control: the two ranges must stay distinct — flame 1 is never the weak value.
            Assert.That(ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(1, 0f),
                Is.Not.EqualTo(ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(2, 0f)).Within(Tolerance),
                "flame 1 and flame 2 roll different brake ranges.");
        }

        [Test]
        public void FlameLifetime_IsBrakeRadiusOverSevenFrames()
        {
            Assert.AreEqual(0f, ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(0f), Tolerance,
                "no brake radius means no flame life to derive.");

            // Weapon.as:1547/1553 — `b.liv = this.b.brakeR / 7`, a 30 Hz frame count. 210 / 7 = 30
            // frames = 1.0 s at the canonical rate.
            Assert.AreEqual(1f, ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(210f), Tolerance,
                "210 / 7 frames ÷ 30 Hz = 1.0 s.");
            Assert.AreEqual(180f / 7f / 30f,
                ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(180f), 1e-5f);
            Assert.AreEqual(140f / 7f / 30f,
                ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(140f), 1e-5f);

            // The old fixed 0.7 s constant did not come from brakeR / 7 — pin against it so the
            // approximation cannot quietly return.
            Assert.That(ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(210f),
                Is.Not.EqualTo(0.7f).Within(1e-3f),
                "lifetime is brakeR / 7 frames ÷ 30, not a hand-picked 0.7 s.");
        }

        [Test]
        public void FlameLift_RangeMatchesTheOracle_AndKeepsTheMinimumSeparate()
        {
            Assert.AreEqual(0f, ProjectilePhysicsMath.ResolveFlameLiftAcceleration(0, 0.5f), Tolerance,
                "only flame 1 / 2 add lift.");

            // Weapon.as:1545 — `b.ddy += -0.8 - Math.random() * 0.2`, upward → 0.8..1.0 px/frame².
            Assert.AreEqual(7.2f, ProjectilePhysicsMath.ResolveFlameLiftAcceleration(1, 0f), Tolerance,
                "0.8 px/frame² × 9 = 7.2 units/s² — the same minimum BulletAcceleration uses.");
            Assert.AreEqual(9f, ProjectilePhysicsMath.ResolveFlameLiftAcceleration(1, 1f), Tolerance,
                "1.0 px/frame² × 9 = 9.0 units/s² — the top of the rolled range.");
            Assert.AreEqual(7.2f + 0.2f * 0.5f * ProjectilePhysicsMath.AccelerationScale,
                ProjectilePhysicsMath.ResolveFlameLiftAcceleration(1, 0.5f), Tolerance);

            // Weapon.as:1551 — `b.ddy += -0.2 - Math.random() * 0.2`, upward → 0.2..0.4 px/frame².
            Assert.AreEqual(1.8f, ProjectilePhysicsMath.ResolveFlameLiftAcceleration(2, 0f), Tolerance);
            Assert.AreEqual(3.6f, ProjectilePhysicsMath.ResolveFlameLiftAcceleration(2, 1f), Tolerance);

            // The velocity-idiom trap: 0.8 × SimClock.FramesPerSecond = 24 would be 3.33× too strong.
            Assert.That(ProjectilePhysicsMath.ResolveFlameLiftAcceleration(1, 0f),
                Is.Not.EqualTo(24f).Within(Tolerance),
                "flame lift is an acceleration — it scales by fps²/PPU (×9), not fps (×30).");
        }

        [Test]
        public void ApplyFlameBrake_DoesNothingBeforeTheRadius_ThenScalesPointNinePerFrame()
        {
            var v = new Vector2(10f, 4f);

            Assert.AreEqual(v,
                ProjectilePhysicsMath.ApplyFlameBrake(v, 100f, 180f, Dt30Hz),
                "dist < brakeR: the brake has not engaged — Bullet.as:182.");

            // The gate is strict (`dist > brakeR`), so landing exactly on the radius is not braked.
            Assert.AreEqual(v,
                ProjectilePhysicsMath.ApplyFlameBrake(v, 180f, 180f, Dt30Hz),
                "dist == brakeR is NOT > brakeR — Bullet.as:182 is strict.");

            // One 30 Hz frame past the radius: dx *= 0.9 (and dy with it), exactly.
            Vector2 braked = ProjectilePhysicsMath.ApplyFlameBrake(new Vector2(10f, 0f), 181f, 180f, Dt30Hz);
            Assert.AreEqual(9f, braked.x, Tolerance,
                "one 30 Hz frame: 10 × 0.9 = 9 — Bullet.as:185-187.");
            Assert.AreEqual(0f, braked.y, Tolerance);

            // A zero radius is every non-flame round: the brake must be a no-op however far it flew.
            Assert.AreEqual(v,
                ProjectilePhysicsMath.ApplyFlameBrake(v, 9999f, 0f, Dt30Hz),
                "brakeR == 0 disables the brake — Boolean(brakeR) is false.");

            Assert.AreEqual(v,
                ProjectilePhysicsMath.ApplyFlameBrake(v, 9999f, 180f, 0f),
                "a zero dt must not scale velocity by a fractional exponent.");
        }

        [Test]
        public void ApplyFlameBrake_IsRateInvariant_AtSixtyHzAndNinetyHz()
        {
            // AS3 applies ×0.9 once per 30 Hz frame. At 60 Hz the rule must compound two half-frame
            // steps to the SAME 0.9, not decelerate twice as fast per second.
            Vector2 at30 = ProjectilePhysicsMath.ApplyFlameBrake(new Vector2(10f, 0f), 200f, 180f, Dt30Hz);

            Vector2 half = ProjectilePhysicsMath.ApplyFlameBrake(
                new Vector2(10f, 0f), 200f, 180f, Dt30Hz * 0.5f);
            Vector2 at60 = ProjectilePhysicsMath.ApplyFlameBrake(half, 200f, 180f, Dt30Hz * 0.5f);

            Assert.That(half.x, Is.GreaterThan(at30.x),
                "half a frame brakes less than a whole frame (0.9^0.5 ≈ 0.949).");
            Assert.AreEqual(at30.x, at60.x, 1e-4f,
                "two 60 Hz ticks compound to the one 30 Hz ×0.9 — rate-invariant deceleration.");

            // Three 90 Hz ticks (1/3 of a 30 Hz frame each) also land on 0.9.
            float third = Dt30Hz / 3f;
            Vector2 v = new Vector2(10f, 0f);
            for (int i = 0; i < 3; i++)
                v = ProjectilePhysicsMath.ApplyFlameBrake(v, 200f, 180f, third);
            Assert.AreEqual(at30.x, v.x, 1e-4f,
                "three 90 Hz ticks of ×0.9^(1/3) compound to the oracle's single-frame ×0.9.");
        }

        [Test]
        public void Projectile_Initialize_RollsFlameBrakeRadiusLifetimeAndLift_FromCombatStream()
        {
            string init = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath),
                "public void Initialize(float damage, float speed, Vector2 direction,");

            Assert.That(init, Does.Contain("ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(flame, brakeRoll)"),
                "the brake radius must be rolled through the pure Weapon.as:1546/1552 rule.");
            Assert.That(init, Does.Contain("ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(_brakeRadiusPx)"),
                "`liv = brakeR / 7` derives from the radius just rolled — Weapon.as:1547/1553.");
            Assert.That(init, Does.Contain("ProjectilePhysicsMath.ResolveFlameLiftAcceleration(flame, liftRoll)"),
                "the random lift is the rolled Weapon.as:1545/1551 term.");
            Assert.That(init, Does.Contain("_ddy += rolledLift - minimumLift;"),
                "BulletAcceleration already added the deterministic minimum, so only the jitter is added.");

            Assert.That(init, Does.Contain("FuseRng().NextFloat()"),
                "flame rolls must come from the deterministic combat stream, never UnityEngine.Random.");
            Assert.That(init, Does.Not.Contain("UnityEngine.Random"),
                "RngSimLintTests keeps Projectile.cs free of live RNG calls.");
            Assert.That(init, Does.Not.Contain("FlameLifetime1"),
                "the old fixed lifetime constant is gone; lifetime now derives from the rolled brakeR.");

            int radius = init.IndexOf("ResolveFlameBrakeRadiusPx(flame, brakeRoll)", System.StringComparison.Ordinal);
            int life   = init.IndexOf("ResolveFlameLifetimeSeconds(_brakeRadiusPx)", System.StringComparison.Ordinal);
            Assert.That(life, Is.GreaterThan(radius),
                "the lifetime is derived from the radius that was just rolled, not the other way round.");
        }

        [Test]
        public void Projectile_SimTick_AppliesFlameBrake_AfterAcceleration_BeforeAdvancing()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void SimTick(int tickIndex)");

            Assert.That(tick, Does.Contain("ProjectilePhysicsMath.ApplyFlameBrake("),
                "the brake must come from the pure Bullet.as:182-188 rule.");
            Assert.That(tick, Does.Contain("_traveledDistancePixels, _brakeRadiusPx, dt"),
                "the rule is fed the port's Bullet.dist and the shot's rolled brake radius.");

            int accel = tick.IndexOf("_velocity.y += _ddy * dt;", System.StringComparison.Ordinal);
            int brake = tick.IndexOf("ProjectilePhysicsMath.ApplyFlameBrake(", System.StringComparison.Ordinal);
            int delta = tick.IndexOf("Vector2 deltaUnits = _velocity * dt;", System.StringComparison.Ordinal);

            Assert.That(brake, Is.GreaterThan(accel),
                "Bullet.as:176 adds ddy before the brake at :182.");
            Assert.That(delta, Is.GreaterThan(brake),
                "Bullet.as:182 brakes BEFORE run() advances the position — the scaled velocity is what moves the round.");
        }

        [Test]
        public void Projectile_ResetProjectile_ClearsFlameBrakeRadius()
        {
            string reset = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath), "public void ResetProjectile()");

            Assert.That(reset, Does.Contain("_brakeRadiusPx       = 0f;"),
                "a pooled round must not inherit the previous shot's flame brake radius.");
        }

        [Test]
        public void Projectile_BrakeRadiusField_CarriesAuthorityMarker()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            Assert.That(HasMarkerAbove(source, "private float   _brakeRadiusPx;", "[Authoritative]"),
                "_brakeRadiusPx is tick-consumed flight state that drives the deceleration gate — " +
                "it must carry [Authoritative].");
        }

        // ── BUL-08: Blast broadphase margin & fired-projectile explKol pulse trains ─────────

        private const string ThrownObjectPath = "Entities/Weapons/ThrownObject.cs";

        [Test]
        public void BlastBroadphaseRadius_WidensBlastOnlyByMargin_AndLeavesGasExact()
        {
            Assert.AreEqual(2f, ProjectilePhysicsMath.BlastOverlapMarginUnits, Tolerance,
                "margin must cover the maximum UnitDefinition.width (2.0; widest shipped unit destr1 is 1.6).");

            Assert.AreEqual(3.5f, ProjectilePhysicsMath.BlastBroadphaseRadius(1.5f, isBlastShape: true), Tolerance,
                "AS3 explBlast checks centre distance <= explRadius + scX (Bullet.as:813), so the broadphase widens by BlastOverlapMarginUnits.");
            Assert.AreEqual(1.5f, ProjectilePhysicsMath.BlastBroadphaseRadius(1.5f, isBlastShape: false), Tolerance,
                "AS3 explGas checks bare explRadius without target width (Bullet.as:768), so gas broadphase does not widen.");
        }

        [Test]
        public void FourMonsterProjectileWeapons_CarryExplKolTwelveInAuthoredAssets()
        {
            string weaponsDir = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Weapons");
            foreach (string weaponId in new[] { "zombivenom", "zombiacid", "zombipink", "robogas" })
            {
                string assetPath = Path.Combine(weaponsDir, weaponId + ".asset");
                Assert.That(File.Exists(assetPath), Is.True, $"expected authored weapon asset {assetPath}");
                string yaml = File.ReadAllText(assetPath);
                Assert.That(yaml, Does.Contain("explKol: 12"),
                    $"{weaponId} is one of the four fired projectile weapons carrying AS3 explkol='12'.");
            }
        }

        [Test]
        public void ProjectileFactory_Create_ForwardsWeaponExplKol()
        {
            string create = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileFactoryPath),
                "public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,");

            Assert.That(create, Does.Contain("explKol:        weapon.explKol"),
                "ProjectileFactory must pass WeaponDefinition.explKol into Projectile.Initialize.");
        }

        [Test]
        public void Projectile_PulseTrainLifecycle_WiresSimTickDetonateImpactVisualsAndReset()
        {
            string source  = SourceLint.ReadStripped(ProjectilePath);
            string simTick = SourceLint.MethodBody(source, "public void SimTick(int tickIndex)");
            string pulses  = SourceLint.MethodBody(source, "private void TickExplosionPulses()");
            string detonate = SourceLint.MethodBody(source, "private void Detonate(Vector3 centre)");
            string runPulse = SourceLint.MethodBody(source, "private void RunExplosionPulse(Vector3 centre, int pulseIndex)");
            string startImpact = SourceLint.MethodBody(source, "private void StartImpactAnimation()");
            string updateAnim  = SourceLint.MethodBody(source, "private void UpdateVisualAnimation()");
            string reset       = SourceLint.MethodBody(source, "public void ResetProjectile()");

            // SimTick ticks pulse trains BEFORE the `_isImpacting` early return.
            int pulseBranch   = simTick.IndexOf("if (_pulseActive)", System.StringComparison.Ordinal);
            int impactGuard   = simTick.IndexOf("if (_isImpacting) return;", System.StringComparison.Ordinal);
            Assert.That(pulseBranch, Is.GreaterThanOrEqualTo(0));
            Assert.That(impactGuard, Is.GreaterThan(pulseBranch),
                "SimTick must advance TickExplosionPulses before checking _isImpacting, because StartImpactAnimation sets _isImpacting while the train runs.");
            Assert.That(simTick, Does.Contain("TickExplosionPulses();"));
            Assert.That(simTick, Does.Contain("if (_pulseActive) StartImpactAnimation();"),
                "lifetime-expiry detonation with explKol > 1 must freeze and host the train instead of returning to pool immediately.");

            // TickExplosionPulses runs on canonical 30 Hz frames and fires remaining pulses cleanly.
            Assert.That(pulses, Does.Contain("ThrownObjectPhysics.ConsumeCanonicalFrames(ref _pulseFrameAccumulator, simDt)"),
                "pulse train countdown must run at AS3's canonical 30 Hz cadence regardless of SimClock tick rate.");
            Assert.That(pulses, Does.Contain("ExplosionPulseRules.IsPulseTick(_pulseTicksRemaining)"));
            Assert.That(pulses, Does.Contain("RunExplosionPulse(_pulseCentre, pulseIndex);"));
            Assert.That(pulses, Does.Contain("isInitialPulse: ExplosionPulseRules.IsInitialPulse(pulseIndex)"));
            Assert.That(pulses, Does.Contain("_pulseActive         = false;"));
            Assert.That(pulses, Does.Contain("_pendingReturnToPool = true;"));

            // Detonate runs pulse 0 and arms sustained countdown when explKol > 1.
            Assert.That(detonate, Does.Contain("RunExplosionPulse(centre, 0);"));
            Assert.That(detonate, Does.Contain("ExplosionPulseRules.HasSustainedPhase(_explKol)"));
            Assert.That(detonate, Does.Contain("_pulseTicksRemaining   = ExplosionPulseRules.TotalTicks(_explKol) - 1;"));

            // RunExplosionPulse and ThrownObject.RunPulse share BlastBroadphaseRadius.
            Assert.That(runPulse, Does.Contain("ExplosionPulseRules.ShapeFor(_explTip, pulseIndex)"));
            Assert.That(runPulse, Does.Contain("ProjectilePhysicsMath.BlastBroadphaseRadius(_explRadius, isBlastShape)"));

            string thrownPulse = SourceLint.MethodBody(
                SourceLint.ReadStripped(ThrownObjectPath), "private void RunPulse(int pulseIndex)");
            Assert.That(thrownPulse, Does.Contain("ProjectilePhysicsMath.BlastBroadphaseRadius(_explRadius, isBlastShape)"),
                "ThrownObject and Projectile must use the identical BlastBroadphaseRadius helper.");

            // StartImpactAnimation & UpdateVisualAnimation keep a pulse-train host alive until finished.
            Assert.That(startImpact, Does.Contain("if (_pulseActive)"));
            Assert.That(updateAnim,  Does.Contain("if (_pulseActive) return;"));

            // ResetProjectile clears all 6 pulse-train fields so pooled instances never leak trains.
            Assert.That(reset, Does.Contain("_explKol               = 1;"));
            Assert.That(reset, Does.Contain("_pulseActive           = false;"));
            Assert.That(reset, Does.Contain("_pulseTicksRemaining   = 0;"));
            Assert.That(reset, Does.Contain("_pulseFrameAccumulator = 0f;"));
            Assert.That(reset, Does.Contain("_pulseCentre           = Vector3.zero;"));
            Assert.That(reset, Does.Contain("_pulsesFired           = 0;"));
        }

        [Test]
        public void Projectile_PulseTrainFields_CarryAuthoritativeMarker()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            foreach (string decl in new[]
            {
                "private int        _explKol = 1;",
                "private bool       _pulseActive;",
                "private int        _pulseTicksRemaining;",
                "private float      _pulseFrameAccumulator;",
                "private Vector3    _pulseCentre;",
                "private int        _pulsesFired;",
            })
            {
                Assert.That(HasMarkerAbove(source, decl, "[Authoritative]"), Is.True,
                    $"{decl} drives deterministic multi-pulse detonation state and must carry [Authoritative].");
            }
        }

        // ── BUL-09: growable unit-probe buffers & GetComponentInParent parity ────────────────

        [Test]
        public void Projectile_UnitAndHomingBuffers_AreGrowableLocalOnlyLists_ClearedBeforeQueries()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);

            Assert.That(HasMarkerAbove(source, "private readonly List<Collider2D> _homingBuffer = new List<Collider2D>(32);", "[LocalOnly]"),
                "_homingBuffer is per-call broadphase scratch and must carry [LocalOnly].");
            Assert.That(HasMarkerAbove(source, "private readonly List<Collider2D> _unitBuffer    = new List<Collider2D>(32);", "[LocalOnly]"),
                "_unitBuffer is per-call broadphase scratch and must carry [LocalOnly].");

            Assert.That(source, Does.Not.Contain("new Collider2D[16]"),
                "_homingBuffer must not be a fixed-size array that truncates targets in a busy room.");
            Assert.That(source, Does.Not.Contain("new Collider2D[32]"),
                "_unitBuffer must not be a fixed-size array that truncates targets in a busy room.");

            string gather = SourceLint.MethodBody(source, "private int GatherUnitBoxes(Vector2 fromPx, Vector2 deltaPx)");
            int unitClear = gather.IndexOf("_unitBuffer.Clear();", System.StringComparison.Ordinal);
            int overlapArea = gather.IndexOf("Physics2D.OverlapArea(", System.StringComparison.Ordinal);
            Assert.That(unitClear, Is.GreaterThanOrEqualTo(0),
                "GatherUnitBoxes must clear its reusable buffer before querying.");
            Assert.That(overlapArea, Is.GreaterThan(unitClear),
                "_unitBuffer must be cleared before OverlapArea fills it.");

            string homing = SourceLint.MethodBody(source, "private void ApplyHoming(float dt, Vector2 selfPosition)");
            int homingClear = homing.IndexOf("_homingBuffer.Clear();", System.StringComparison.Ordinal);
            int overlapCircle = homing.IndexOf("Physics2D.OverlapCircle(", System.StringComparison.Ordinal);
            Assert.That(homingClear, Is.GreaterThanOrEqualTo(0),
                "ApplyHoming must clear its reusable buffer before querying.");
            Assert.That(overlapCircle, Is.GreaterThan(homingClear),
                "_homingBuffer must be cleared before OverlapCircle fills it.");
        }

        [Test]
        public void ProjectileAndThrownObject_FactionLookups_UseGetComponentInParent()
        {
            string projectile = SourceLint.ReadStripped(ProjectilePath);
            foreach (var (name, signature) in new[]
                     {
                         ("Projectile.FactionAllowsHit", "private bool FactionAllowsHit(Collider2D other)"),
                         ("Projectile.ExplosionMultiplierFor", "private float ExplosionMultiplierFor(Collider2D other)"),
                         ("Projectile.ApplyHoming", "private void ApplyHoming(float dt, Vector2 selfPosition)"),
                     })
            {
                string body = SourceLint.MethodBody(projectile, signature);
                Assert.That(body, Does.Contain("GetComponentInParent<PFE.Entities.Units.UnitController>()"),
                    $"{name} must resolve the owning unit from a child collider via GetComponentInParent.");
                Assert.That(body, Does.Not.Contain("GetComponent<PFE.Entities.Units.UnitController>()"),
                    $"{name} must not use GetComponent, which returns null for a child collider and " +
                    "silently bypasses faction gating.");
            }

            string thrown = SourceLint.ReadStripped(ThrownObjectPath);
            string thrownBody = SourceLint.MethodBody(thrown, "private float ExplosionMultiplierFor(Collider2D other)");
            Assert.That(thrownBody, Does.Contain("GetComponentInParent<PFE.Entities.Units.UnitController>()"),
                "ThrownObject.ExplosionMultiplierFor must resolve the owning unit from a child collider.");
            Assert.That(thrownBody, Does.Not.Contain("GetComponent<PFE.Entities.Units.UnitController>()"),
                "ThrownObject.ExplosionMultiplierFor must not bypass faction gating for child colliders.");
        }

        // ── BUL-10: bullet-system dead-code removal & documentation parity ───────────────────

        [Test]
        public void ShotKind_ContainsOnlyTheFourRealAs3ShotKinds()
        {
            string[] names = System.Enum.GetNames(typeof(ShotKind));

            CollectionAssert.AreEquivalent(
                new[] { "Projectile", "MeleeSweep", "ThrownObject", "Mine" }, names,
                "AS3 has no hitscan weapons (lasers/rails are fast stretched Bullets with spring='2'); " +
                "ShotKind must contain only the four real AS3 shot kinds.");
            CollectionAssert.DoesNotContain(names, "Hitscan",
                "ShotKind.Hitscan was dead code and must not be reintroduced.");
        }

        [Test]
        public void ProjectileControllerPrototype_StaysDeleted()
        {
            string prototype = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Systems", "Combat", "ProjectileController.cs");

            Assert.That(File.Exists(prototype), Is.False,
                "The unreferenced prototype ProjectileController.cs must stay deleted — ProjectileSpawner / " +
                "Projectile is the real bullet system.");
            Assert.That(File.Exists(prototype + ".meta"), Is.False,
                "The deleted prototype's .meta must stay deleted too.");
        }

        [Test]
        public void DeadHitscanBranchAndMisleadingPhysBulletDoc_StayRemoved()
        {
            string spawner = SourceLint.ReadStripped(ProjectileSpawnerPath);
            Assert.That(spawner, Does.Not.Contain("ShotKind.Hitscan"),
                "ShotKind.Hitscan was removed as dead code; no spawner branch may resurrect it.");

            string spawnerRaw = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", ProjectileSpawnerPath));
            Assert.That(spawnerRaw, Does.Not.Contain("Hitscan"),
                "the class doc must not advertise a Hitscan route that does not exist.");

            string definition = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", WeaponDefinitionPath));
            Assert.That(definition, Does.Not.Contain("Dynamic Rigidbody2D"),
                "vis.@phisbul is an AS3 blend-mode hint (Weapon.as:619-622), not a physics-body switch.");
        }

        // ── WALL-01: solid tile bounds, barrel wall clamp & point-in-solid hit ────────────────

        [Test]
        public void IsPointInsideSolidTileBounds_FullTile_MatchesTileBoundsInclusive()
        {
            // Tile (2,3) at heightScale 1 occupies x [80,120], y [120,160] in room-local pixels.
            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(100f, 140f)));
            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(80f, 120f)),
                "the tile's min edges are inclusive (AS3 X >= phX1 && Y >= phY1).");
            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(120f, 160f)),
                "the tile's max edges are inclusive (AS3 X <= phX2 && Y <= phY2).");

            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(79.9f, 140f)));
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(120.1f, 140f)));
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(100f, 119.9f)));
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(2, 3, 1f, new Vector2(100f, 160.1f)));
        }

        [Test]
        public void IsPointInsideSolidTileBounds_RaisedTiles_SolidOnlyInLowerPart()
        {
            // heightLevel 1,2,3 removes a quarter of the cell from the top; solid top drops by 10/20/30 px.
            Assert.AreEqual(0.75f, 1f - 1 * 0.25f, Tolerance);
            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.75f, new Vector2(20f, 30f)),
                "heightLevel 1 solid top is y = 30.");
            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.75f, new Vector2(20f, 20f)));
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.75f, new Vector2(20f, 30.1f)),
                "heightLevel 1's upper 10 px is empty air.");

            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.5f, new Vector2(20f, 20f)),
                "heightLevel 2 solid top is y = 20.");
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.5f, new Vector2(20f, 20.1f)));

            Assert.IsTrue(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.25f, new Vector2(20f, 10f)),
                "heightLevel 3 solid top is y = 10.");
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.25f, new Vector2(20f, 10.1f)));
            Assert.IsFalse(ProjectilePhysicsMath.IsPointInsideSolidTileBounds(0, 0, 0.25f, new Vector2(20f, 35f)),
                "the empty upper air of a raised tile must never read as solid.");
        }

        [Test]
        public void TryClampBarrelToFirstSolid_NullPredicateOrClearAir_ReturnsFalseAtMuzzle()
        {
            Vector2 start = new Vector2(0f, 150f);
            Vector2 muzzle = new Vector2(87.5f, 150f);

            Assert.IsFalse(ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, null, out Vector2 clampedNull));
            Assert.AreEqual(muzzle, clampedNull, "with no predicate the muzzle is left untouched.");

            Assert.IsFalse(ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, _ => false, out Vector2 clampedAir));
            Assert.AreEqual(muzzle, clampedAir);
        }

        [Test]
        public void TryClampBarrelToFirstSolid_OneTileWall_ClampsInsideFirstWallTile()
        {
            // Torso at x=0, muzzle at x=87.5; one 40 px wall tile occupies x [40,80].
            Vector2 start = new Vector2(0f, 150f);
            Vector2 muzzle = new Vector2(87.5f, 150f);

            bool clamped = ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, p => p.x >= 40f && p.x <= 80f, out Vector2 hitPx);

            Assert.IsTrue(clamped, "the barrel crosses the wall tile between torso and muzzle.");
            Assert.That(hitPx.x, Is.GreaterThanOrEqualTo(40f));
            Assert.That(hitPx.x, Is.LessThanOrEqualTo(44f),
                "the first sample inside the wall is within one 4 px step of the entry edge.");
            Assert.That(hitPx.x, Is.LessThan(80f), "the clamp lands inside the first wall tile, not past it.");
        }

        [Test]
        public void TryClampBarrelToFirstSolid_MuzzleAlreadyInsideWall_ClampsToEntryEdge()
        {
            Vector2 start = new Vector2(0f, 150f);
            Vector2 muzzle = new Vector2(60f, 150f);

            bool clamped = ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, p => p.x >= 40f, out Vector2 hitPx);

            Assert.IsTrue(clamped);
            Assert.That(hitPx.x, Is.GreaterThanOrEqualTo(40f));
            Assert.That(hitPx.x, Is.LessThanOrEqualTo(44f),
                "the clamp reports the entry side of the wall, not the muzzle buried inside it.");
        }

        [Test]
        public void TryClampBarrelToFirstSolid_ThickWall_ClampsToFirstWallTileNotLaterTiles()
        {
            Vector2 start = new Vector2(0f, 150f);
            Vector2 muzzle = new Vector2(200f, 150f);

            // A 3-tile-thick wall spanning x [40,160].
            bool clamped = ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, p => p.x >= 40f && p.x <= 160f, out Vector2 hitPx);

            Assert.IsTrue(clamped);
            Assert.That(hitPx.x, Is.GreaterThanOrEqualTo(40f));
            Assert.That(hitPx.x, Is.LessThanOrEqualTo(44f));
            Assert.That(hitPx.x, Is.LessThan(80f), "the first wall tile is the one at x [40,80].");
        }

        [Test]
        public void TryClampBarrelToFirstSolid_ZeroLengthBarrel_ReturnsTrueOnlyInsideSolid()
        {
            Vector2 inside = new Vector2(60f, 150f);
            Assert.IsTrue(ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                inside, inside, _ => true, out Vector2 clampedInside));
            Assert.AreEqual(inside, clampedInside, "zero-length barrel inside solid clamps to its own point.");

            Assert.IsFalse(ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                inside, inside, _ => false, out Vector2 clampedAir));
            Assert.AreEqual(inside, clampedAir);
        }

        [Test]
        public void TryClampBarrelToFirstSolid_SolidOnlyAtMuzzle_IncludesEndpoint()
        {
            Vector2 start = new Vector2(0f, 150f);
            Vector2 muzzle = new Vector2(87.5f, 150f);

            bool clamped = ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                start, muzzle, p => p == muzzle, out Vector2 hitPx);

            Assert.IsTrue(clamped, "i == steps samples the muzzle endpoint itself.");
            Assert.AreEqual(muzzle, hitPx);
        }

        [Test]
        public void WALL01_Loadout_HoldAndHornPointsPassSolidTilePredicate()
        {
            string loadout = SourceLint.ReadStripped("Systems/Weapons/PlayerWeaponLoadout.cs");

            string hold = SourceLint.MethodBody(loadout, "private Vector2 ResolveHoldPoint(IWeaponStats weaponDef = null)");
            Assert.That(hold, Does.Contain("isSolidAt: IsSolidTileAtWorld"),
                "ResolveHoldPoint must pass the real tile predicate, not null (AS3 UnitPlayer.as:3532-3535).");
            Assert.That(hold, Does.Not.Contain("isSolidAt: null"),
                "the stale no-tile-predicate wiring must not survive.");

            string horn = SourceLint.MethodBody(loadout, "private Vector2 ResolveHornPoint()");
            Assert.That(horn, Does.Contain("IsSolidTileAtWorld"),
                "ResolveHornPoint must pass the tile predicate for AS3 UnitPlayer.as:3568-3578.");
            Assert.That(horn, Does.Not.Contain("isSolidAt:   null"));

            string probe = SourceLint.MethodBody(loadout, "private bool IsSolidTileAtWorld(Vector2 worldUnits)");
            Assert.That(probe, Does.Contain("SurfaceKind.Solid"),
                "the predicate must narrow to phis == 1 (SurfaceKind.Solid), excluding grates/platforms.");
            Assert.That(probe, Does.Contain("IsPointInsideSolidTileBounds("),
                "the predicate must check the tile's raised-tile solid bounds, not only the cell.");
        }

        [Test]
        public void WALL01_Projectile_TileContactHitsSolidCentreBeforeHollowSweep()
        {
            string source = SourceLint.ReadStripped(ProjectilePath);
            string body = SourceLint.MethodBody(
                source, "private bool TryTileContact(Vector2 fromPx, Vector2 deltaPx, out Vector2 contactPx)");

            Assert.That(body, Does.Contain("IsSolidBlockingPoint(fromPx"),
                "centreSolid must use the bounds-aware solid check.");
            Assert.That(body, Does.Contain("if (centreSolid)"),
                "a centre inside a solid tile must report the hit directly (AS3 Bullet.as:476).");
            Assert.That(body, Does.Contain("contactPx          = fromPx;"),
                "the point-in-solid hit reports at the shot's own position.");

            int centreHit = body.IndexOf("if (centreSolid)", System.StringComparison.Ordinal);
            int sweep = body.IndexOf("_physicsWorld.TrySweepTiles(", System.StringComparison.Ordinal);
            Assert.That(centreHit, Is.GreaterThanOrEqualTo(0));
            Assert.That(sweep, Is.GreaterThan(centreHit),
                "the point-in-solid hit must precede TrySweepTiles so hollow Box2D chain interiors cannot drop it.");

            string init = SourceLint.MethodBody(
                source, "public void Initialize(float damage, float speed, Vector2 direction,");
            Assert.That(init, Does.Contain("IsPointInsideSolidTileBounds("),
                "the fromWall/_inWall spawn check must use the same bounds-aware solid test as TryTileContact.");

            string forward = SourceLint.MethodBody(
                source, "private bool TryFindSolidTileAlongForwardHalf(");
            Assert.That(forward, Does.Contain("IsSolidBlockingPoint(probePx"),
                "the forward half probe must use the bounds-aware solid check for raised tiles.");
        }

        [Test]
        public void WALL01_ProjectileSpawner_ClampsNonFromWallBarrelBeforeFactoryCreate()
        {
            string spawn = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileSpawnerPath), "private void SpawnProjectile(ShotPlan plan)");

            Assert.That(spawn, Does.Contain("if (!plan.FromWall)"),
                "fromWall rounds arm inWall and must not be pulled back (Weapon.as:1479-1491).");
            Assert.That(spawn, Does.Contain("ProjectilePhysicsMath.TryClampBarrelToFirstSolid("),
                "non-fromWall shots must clamp the barrel segment to the first solid tile crossed.");
            Assert.That(spawn, Does.Contain("IsPointInsideSolidTileBounds("),
                "the clamp predicate must honour raised-tile solid bounds.");

            int clamp = spawn.IndexOf("TryClampBarrelToFirstSolid(", System.StringComparison.Ordinal);
            int create = spawn.IndexOf("_factory.Create(", System.StringComparison.Ordinal);
            Assert.That(clamp, Is.GreaterThanOrEqualTo(0));
            Assert.That(create, Is.GreaterThan(clamp),
                "the clamped spawn position must be computed before the projectile is created.");
        }

        // ── HOOF-04: per-shot lifetime / penetration overrides (WPunch.as:46, :62) ─────────────

        [Test]
        public void PunchShot_OverridesLiveForFiveCanonicalFrames_AndPenetrateAtOne()
        {
            // WPunch.as:46 `b.liv = 5` is five 30 Hz frames = 0.1667 s.
            Assert.AreEqual(5f / 30f, 5f / PFE.Core.SimClock.FramesPerSecond, 1e-6f,
                "five canonical frames divided by FramesPerSecond — the conversion Initialize uses.");
            Assert.AreEqual(5f / PFE.Core.SimClock.FramesPerSecond,
                ProjectilePhysicsMath.DefaultLifetimeSeconds * 5f / ProjectilePhysicsMath.DefaultLifetimeFrames,
                1e-6f, "the lifetime scale is the same FramesPerSecond constant as the default lifetime.");

            string plan = SourceLint.ReadStripped(ShotPlanPath);
            Assert.That(plan, Does.Contain("public readonly int LifetimeFramesOverride;"));
            Assert.That(plan, Does.Contain("public readonly float PenetrationOverride;"));
            Assert.That(plan, Does.Contain("LifetimeFramesOverride = lifetimeFramesOverride;"));
            Assert.That(plan, Does.Contain("PenetrationOverride    = penetrationOverride;"));

            string init = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectilePath),
                "public void Initialize(float damage, float speed, Vector2 direction,");

            int normal = init.IndexOf("_lifetimeTimer = DefaultLifetime;", System.StringComparison.Ordinal);
            int overridden = init.IndexOf("if (lifetimeFramesOverride > 0)", System.StringComparison.Ordinal);
            int assign = init.IndexOf("_lifetimeTimer = lifetimeFramesOverride / SimClock.FramesPerSecond;",
                System.StringComparison.Ordinal);

            Assert.That(normal, Is.GreaterThanOrEqualTo(0),
                "positive control: the normal lifetime assignment must still be there.");
            Assert.That(overridden, Is.GreaterThan(normal),
                "the override must run after normal lifetime init so it wins.");
            Assert.That(assign, Is.GreaterThan(overridden),
                "a positive frame count sets _lifetimeTimer to frames / FramesPerSecond.");
            Assert.That(init, Does.Contain("_penetration  = Mathf.Clamp01(penetration);"),
                "penetrationOverride reaches the clamped probiv budget.");

            string create = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileFactoryPath),
                "public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,");
            Assert.That(create, Does.Contain("penetration: penetrationOverride ?? weapon.penetration"),
                "penetrationOverride replaces weapon.penetration.");
            Assert.That(create, Does.Contain("lifetimeFramesOverride: lifetimeFramesOverride"),
                "the factory forwards the lifetime override into Initialize.");

            string contract = SourceLint.ReadStripped(ProjectileFactoryContract);
            Assert.That(contract, Does.Contain("int lifetimeFramesOverride = 0"),
                "IProjectileFactory must expose the optional lifetime override.");
        }

        private static bool HasMarkerAbove(string source, string fieldDeclaration, string marker)
        {
            string[] lines = source.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Trim().Equals(fieldDeclaration, System.StringComparison.Ordinal))
                    continue;

                for (int j = i - 1; j >= 0; j--)
                {
                    string up = lines[j].Trim();
                    if (up.Length == 0) continue;
                    if (up.StartsWith("[", System.StringComparison.Ordinal))
                    {
                        if (up.Contains(marker)) return true;
                        continue;
                    }
                    break;
                }
            }
            return false;
        }
    }
}
