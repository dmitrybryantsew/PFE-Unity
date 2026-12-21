using NUnit.Framework;
using PFE.Systems.Combat;
using UnityEngine;

namespace PFE.Tests.EditMode.Sim
{
    /// <summary>
    /// Offline fixtures for <see cref="TransmitterRules"/> — AS3 <c>UnitTransmitter</c>'s falloff,
    /// cadences, <c>upKoef</c> warm-up and <c>putLoc</c> mount ladder
    /// (<c>fe/unit/UnitTransmitter.as:9-13, 38-67, 89-136</c>).
    ///
    /// <para><b>Every expected value comes from the oracle's expression, not from the port's
    /// code.</b> The plateau is the case that matters: <c>if(f &lt; 0.5) f *= 2; else f = 1;</c>
    /// turns the linear term into 1.0 everywhere inside half the radius, and the previous module
    /// shipped the raw term.</para>
    /// </summary>
    [TestFixture]
    public class TransmitterRulesTests
    {
        const float Eps = 1e-4f;

        // ── constants (UnitTransmitter.as:9-13) ─────────────────────────────────────────────────

        [Test]
        public void ConstructorConstants_MatchTheOracle()
        {
            Assert.AreEqual(1000f, TransmitterRules.HumRangePixels, Eps, ":11 dist = 1000");
            Assert.AreEqual(400f, TransmitterRules.DamageRangePixels, Eps, ":13 distdam = 400");
            Assert.AreEqual(0.05f, TransmitterRules.RampStep, Eps, ":95 upKoef += 0.05");
            Assert.AreEqual(3, TransmitterRules.RampIntervalTicks, ":91 aiTCh % 3 == 1");
            Assert.AreEqual(15, TransmitterRules.ParticleIntervalTicks, ":105 aiTCh % 15 == 1");
            Assert.AreEqual(30, TransmitterRules.DamageIntervalTicks, ":117 aiTCh % 30 == 1");
            Assert.AreEqual(4, TransmitterRules.MetalPartsOnDeath, ":71 newPart(\"metal\", 4)");
            Assert.AreEqual("transmitter", TransmitterRules.SoundId, "AllData.as:1950 snd run");
            Assert.AreEqual("necronoise", TransmitterRules.ParticleId, ":107");
            Assert.AreEqual(10f, TransmitterRules.NecroNoiseOffsetPixels, Eps, ":107 Y - 10");
        }

        // ── falloff (UnitTransmitter.as:120-131) ────────────────────────────────────────────────

        /// <summary>
        /// <c>f = (400 - d) / 400; if(f &lt; 0.5) f *= 2; else f = 1;</c> — a plateau through 200 px,
        /// then a doubled slope to zero at 400.
        /// </summary>
        [Test]
        public void DamageFactor_HasTheInnerPlateau()
        {
            Assert.AreEqual(1f, TransmitterRules.DamageFactor(0f), Eps, "the centre is full strength");
            Assert.AreEqual(1f, TransmitterRules.DamageFactor(100f), Eps);
            Assert.AreEqual(1f, TransmitterRules.DamageFactor(200f), Eps,
                "d = distdam / 2 is still full: (400-200)/400 = 0.5, and 0.5 is NOT < 0.5");
            Assert.AreEqual(0.75f, TransmitterRules.DamageFactor(250f), Eps, "(150/400) * 2");
            Assert.AreEqual(0.5f, TransmitterRules.DamageFactor(300f), Eps, "(100/400) * 2");
            Assert.AreEqual(0.25f, TransmitterRules.DamageFactor(350f), Eps, "(50/400) * 2");
            Assert.AreEqual(0f, TransmitterRules.DamageFactor(400f), Eps, "the edge is zero");
            Assert.AreEqual(0f, TransmitterRules.DamageFactor(500f), Eps, "past the edge clamps to zero");
        }

        /// <summary>
        /// The hum uses the same two-step shape over 1000 px, so its plateau reaches 500 and its
        /// taper is twice as steep as the raw division.
        /// </summary>
        [Test]
        public void HumFactor_UsesTheSameShapeAtAFourthOfTheSlope()
        {
            Assert.AreEqual(1f, TransmitterRules.HumFactor(0f), Eps);
            Assert.AreEqual(1f, TransmitterRules.HumFactor(500f), Eps, "(1000-500)/1000 = 0.5 → 1");
            Assert.AreEqual(0.5f, TransmitterRules.HumFactor(750f), Eps, "(250/1000) * 2");
            Assert.AreEqual(0f, TransmitterRules.HumFactor(1000f), Eps);
        }

        [Test]
        public void ProximityFactor_RefusesAZeroRadius()
        {
            Assert.AreEqual(0f, TransmitterRules.ProximityFactor(0f, 0f), Eps);
            Assert.AreEqual(0f, TransmitterRules.ProximityFactor(10f, -5f), Eps);
        }

