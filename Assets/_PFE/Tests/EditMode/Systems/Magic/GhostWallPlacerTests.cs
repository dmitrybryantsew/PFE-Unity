using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.Systems.Magic;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using UnityEngine;

namespace PFE.Tests.EditMode.Systems.Magic
{
    /// <summary>
    /// <c>sp_gwall</c>'s tile half: the three probes, the creation flash, the player clause and the two
    /// expiry paths.
    ///
    /// <para><b>Why these run offline.</b> <see cref="RoomInstance"/> is a plain class and
    /// <see cref="GhostWallPlacer"/> is static, so the whole stamp/sweep path is a pure function of a
    /// room and a point — no <c>MonoBehaviour</c>, no ECall. The two things that cannot be proved here
    /// are the ones that live on the hosts (<c>PlayerSpellCaster</c>/<c>NpcSpellHost</c> wiring the
    /// emitter), and they are pinned by source lint instead.</para>
    ///
    /// <para><b>The player clause is the regression these exist for.</b> AS3's <c>Location.addPlayer</c>
    /// pushes the player into the very list <c>testTile</c> walks (<c>Location.as:345</c>, <c>:2695</c>),
    /// so the oracle refuses a ghost wall stamped inside the caster. The port's
    /// <c>RoomInstance.units</c> has no player in it, and a cast at your own feet therefore used to
    /// stamp solid cells onto LittlePip and trap them inside.</para>
    /// </summary>
    [TestFixture]
    public sealed class GhostWallPlacerTests
    {
        private const int Size = 10;

        /// <summary>The cell the tests aim at, and the three rows the probes reach.</summary>
        private static readonly Vector2Int Aim = new Vector2Int(5, 5);

        [Test]
        public void ACastWithNothingInTheWay_StampsAllThreeProbes()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);

            int placed = GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 3);

            Assert.That(placed, Is.EqualTo(3), "`gwall(cx, cy-40)`, `(cx, cy)`, `(cx, cy+40)`.");
            foreach (int dy in new[] { -1, 0, 1 })
            {
                TileData tile = room.GetTileAtCoord(new Vector2Int(Aim.x, Aim.y + dy));
                Assert.That(tile.ghostWallSeconds, Is.EqualTo(3f),
                    $"row {Aim.y + dy} must carry the ghost flag");
                Assert.That(tile.BlocksMovement, Is.True, "a ghost wall blocks movement");
                Assert.That(tile.physicsType, Is.EqualTo(TilePhysicsType.Air),
                    "and stays `Air`, so bullets, props and line of sight pass through");
            }
        }

        [Test]
        public void ACastIntoThePlayersBody_RefusesThatProbeOnly()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);

            // Standing on the cell's bottom edge, so the nominal one-cell body covers exactly Aim and
            // not the row above it. A centre-anchored body would straddle two cells and make the count
            // ambiguous.
            Vector2 playerFeet = WorldCoordinates.TileToPixel(Aim);

            int placed = GhostWallPlacer.Place(
                room, CentreOf(room, Aim), seconds: 3, onProbe: null, playerWorldPixels: playerFeet);

            Assert.That(placed, Is.EqualTo(2), "the cell the player stands in must be refused");
            Assert.That(room.GetTileAtCoord(Aim).ghostWallSeconds, Is.Zero,
                "a wall inside the player's body would trap them");
        }

        /// <summary>
        /// The control for the test above: the same cast with no player body supplied stamps all three.
        /// Without this, a <see cref="GhostWallPlacer.Place"/> that refused everything would pass.
        /// </summary>
        [Test]
        public void TheSameCastWithoutAPlayerBody_StampsAllThree()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);

            int placed = GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 3);

            Assert.That(placed, Is.EqualTo(3));
        }

        [Test]
        public void TheCreationFlash_FiresForEveryProbe_IncludingRefusedOnes()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);
            var flashes = new List<Vector2>();

            int placed = GhostWallPlacer.Place(
                room, CentreOf(room, Aim), seconds: 3,
                onProbe: flashes.Add,
                playerWorldPixels: WorldCoordinates.TileToPixel(Aim));

            // `gwall()` puts `Emitter.emit` AFTER its `if(testTile)` (`Spell.as:451-455`), so a refused
            // probe still flashes: three flashes, two walls.
            Assert.That(placed, Is.EqualTo(2));
            Assert.That(flashes.Count, Is.EqualTo(3),
                "the oracle emits once per probe, stamped or not");
        }

        [Test]
        public void TheFlashLandsOnTheCellCentreInWorldPixels()
        {
            // Land (1,0) so the origin is non-zero: a centre computed in room-local pixels would come
            // out one room-width short and the particle would appear in the neighbouring land.
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size, landX: 1);
            var flashes = new List<Vector2>();

            GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 3, onProbe: flashes.Add);

            Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
            Assert.That(origin.x, Is.Not.Zero, "precondition: the room is not at land (0,0)");

            Assert.That(flashes.Count, Is.EqualTo(3));
            // Offsets are { +1, 0, -1 } in row order, so the first flash is the row above.
            Assert.That(flashes[0], Is.EqualTo(origin + new Vector2(
                (Aim.x + 0.5f) * WorldConstants.TILE_SIZE,
                (Aim.y + 1 + 0.5f) * WorldConstants.TILE_SIZE)));
        }

        [Test]
        public void ASolidTile_IsRefused()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);
            room.GetTileAtCoord(Aim).physicsType = TilePhysicsType.Wall;

            int placed = GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 3);

            Assert.That(placed, Is.EqualTo(2), "`testTile` refuses `phis > 0`");
            Assert.That(room.GetTileAtCoord(Aim).ghostWallSeconds, Is.Zero);
        }

        [Test]
        public void Sweep_ClearsAWallWhenItsTimerRunsOut_AndNotBefore()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);
            GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 1);

            Assert.That(GhostWallPlacer.Sweep(room, 0.6f), Is.Zero, "still alive at 0.6 s");
            Assert.That(room.GetTileAtCoord(Aim).ghostWallSeconds, Is.EqualTo(0.4f).Within(1e-4f));
            Assert.That(room.GetTileAtCoord(Aim).BlocksMovement, Is.True);

            Assert.That(GhostWallPlacer.Sweep(room, 0.5f), Is.EqualTo(3), "all three expire at 1 s");
            Assert.That(room.GetTileAtCoord(Aim).BlocksMovement, Is.False);
            Assert.That(room.GetTileAtCoord(Aim).ghostWallSeconds, Is.Zero,
                "the flag must be cleared, not left negative");
        }

        [Test]
        public void ClearAll_DropsEveryWallInTheRoom()
        {
            RoomInstance room = SyntheticRoomBuilder.BuildEmpty(Size, Size);
            GhostWallPlacer.Place(room, CentreOf(room, Aim), seconds: 30);

            Assert.That(GhostWallPlacer.ClearAll(room), Is.EqualTo(3));
            Assert.That(GhostWallPlacer.Sweep(room, 1f), Is.Zero, "nothing left to age");
        }

        /// <summary>The world-pixel centre of a cell — what a caster aims with.</summary>
        private static Vector2 CentreOf(RoomInstance room, Vector2Int cell)
            => WorldCoordinates.RoomOriginPixel(room) + new Vector2(
                (cell.x + 0.5f) * WorldConstants.TILE_SIZE,
                (cell.y + 0.5f) * WorldConstants.TILE_SIZE);
    }
}
