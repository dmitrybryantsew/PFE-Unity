using NUnit.Framework;
using UnityEngine;
using PFE.Systems.Weapons;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// <see cref="ProjectilePhysicsMath.ContactParkPx"/> — where a round's <b>centre</b> has to sit so
    /// that its <i>leading edge</i>, not its origin, rests on the surface it hit.
    ///
    /// <para><b>The report this closes.</b> "Bullet tracers overhang past walls." The collision was never
    /// wrong: <c>TrySweepTiles</c> returns the tangency point on the wall face, and
    /// <c>Projectile.SimTick</c> wrote it straight into <c>_simPosition</c> — the round's <b>centre</b>.
    /// The art is centre-pivoted (<c>ProjectileVisualDefinition.localOffset</c> is never authored, so it
    /// is always zero), so half the sprite landed inside the wall. Measured on
    /// <c>Art/Projectiles/b/f001</c>: a 404×21 canvas with 115 px of opaque tracer, i.e. ±57 px of
    /// visible round around a 40 px tile.</para>
    ///
    /// <para><b>Why the extent is a parameter rather than read here.</b> It comes from the sprite, and a
    /// <c>Sprite</c> is a <c>UnityEngine</c> object whose <c>bounds</c> cannot be read offline. The
    /// caller (<c>Projectile.VisualLeadingExtentPx</c>) measures it; this function owns the geometry, and
    /// the fixture owns the numbers.</para>
    /// </summary>
    [TestFixture]
    public sealed class ProjectileImpactParkTests
    {
        private const float Tolerance = 1e-3f;

        /// <summary>The plain case: flying right, stop one art-reach short of the wall face.</summary>
        [Test]
        public void TheCentreStopsOneLeadingReachShortOfTheFace()
        {
            Vector2 parked = ProjectilePhysicsMath.ContactParkPx(
                contactPx: new Vector2(500f, 300f),
                facing: new Vector2(1f, 0f),
                leadingExtentPx: 57f);

            Assert.AreEqual(443f, parked.x, Tolerance,
                "Flying right, the centre must sit 57 px LEFT of the wall face — that is the measured " +
                "half-width of b/f001's opaque tracer.");

            Assert.AreEqual(300f, parked.y, Tolerance,
                "A horizontal flight must not move the round vertically.");
        }

        /// <summary>
        /// The subtraction is along the <b>normalised</b> flight direction, so a diagonal shot parks by
        /// the same distance rather than by its per-axis components.
        /// </summary>
        [Test]
        public void TheParkFollowsTheNormalisedFlightDirection()
        {
            Vector2 parked = ProjectilePhysicsMath.ContactParkPx(
                contactPx: new Vector2(100f, 100f),
                facing: new Vector2(3f, 4f),      // a 5-long vector: normalising is the point
                leadingExtentPx: 50f);

            Assert.AreEqual(70f, parked.x, Tolerance,
                "facing/|facing| is (0.6, 0.8), so 50 px back is (30, 40).");

            Assert.AreEqual(60f, parked.y, Tolerance,
                "An un-normalised multiply would park by 150/200 px instead of 50 — silently, and only " +
                "on diagonal shots.");
        }

        /// <summary>
        /// The other direction: flying left must park to the <i>right</i> of the face. A sign error here
        /// would double the overhang rather than remove it.
        /// </summary>
        [Test]
        public void AFlightToTheLeftParksToTheRight()
        {
            Vector2 parked = ProjectilePhysicsMath.ContactParkPx(
                contactPx: new Vector2(500f, 300f),
                facing: new Vector2(-1f, 0f),
                leadingExtentPx: 57f);

            Assert.AreEqual(557f, parked.x, Tolerance,
                "The round's centre sits behind its leading edge, and the leading edge is travelling left.");
        }

        /// <summary>
        /// Two degenerate inputs, both of which must leave the contact point alone: no art yet (a pooled
        /// round before <c>ApplyVisual</c>) and a round with no velocity. Guessing an extent in either
        /// case would move the round somewhere the sweep never said it was.
        /// </summary>
        [Test]
        public void NoExtentOrNoDirectionLeavesTheContactPointAlone()
        {
            Vector2 contact = new Vector2(10f, 20f);

            Assert.AreEqual(contact, ProjectilePhysicsMath.ContactParkPx(contact, new Vector2(1f, 0f), 0f),
                "No sprite means no known reach — the old behaviour is the honest answer.");

            Assert.AreEqual(contact, ProjectilePhysicsMath.ContactParkPx(contact, Vector2.zero, 57f),
                "A round with no velocity has no leading edge; normalising zero would give NaN and put " +
                "the sprite at the world origin.");

            Assert.AreEqual(contact, ProjectilePhysicsMath.ContactParkPx(contact, new Vector2(1f, 0f), -57f),
                "A negative extent is nonsense; parking by it would push the round INTO the wall.");
        }
    }
}