        // ── upKoef (:93-103) ────────────────────────────────────────────────────────────────────

        [Test]
        public void UpKoef_RampsByFiveHundredths_AndStopsAtOne()
        {
            float value = 0f;
            for (int i = 0; i < 3; i++) value = TransmitterRules.AdvanceUpKoef(value);
            Assert.AreEqual(0.15f, value, Eps);

            for (int i = 0; i < 100; i++) value = TransmitterRules.AdvanceUpKoef(value);
            Assert.AreEqual(1f, value, Eps, "capped — the oracle's consumers never read above 1");
        }

        /// <summary><c>if(_loc1_ &gt; upKoef) _loc1_ = upKoef;</c> — the warm-up caps the hum.</summary>
        [Test]
        public void AudibleVolume_IsTheProximityTermCappedByTheWarmUp()
        {
            Assert.AreEqual(0.1f, TransmitterRules.AudibleVolume(1f, 0.1f), Eps);
            Assert.AreEqual(0.4f, TransmitterRules.AudibleVolume(0.4f, 0.9f), Eps);
            Assert.AreEqual(0f, TransmitterRules.AudibleVolume(1f, 0f), Eps);
        }

        [Test]
        public void Cadences_ShareTheThirdTickClock()
        {
            foreach (int tick in new[] { 1, 4, 7, 31 })
            {
                Assert.IsTrue(TransmitterRules.IsRampTick(tick), "3k+1: " + tick);
            }

            foreach (int tick in new[] { 0, 2, 3, 30 })
            {
                Assert.IsFalse(TransmitterRules.IsRampTick(tick), "not 3k+1: " + tick);
            }

            Assert.IsTrue(TransmitterRules.IsParticleTick(1));
            Assert.IsTrue(TransmitterRules.IsParticleTick(16));
            Assert.IsFalse(TransmitterRules.IsParticleTick(15));

            Assert.IsTrue(TransmitterRules.IsDamageTick(1));
            Assert.IsTrue(TransmitterRules.IsDamageTick(31));
            Assert.IsFalse(TransmitterRules.IsDamageTick(30));
        }

        // ── distance (Obj.as:196-206) ───────────────────────────────────────────────────────────

        /// <summary>
        /// The player is measured from three quarters up his body, the transmitter from its centre —
        /// <c>player.Y - player.scY * 0.75</c> against <c>this.Y - this.scY / 2</c>.
        /// </summary>
        [Test]
        public void Distance_PutsThePlayerThreeQuartersUpAndTheTransmitterAtItsCentre()
        {
            // Both at the same feet height: the player's upper body is 52.5 px above the
            // transmitter's centre for a 70 px tall player and a 20 px tall transmitter.
            float distance = TransmitterRules.DistancePixels(
                selfFeetPixels: new Vector2(0f, 100f), selfSizePixels: new Vector2(30f, 20f),
                playerFeetPixels: new Vector2(0f, 100f), playerSizePixels: new Vector2(50f, 70f));

            Assert.AreEqual(42.5f, distance, Eps,
                "(100 + 70*0.75) - (100 + 20*0.5) = 42.5 px of pure vertical separation");
        }

        [Test]
        public void Distance_AddsTheHorizontalTerm()
        {
            float distance = TransmitterRules.DistancePixels(
                new Vector2(0f, 0f), new Vector2(0f, 0f),
                new Vector2(300f, 0f), new Vector2(0f, 0f));

            Assert.AreEqual(300f, distance, Eps, "zero-size bodies reduce to feet-to-feet");
        }

        // ── putLoc (:38-67) ─────────────────────────────────────────────────────────────────────

        [Test]
        public void WallOffset_IsFourPixelsForTheThirtyPixelBody()
        {
            Assert.AreEqual(4f, TransmitterRules.WallOffsetPixels(30f), Eps,
                "(40 - 30) / 2 - 1");
            Assert.AreEqual(9f, TransmitterRules.WallOffsetPixels(20f), Eps,
                "(40 - 20) / 2 - 1");
        }

        /// <summary>
        /// <c>if(getAbsTile(X, Y + 10).phis == 0)</c> — a body with ground under it is never moved or
        /// pinned, whatever else surrounds it.
        /// </summary>
        [Test]
        public void ResolveMount_StandingOnGround_LeavesTheBodyAlone()
        {
            TransmitterMountPlacement mount = TransmitterRules.ResolveMount(
                groundEmpty: false, ceilingSolid: true, leftWallSolid: true, rightWallSolid: true,
                spriteWidthPixels: 30f);

            Assert.AreEqual(TransmitterMountKind.Free, mount.Kind);
            Assert.AreEqual(Vector2.zero, mount.OffsetPixels);
            Assert.AreEqual(0, mount.VisualFrameIndex);
            Assert.IsFalse(mount.IsFixed);
        }

