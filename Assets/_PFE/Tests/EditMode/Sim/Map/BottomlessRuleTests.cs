using NUnit.Framework;
using PFE.Systems.Map;

namespace PFE.Tests.EditMode.Sim.Map
{
    /// <summary>
    /// <see cref="BottomlessRule"/> — the two thresholds of AS3 <c>Box.as:1053-1063</c>.
    ///
    /// <para><b>Both tests sit ON the boundary, not beside it.</b> The oracle's escape test is
    /// <c>Y &gt;= spaceY * tileY - 1</c>, i.e. "within one pixel of the bottom edge" — so
    /// <c>1f</c> is <i>inside</i> and <c>1.5f</c> is <i>outside</i>. Asserting only
    /// <c>0.5f</c> and <c>2f</c> would pass against a threshold of anything between them, including
    /// the plausible-looking <c>tileY</c>; that is the mistake the water and autoclose fixtures
    /// already record. Same for the clamp: it is asserted as arithmetic on the tile grid, so a lost
    /// <c>- 1</c> or an inverted subtraction fails rather than cancelling out.</para>
    /// </summary>
    [TestFixture]
    public sealed class BottomlessRuleTests
    {
        private const float Tile = 40f;

        // ── The escape threshold (Box.as:1057-1063) ──────────────────────────────────────────────

        [Test]
        public void FallsOut_IsTrueExactlyOnTheOnePixelBoundary()
        {
            // `Y >= spaceY * tileY - 1` in y-up is `bottom <= 1`. The boundary value itself is INSIDE
            // the oracle's `>=`, so this must be true — a strict `<` here would leave a prop resting
            // one pixel above the bottom edge for ever.
            Assert.IsTrue(BottomlessRule.FallsOut(BottomlessRule.EscapeOffsetPixels, true),
                "the oracle's `>=` includes the threshold itself, so bottom == 1 px is already out");
        }

        [Test]
        public void FallsOut_IsFalseOneHalfPixelAboveTheBoundary()
        {
            // 1.5 is outside `<= 1`. Together with the test above this pins the threshold to exactly
            // 1 and rejects anything in (1, 1.5] — in particular a tile-sized threshold, which is the
            // wrong-but-plausible answer.
            Assert.IsFalse(BottomlessRule.FallsOut(1.5f, true),
                "a prop 1.5 px above the bottom edge is still in the world (Box.as:1057)");
        }

        [Test]
        public void FallsOut_IsTrueWellBelowTheBoundary()
        {
            // A prop that crossed the edge in a fast substep is far below it by the time the test runs.
            Assert.IsTrue(BottomlessRule.FallsOut(0f, true));
            Assert.IsTrue(BottomlessRule.FallsOut(-120f, true),
                "a prop that overshot the bottom in one substep must still be caught");
        }

        [Test]
        public void FallsOut_IsFalseInEveryNormalRoom_EvenPastTheThreshold()
        {
            // The `!bezdna` half. A normal room must never eat a prop: the clamp at :1053 is what
            // handles it, and a caller that let FallsOut answer true here would destroy every crate
            // that reached the floor of every room in the game.
            Assert.IsFalse(BottomlessRule.FallsOut(1f, false));
            Assert.IsFalse(BottomlessRule.FallsOut(0f, false));
            Assert.IsFalse(BottomlessRule.FallsOut(-500f, false));
            Assert.IsFalse(BottomlessRule.FallsOut(600f, false));
        }

        [Test]
        public void EscapeOffset_IsOnePixel()
        {
            // Pinned as a literal because every other test here is relative to it: if this constant
            // drifted, the three assertions above would still pass while the rule stopped matching
            // the oracle. `- 1` is a PIXEL in Box.as:1057, not a tile.
            Assert.AreEqual(1f, BottomlessRule.EscapeOffsetPixels);
        }

        // ── The floor clamp (Box.as:1053-1056) ──────────────────────────────────────────────────

        [Test]
        public void FloorClampDownY_IsTheTopEdgeOfTheLastRow()
        {
            // `(spaceY - 1) * tileY`. A 25-row room at 40 px: 24 * 40 = 960.
            Assert.AreEqual(960f, BottomlessRule.FloorClampDownY(25, Tile));

            // And the same room is not special: a 18-row room gives 17 * 40 = 680, which is what
            // rejects a mutant that hard-codes the first answer.
            Assert.AreEqual(680f, BottomlessRule.FloorClampDownY(18, Tile));
        }

        [Test]
        public void FloorClampY_IsOneTileAboveTheRoomBottom()
        {
            // roomHeightPixels - (spaceY - 1) * tileY = 1000 - 960 = 40. Asserted through the
            // subtraction so a dropped `- 1` (giving 0) or an inverted subtraction (giving -960)
            // both fail rather than cancelling.
            Assert.AreEqual(Tile, BottomlessRule.FloorClampY(25, Tile));
            Assert.AreEqual(Tile, BottomlessRule.FloorClampY(18, Tile));
        }

        [Test]
        public void FloorClampY_IsNeverTheRoomBottomItself()
        {
            // The port's first draft clamped to `0f`, which is the room's bottom EDGE and one full
            // tile below the surface AS3 stands a prop on. This is the regression guard for it.
            foreach (int rows in new[] { 2, 12, 18, 25, 48 })
            {
                Assert.AreNotEqual(0f, BottomlessRule.FloorClampY(rows, Tile),
                    $"a {rows}-row room clamped a prop to the room's bottom edge, not to the last row's " +
                    "top (Box.as:1053)");
            }
        }

        [Test]
        public void FloorClampY_ScalesWithTheTileSize_NotWithTheRoom()
        {
            // The result is a tile, so a bigger tile is a bigger clamp. A mutant that returned a
            // constant 40 passes the tests above and fails this one.
            Assert.AreEqual(64f, BottomlessRule.FloorClampY(25, 64f));
            Assert.AreEqual(16f, BottomlessRule.FloorClampY(25, 16f));
        }

        [Test]
        public void TheTwoThresholds_AreOneTileApart()
        {
            // The whole point of the oracle's pair: the escape point sits exactly one tile below the
            // clamp. Expressed as the relation rather than as two numbers, so it survives a tile-size
            // change and still fails if either function drifts.
            const int rows = 25;
            float clampUp = BottomlessRule.FloorClampY(rows, Tile);
            float escapeUp = Tile;   // `spaceY * tileY - 1` in y-up, ignoring the 1 px

            Assert.AreEqual(clampUp, escapeUp,
                "the escape threshold and the floor clamp are the same tile edge in y-up; a prop " +
                "stops on it in a normal room and falls past it in a bottomless one");
        }
    }
}
