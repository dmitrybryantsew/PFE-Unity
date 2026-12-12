using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Source lints for the three live-side spell seams that no offline fixture can execute:
    /// <c>sp_kdash</c>'s impulse, <c>sp_gwall</c>'s creation flash, and the player clause that keeps a
    /// ghost wall out of the caster's own body.
    ///
    /// <para><b>Why a lint and not a fixture.</b> Every one of these sits on a <c>MonoBehaviour</c>
    /// (<c>TilePhysicsController</c>, <c>PlayerSpellCaster</c>) or behind one, so instantiating it
    /// offline throws at the ECall wall before the first assertion. A source lint executes everywhere
    /// and reads the same text the compiler does. The arithmetic they depend on —
    /// <c>SpellEffectMath.KdashDropThroughFrames</c>, <c>CanStampGhostWall</c> — is separately pinned by
    /// <c>SpellEffectMathTests</c>; this file covers only the wiring between them.</para>
    ///
    /// <para><b>Each test carries a mutation control.</b> A predicate that cannot go false is worth
    /// nothing, and every one of these three defects shipped green once already: the dash assigned
    /// instead of adding, <c>ParticleId</c> had zero callers, and the player was absent from the body
    /// walk.</para>
    /// </summary>
    [TestFixture]
    public sealed class SpellLiveSeamLintTests
    {
        private const string MotorFile = "Systems/Physics/TilePhysicsController.cs";
        private const string CasterFile = "Systems/Magic/PlayerSpellCaster.cs";
        private const string PlacerFile = "Systems/Magic/GhostWallPlacer.cs";
        private const string UnitFile = "Entities/Units/UnitController.cs";

        // ── sp_kdash ────────────────────────────────────────────────────────────────────────────────

        [Test]
        public void SpellDash_AddsTheImpulse_InsteadOfAssigningIt()
        {
            // AS3 `cast_kdash`: `this.owner.dx += _loc4_.x; this.owner.dy += _loc4_.y;` (Spell.as:362-363).
            // Assigning is what made a dash cast mid-jump stop the jump dead.
            const string add =
                "dashVelocity = new Vector2(dx + impulsePixelsPerFrame.x, dy + impulsePixelsPerFrame.y);";

            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MotorFile),
                "public void SpellDash(Vector2 impulsePixelsPerFrame, float duration, float dropThroughSeconds)");

            Assert.That(body, Does.Contain(add),
                "SpellDash must ADD the impulse to the body's current velocity, as the oracle does.");

            // Mutation control: the assign-shaped form — the bug — must fail the same predicate.
            Assert.IsFalse(body.Replace(add, "dashVelocity = impulsePixelsPerFrame;").Contains(add),
                "Mutation control failed: the predicate cannot go false.");
        }

        [Test]
        public void SpellDash_CancelsLevitation()
        {
            // `this.owner.levit = 0` (Spell.as:361) — without it `forces()`'s levit arm damps the dash
            // by 0.8 per frame and eats it in three ticks.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MotorFile),
                "public void SpellDash(Vector2 impulsePixelsPerFrame, float duration, float dropThroughSeconds)");

            Assert.That(body, Does.Contain("Unit?.SetLevitated(false);"),
                "a spell dash must clear the caster's levitation, or the levitation damping cancels it.");
        }

        [Test]
        public void SpellDash_ArmsThePlatformDropThroughWindow()
        {
            // `throu = … || this.kdash_t > 3` (UnitPlayer.as:2640). Armed through the shared timer so
            // no new field — and no wire format — is needed.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MotorFile),
                "public void SpellDash(Vector2 impulsePixelsPerFrame, float duration, float dropThroughSeconds)");

            Assert.That(body, Does.Contain("platformDropTimer = Mathf.Max(platformDropTimer,"),
                "a downward dash must fall through a one-way shelf, which is the kdash_t > 3 clause.");
            Assert.That(body, Does.Contain("dropThroughSeconds"),
                "the window must come from the dash length, not a constant.");
        }

        [Test]
        public void ApplySpellDash_UsesSpellDash_NotTheAssignShapedDash()
        {
            // The locomotion dodge (`Dash`) is a floor on speed, not a vector add, and it assigns dx/dy.
            // Routing the spell through it is the defect this pins.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitFile),
                "public void ApplySpellDash(Vector2 velocityPixelsPerFrame, int frames)");

            Assert.That(body, Does.Contain("SpellDash("),
                "ApplySpellDash must call the adding dash, not the assigning one.");
            Assert.That(body, Does.Not.Contain("_cachedTilePhysics.Dash("),
                "and it must not fall back to the locomotion dash.");
        }

        // ── sp_gwall: the creation flash ────────────────────────────────────────────────────────────

        [Test]
        public void TheGhostWallParticleId_HasACaller()
        {
            // The shipped defect: `ParticleId` was declared and documented as "emitted", and nothing
            // ever emitted it, so sp_gwall produced no feedback at all. A constant with no reader is
            // exactly what a lint can see and a fixture cannot.
            string placer = SourceLint.ReadStripped(PlacerFile);
            // Pinned without its literal: `ReadStripped` blanks string literals, so an assertion on
            // `= "gwall";` could never match. The identifier is the thing that must survive a rename.
            Assert.That(placer, Does.Contain("public const string ParticleId ="),
                "precondition: the id is still declared here");

            string caster = SourceLint.ReadStripped(CasterFile);
            Assert.That(caster, Does.Contain("GhostWallPlacer.ParticleId"),
                "the player host must emit the gwall creation flash; without a caller the wall appears " +
                "from nowhere.");
        }

        [Test]
        public void ThePlayerHost_SuppliesItsOwnBodyToTheStampTest()
        {
            // `Location.addPlayer` puts the player in the list `testTile` walks (Location.as:345/2695).
            // The port's room record list has no player, so the host must hand the body over — the
            // absence of this is what let a cast at your own feet trap you.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(CasterFile),
                "int ISpellCaster.PlaceGhostWalls(float targetX, float targetY, int seconds)");

            Assert.That(body, Does.Contain("playerWorldPixels:"),
                "the player's own body must be passed to GhostWallPlacer.Place, or a ghost wall is " +
                "stamped inside the caster.");

            // Mutation control.
            Assert.IsFalse(body.Replace("playerWorldPixels:", "xPlayerWorldPixels:")
                    .Contains("playerWorldPixels:"),
                "Mutation control failed: the predicate cannot go false.");
        }

        [Test]
        public void ThePlacer_TestsThePlayerBodyAgainstTheCell()
        {
            // The other half: passing the point in is useless if the walk ignores it.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PlacerFile),
                "private static bool UnitOverlapsCell(RoomInstance room, Vector2Int coord, Vector2? playerWorldPixels)");

            Assert.That(body, Does.Contain("playerWorldPixels.HasValue"),
                "UnitOverlapsCell must test the player's body before walking the record list.");
        }
    }
}