        [Test]
        public void ResolveMount_Ceiling_MovesUpTenPixelsAndRotates()
        {
            TransmitterMountPlacement mount = TransmitterRules.ResolveMount(
                groundEmpty: true, ceilingSolid: true, leftWallSolid: true, rightWallSolid: true,
                spriteWidthPixels: 30f);

            Assert.AreEqual(TransmitterMountKind.Ceiling, mount.Kind, ":44 the first branch wins");
            Assert.AreEqual(new Vector2(0f, 10f), mount.OffsetPixels, ":46 param3 -= 10 (y-down)");
            Assert.AreEqual(1, mount.VisualFrameIndex, ":46 gotoAndStop(2)");
            Assert.AreEqual(-90f, mount.RotationDegrees, Eps,
                ":46 rotation 90 in Flash is -90 in Unity");
            Assert.IsFalse(mount.MirrorVisual);
            Assert.IsTrue(mount.IsFixed);
        }

        [Test]
        public void ResolveMount_LeftWall_MovesInFourPixels()
        {
            TransmitterMountPlacement mount = TransmitterRules.ResolveMount(
                groundEmpty: true, ceilingSolid: false, leftWallSolid: true, rightWallSolid: true,
                spriteWidthPixels: 30f);

            Assert.AreEqual(TransmitterMountKind.LeftWall, mount.Kind);
            Assert.AreEqual(new Vector2(-4f, 0f), mount.OffsetPixels, ":50 param2 -= 4");
            Assert.AreEqual(1, mount.VisualFrameIndex);
            Assert.AreEqual(0f, mount.RotationDegrees, Eps);
            Assert.IsFalse(mount.MirrorVisual);
            Assert.IsTrue(mount.IsFixed);
        }

        [Test]
        public void ResolveMount_RightWall_MovesInFourPixelsAndMirrors()
        {
            TransmitterMountPlacement mount = TransmitterRules.ResolveMount(
                groundEmpty: true, ceilingSolid: false, leftWallSolid: false, rightWallSolid: true,
                spriteWidthPixels: 30f);

            Assert.AreEqual(TransmitterMountKind.RightWall, mount.Kind);
            Assert.AreEqual(new Vector2(4f, 0f), mount.OffsetPixels, ":58 param2 += 4");
            Assert.AreEqual(1, mount.VisualFrameIndex);
            Assert.IsTrue(mount.MirrorVisual, ":60 vis.osn.scaleX = -1");
            Assert.IsTrue(mount.IsFixed);
        }

        [Test]
        public void ResolveMount_FloatingWithNoWalls_KeepsTheOracleDefault()
        {
            TransmitterMountPlacement mount = TransmitterRules.ResolveMount(
                groundEmpty: true, ceilingSolid: false, leftWallSolid: false, rightWallSolid: false,
                spriteWidthPixels: 30f);

            Assert.AreEqual(TransmitterMountKind.Free, mount.Kind);
            Assert.IsFalse(mount.IsFixed, "AS3 only sets fixed inside the three branches");
            Assert.AreEqual(0, mount.VisualFrameIndex);
        }

        [Test]
        public void ShelfBox_IsFrameOneAndPinned()
        {
            TransmitterMountPlacement mount = TransmitterMountPlacement.ShelfBox;

            Assert.AreEqual(TransmitterMountKind.Box, mount.Kind);
            Assert.AreEqual(0, mount.VisualFrameIndex, "cep 0 skips the frame-2 swap");
            Assert.IsTrue(mount.IsFixed);
            Assert.AreEqual(Vector2.zero, mount.OffsetPixels);
        }

        // ── the shelf-box spawn (Location.as:1277-1297, 2015-2018) ──────────────────────────────

        [Test]
        public void SpawnsShelfTransmitter_RequiresAllThreeFacts()
        {
            Assert.IsTrue(TransmitterRules.SpawnsShelfTransmitter(true, "1", true));

            Assert.IsFalse(TransmitterRules.SpawnsShelfTransmitter(false, "1", true),
                "only a box placement carries the `transm` attribute");
            Assert.IsFalse(TransmitterRules.SpawnsShelfTransmitter(true, "0", true),
                "the attribute must be '1'");
            Assert.IsFalse(TransmitterRules.SpawnsShelfTransmitter(true, null, true));
            Assert.IsFalse(TransmitterRules.SpawnsShelfTransmitter(true, "1", false),
                "Box.wall || !Box.shelf is the oracle's first gate");
        }

        [Test]
        public void ShelfTransmitterFeet_AreOnePixelAboveTheBoxTop()
        {
            Assert.AreEqual(161f, TransmitterRules.ShelfTransmitterFeetY(100f, 60f), Eps,
                "Location.as:1293 — putLoc(this, X, Y1 - 1)");
        }
    }
}
