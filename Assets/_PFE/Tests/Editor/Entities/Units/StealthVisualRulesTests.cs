using NUnit.Framework;
using PFE.Sim.Units;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Pins <see cref="NoiseRippleRules"/> and <see cref="ShadowFormRules"/> — the last two perception
    /// readouts the port owed, both pure.
    ///
    /// <para><b>Why the ripple needs a fixture at all.</b> Its two gates are both inverted from how they
    /// read, and getting either wrong produces a plausible-looking result rather than a broken one:
    /// ripple for the player too and you get a ring on your own footstep; ripple for a source you can
    /// see and you get a ring over an enemy already on screen. Both look like "the feature works".</para>
    /// </summary>
    [TestFixture]
    public sealed class StealthVisualRulesTests
    {
        // ── The noise ripple: gates ──────────────────────────────────────────────────────────

        /// <summary>
        /// <c>if(!this.player)</c> — the player's own noise is never drawn. This is the gate that
        /// turns the ripple into a cue about <i>someone else</i>.
        /// </summary>
        [Test]
        public void ThePlayerNeverRipples()
        {
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: true, roomActive: true, fogMaskReadBack: true, tileVisibility: 0f, noise: 800));
        }

        /// <summary><c>loc.active</c> — a room that is not being simulated draws nothing.</summary>
        [Test]
        public void AnInactiveRoomNeverRipples()
        {
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: false, fogMaskReadBack: true, tileVisibility: 0f, noise: 800));
            Assert.IsTrue(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: true, tileVisibility: 0f, noise: 800));
        }

        /// <summary>
        /// <c>!getTileVisi()</c> — a source you can already see gets no ring. Without this the ripple
        /// fires over every enemy on screen and reads as noise.
        /// </summary>
        [Test]
        public void AVisibleSourceNeverRipples()
        {
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: true, tileVisibility: 0.9f, noise: 800));
        }

        /// <summary>The case the feature exists for: hidden source, real noise.</summary>
        [Test]
        public void AHiddenSourceRipples()
        {
            Assert.IsTrue(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: true, tileVisibility: 0.1f, noise: 800));
        }

        /// <summary>
        /// <b>No mask means visible, so no ripple.</b> The port's read-back returns <c>false</c> when
        /// there is no mask to sample — fog switched off, mask not built, collision-only room. Those
        /// are drawn as <i>nothing</i>, so the unit is visible and the oracle would not ripple either.
        /// Treating the missing mask as "dark" would carpet a fog-disabled room in rings.
        /// </summary>
        [Test]
        public void NoMaskCountsAsVisibleSoNoRipple()
        {
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: false, tileVisibility: 0f, noise: 800));
        }

        /// <summary>
        /// The threshold is <b>strict</b>: <c>visi &gt; 0.3</c>. A tile at exactly 0.3 is <i>not</i>
        /// visible, so the ripple fires. <c>&gt;=</c> here would silently swallow that ring.
        /// </summary>
        [Test]
        public void TheThresholdIsStrictAtExactlyPointThree()
        {
            Assert.IsTrue(NoiseRippleRules.ShouldEmit(
                    isPlayer: false, roomActive: true, fogMaskReadBack: true,
                    tileVisibility: NoiseRippleRules.TileVisibilityThreshold, noise: 800),
                "visi == 0.3 is not `> 0.3`, so the tile is dark");
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                    isPlayer: false, roomActive: true, fogMaskReadBack: true,
                    tileVisibility: NoiseRippleRules.TileVisibilityThreshold + 0.01f, noise: 800));
        }

        /// <summary>A silent call is not a quiet ripple — AS3 returns on <c>param1 &lt;= 0</c>.</summary>
        [Test]
        public void ANonPositiveNoiseNeverRipples()
        {
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: true, tileVisibility: 0f, noise: 0));
            Assert.IsFalse(NoiseRippleRules.ShouldEmit(
                isPlayer: false, roomActive: true, fogMaskReadBack: true, tileVisibility: 0f, noise: -5));
        }

        // ── The noise ripple: alpha and radius ───────────────────────────────────────────────

        /// <summary>
        /// <c>Math.min(1, param1 / 500)</c>. The 500 is the divisor that makes a gunshot (300–800 in
        /// the data) land between 0.6 and a saturated 1.
        /// </summary>
        [Test]
        public void AlphaIsTheNoiseOverFiveHundredCappedAtOne()
        {
            Assert.That(NoiseRippleRules.Alpha(250), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(NoiseRippleRules.Alpha(300), Is.EqualTo(0.6f).Within(1e-6f));
            Assert.That(NoiseRippleRules.Alpha(500), Is.EqualTo(1f));
            Assert.That(NoiseRippleRules.Alpha(800), Is.EqualTo(1f), "capped, not 1.6");
        }

        /// <summary><c>rx = 40, ry = 40</c> — the ring's radius, in pixels.</summary>
        [Test]
        public void TheRingRadiusIsFortyPixels()
        {
            Assert.That(NoiseRippleRules.RadiusPixels, Is.EqualTo(40f));
            Assert.That(NoiseRippleRules.ParticleId, Is.EqualTo("noise"));
        }

        // ── The shadow form ──────────────────────────────────────────────────────────────────

        /// <summary><c>potion_shadow</c> is the one effect that turns the silhouette on.</summary>
        [Test]
        public void TheShadowPotionTurnsTheSilhouetteOn()
        {
            Assert.IsTrue(ShadowFormRules.IsShadowForm(new[] { "potion_might", "potion_shadow" }));
            Assert.IsFalse(ShadowFormRules.IsShadowForm(new[] { "potion_might", "potion_speed" }));
        }

        /// <summary>A unit with no effects is not shadowed — the overwhelmingly common case.</summary>
        [Test]
        public void NoEffectsMeansNoSilhouette()
        {
            Assert.IsFalse(ShadowFormRules.IsShadowForm(null));
            Assert.IsFalse(ShadowFormRules.IsShadowForm(new string[0]));
        }

        /// <summary>
        /// The match is exact and case-sensitive. A prefix test would make <c>potion_shadowX</c> or a
        /// differently-cased id silently silhouette the player.
        /// </summary>
        [Test]
        public void TheIdMatchIsExactAndOrdinal()
        {
            Assert.IsFalse(ShadowFormRules.IsShadowFormId("Potion_Shadow"));
            Assert.IsFalse(ShadowFormRules.IsShadowFormId("potion_shadow2"));
            Assert.IsFalse(ShadowFormRules.IsShadowFormId("potion_shado"));
            Assert.IsTrue(ShadowFormRules.IsShadowFormId("potion_shadow"));
        }

        /// <summary>
        /// <c>DropShadowFilter(…, 0.5, …)</c> — the filter's own alpha, which multiplies the cloak's
        /// half rather than replacing it.
        /// </summary>
        [Test]
        public void TheFilterAlphaIsHalf()
        {
            Assert.That(ShadowFormRules.ShadowAlpha, Is.EqualTo(0.5f));
            Assert.That(ShadowFormRules.EffectId, Is.EqualTo("potion_shadow"));
        }
    }
}
