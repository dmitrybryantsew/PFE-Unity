using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.LowLevelPhysics2D;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Tests.EditMode.Systems.Map.TileCollision;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Physics
{
    /// <summary>
    /// Stage B0: verify the production <see cref="RoomChainGeometry"/> builds valid chains from
    /// <see cref="ITileQueryService"/> and that the resulting world has the expected body/shape
    /// counts.
    ///
    /// <para>These are geometry-build tests, not physics-behaviour tests — the point is that the
    /// chain builder stays a pure function of the tile query service and does not drift.</para>
    ///
    /// <para><b>World hygiene.</b> These tests create raw <see cref="PhysicsWorld"/> instances
    /// rather than going through the spike's <c>Llp2d</c> helper, because the point is to exercise
    /// the production type directly. That means each test destroys its own world in a
    /// <c>finally</c> block: <c>PhysicsConstants.MaxWorlds</c> caps concurrency, so a leak would
    /// eventually fail for a reason unrelated to anything under test.</para>
    /// </summary>
    [TestFixture]
    public class RoomChainGeometryTests
    {
        [Test]
        public void Build_EmptyRoom_CreatesNoChains()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                Assert.AreEqual(0, world.counters.shapeCount,
                    "An empty room must produce zero chain shapes.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        [Test]
        public void Build_SingleWallTile_CreatesTopAndSideChains()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                room.tiles[1, 1] = MakeTile(1, 1, TilePhysicsType.Wall);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                // One wall tile exposed on all four sides in an empty room:
                // top surface (horizontal), bottom surface (horizontal), left face, right face.
                // That's 4 chains, but the bottom surface is also exposed.
                Assert.Greater(world.counters.shapeCount, 0,
                    "A single wall tile must produce at least one chain shape.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        [Test]
        public void Build_SlopeTile_ProducesNoChain_BecauseASlopeDoesNotOcclude()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                room.tiles[1, 1] = MakeSlopeTile(1, 1, slopeType: 1); // /
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                // AS3's bullet test is `_loc3_.phis == 1 || _loc3_.phis == 2` and nothing else
                // (weapon/Bullet.as:476): `diagon`, `shelf` and `stair` are never consulted, and a
                // diagon form carries phis = 0. A slope is a walkable ramp, not an occluder, so it
                // contributes NO surface.
                //
                // This test used to assert the opposite — it pinned Stage B's deferral, "emit the slope
                // tile's tile-top surface, not a diagonal, until orientation lands in the seam". That
                // deferral is gone, and not because orientation arrived: a flat ledge at the cell top is
                // not a partial answer but a wrong one, and it stopped bullets in mid-air above every
                // slope. Slope diagonals are still not emitted, and now never will be by this builder,
                // because nothing should collide with a slope.
                Assert.AreEqual(0, world.counters.shapeCount,
                    "A slope tile must produce no chain shape. A non-zero count means the builder " +
                    "treats TileQueryFlags.Slope as an occluder, and bullets will stop in mid-air " +
                    "above every slope.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        [Test]
        public void Build_SolidTileBesideASlope_StillEmitsTheFacingSurface()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                room.tiles[0, 1] = MakeTile(0, 1, TilePhysicsType.Wall);
                room.tiles[1, 1] = MakeSlopeTile(1, 1, slopeType: 1);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                // The complement of the test above, and the reason that one cannot be satisfied by a
                // builder that simply emits nothing: dropping non-occluders from the geometry must not
                // drop the SOLID tiles beside them. The wall at (0,1) has a slope on its right, so the
                // slope must not count as occluding it — its right face belongs at local x = 1 tile =
                // 0.4 units, spanning y 0.4..0.8 units. If exposure used a wider predicate than the
                // geometry, that face would be missing and a bullet could enter the wall from the side.
                Assert.IsTrue(OverlapsChain(world, new Vector2(0.4f, 0.6f)),
                    "The wall's right face must be emitted: a slope is not an occluder, so it cannot " +
                    "hide the face of the solid tile next to it.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        [Test]
        public void Build_MixedGeometryFromAscii_MatchesExpectedChainCount()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(MixedRoom);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                int shapes = world.counters.shapeCount;

                // One static body + however many chain segments.
                Assert.AreEqual(1, world.counters.bodyCount,
                    "Exactly one static body should own all chains.");
                Assert.GreaterOrEqual(shapes, 4,
                    "Border walls alone should produce at least 4 chain shapes.");
            }
            finally
            {
                world.Destroy(0);
            }

            // The room's `=` row, `H` column and two `/` tiles are catwalk, ladder and slope forms —
            // all phis = 0, so none is an occluder and none contributes geometry. Blanking them to air
            // must therefore leave the shape count identical, which pins that without hardcoding a
            // number and is what the test's name promises.
            int mixedShapes      = ShapesFor(SyntheticRoomBuilder.BuildFromAscii(MixedRoom));
            int borderOnlyShapes = ShapesFor(SyntheticRoomBuilder.BuildFromAscii(BorderOnlyRoom));

            Assert.AreEqual(borderOnlyShapes, mixedShapes,
                "The catwalk, ladder and slope tiles must contribute no chains: the room's geometry " +
                "is its border walls alone. A difference means one of those flags is being treated " +
                "as an occluder.");
        }

        [Test]
        public void Build_Twice_DoesNotAccumulateChains()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(8, 6);
                for (int x = 1; x < 7; x++)
                    room.tiles[x, 1] = MakeTile(x, 1, TilePhysicsType.Wall);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();
                int afterFirst = world.counters.shapeCount;
                int chainsFirst = geometry.ChainCount;

                geometry.Build();
                int afterSecond = world.counters.shapeCount;

                Assert.Greater(afterFirst, 0, "The first build must produce shapes.");
                Assert.AreEqual(afterFirst, afterSecond,
                    "A rebuild must replace chains, not accumulate them. Chain segments cannot be " +
                    "destroyed through PhysicsShape.Destroy, so this is the test that proves " +
                    "PhysicsChain.Destroy is actually being used.");
                Assert.AreEqual(chainsFirst, geometry.ChainCount,
                    "The reported chain count must describe the current build, not the total ever built.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        [Test]
        public void Destroy_ReleasesChainsAndBody()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                room.tiles[1, 1] = MakeTile(1, 1, TilePhysicsType.Wall);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                Assert.Greater(world.counters.shapeCount, 0, "Precondition: something was built.");
                Assert.AreEqual(1, world.counters.bodyCount, "Precondition: one static body.");

                geometry.Destroy();

                Assert.AreEqual(0, world.counters.shapeCount,
                    "Destroy must release every chain segment.");
                Assert.AreEqual(0, world.counters.bodyCount,
                    "Destroy must release the static body too.");

                // Idempotence: a second Destroy on an already-destroyed geometry must not throw.
                Assert.DoesNotThrow(() => geometry.Destroy());
            }
            finally
            {
                world.Destroy(0);
            }
        }

        /// <summary>
        /// A short run's <b>ends</b> must be collidable, not just its middle.
        ///
        /// <para>Box2D gives an open chain no collision on its first and final edge (<i>"An open
        /// chain has no collision on the first and final edge"</i>, shipped XML docs for
        /// <c>PhysicsChain</c>). The builder's subdivision minimum is four vertices, so a naive
        /// single-tile run keeps exactly one live edge — the middle third of the tile — and a
        /// projectile would pass through the outer two thirds of every short surface. This test pins
        /// the lead-in/lead-out that makes the whole surface live.</para>
        /// </summary>
        [Test]
        public void Build_ShortRun_WholeSurfaceIsCollidableIncludingItsEnds()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                room.tiles[1, 1] = MakeTile(1, 1, TilePhysicsType.Wall);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                // The tile's top surface runs along y = 2 tiles = 0.8 units, x from 1 tile (0.4) to
                // 2 tiles (0.8). Probe the last third, which the un-extended build left inert: the
                // subdivision puts the live edge at x in [0.5333, 0.6667], so x = 0.75 is inside the
                // surface but outside the only live edge.
                Assert.IsTrue(OverlapsChain(world, new Vector2(0.75f, 0.8f)),
                    "A probe on the last third of a one-tile top surface must overlap the chain. If " +
                    "this fails, the run's end edges are the ones Box2D discards and the lead-out is " +
                    "missing — a projectile would pass through the end of every surface.");

                // The middle must stay live too, so the assertion above cannot be satisfied by a
                // chain that simply covers everything.
                Assert.IsTrue(OverlapsChain(world, new Vector2(0.6f, 0.8f)),
                    "A probe on the middle of the surface must overlap the chain.");

                // And the chain must still be a one-dimensional surface, not a filled box: a probe
                // well clear of it must miss.
                Assert.IsFalse(OverlapsChain(world, new Vector2(0.6f, 1.6f)),
                    "A probe clear of the surface must not overlap it, so the chain is still a " +
                    "surface rather than a volume.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        /// <summary>
        /// Chains must be emitted in <b>world</b> space, not room-local space.
        ///
        /// <para><see cref="ITileQueryService"/> is a world-pixel seam, so a builder that converts
        /// room-local tile indices straight to units silently puts the mirror of every room except the
        /// one at land position (0,0) in the wrong place — displaced by one room width per land step.
        /// The debug overlay makes that obvious in play, but no test here could see it, because every
        /// other fixture in this file builds a room with the default <c>landPosition</c> of (0,0) and
        /// a zero origin makes the two coordinate spaces identical. This one does not.</para>
        /// </summary>
        [Test]
        public void Build_RoomAwayFromOrigin_ChainsAreInWorldSpace()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(4, 4);
                // One land step right. The origin formula uses the canonical room size
                // (WorldConstants.ROOM_WIDTH), not this 4x4 fixture's width, so the origin is
                // 1 * 48 tiles * 40 px = 1920 px = 19.2 units.
                room.landPosition = new Vector3Int(1, 0, 0);
                room.tiles[1, 1] = MakeTile(1, 1, TilePhysicsType.Wall);

                ITileQueryService query = new UnifiedTileQueryService(room);
                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                // Tile (1,1)'s top surface is local x in [1,2] tiles = [40,80] px at local y = 2
                // tiles = 80 px. Shifted by the origin that is world x in [19.6, 20.0] units at
                // y = 0.8 units, so a probe at 19.8 units sits mid-surface.
                Assert.IsTrue(OverlapsChain(world, new Vector2(19.8f, 0.8f)),
                    "The chain must be built at the room's WORLD position: tile (1,1)'s top surface " +
                    "belongs at world x 19.6..20.0 units for a room at land position (1,0). If this " +
                    "fails, the builder ignored ITileQueryService.OriginPixel and the whole mirror " +
                    "is sitting at the world origin instead of on the room.");

                // The un-offset position must stay empty, so the assertion above cannot be satisfied
                // by geometry emitted twice.
                Assert.IsFalse(OverlapsChain(world, new Vector2(0.6f, 0.8f)),
                    "Nothing may be emitted at the room-local position. That is exactly where a " +
                    "builder which ignored the room origin would put it, and it lies inside a " +
                    "different room.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        /// <summary>
        /// A raised tile is solid only up to <c>TileData.GetBounds().yMax</c> — AS3
        /// <c>Tile.setZForm</c> writes <c>phY1 = (Y + zForm/4) * tileY</c> and leaves <c>phY2</c> at
        /// the cell bottom (<c>loc/Tile.as:281-297</c>). For <c>heightLevel = 2</c>, tile (1,0)'s
        /// solid box is <c>x ∈ [40, 80] px, y ∈ [0, 20] px</c> and the upper half of its cell is air.
        /// A bullet through that air must pass; one through the solid half must hit.
        /// </summary>
        [Test]
        public void TrySweep_RaisedTile_UpperEmptyHalfPasses_LowerSolidHalfHits()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                RoomInstance room = BuildEmptyRoom(8, 4);
                room.tiles[1, 0] = MakeRaisedTile(1, 0, TilePhysicsType.Wall, heightLevel: 2);
                ITileQueryService query = new UnifiedTileQueryService(room);

                var geometry = new RoomChainGeometry(query, world);
                geometry.Build();

                bool upperHit = geometry.TrySweep(
                    fromPx: new Vector2(25f, 32f),
                    deltaPx: new Vector2(70f, 0f),
                    sizePx: new Vector2(8f, 8f),
                    facing: Vector2.right,
                    out Vector2 upperContact,
                    out Vector2 upperNormal);

                Assert.IsFalse(upperHit,
                    $"A bullet crossing the empty upper half of a heightLevel=2 tile (y=32 px; " +
                    $"solid only up to 20 px) must pass cleanly. Got contact at {upperContact} px " +
                    $"with normal {upperNormal}.");

                bool lowerHit = geometry.TrySweep(
                    fromPx: new Vector2(25f, 10f),
                    deltaPx: new Vector2(70f, 0f),
                    sizePx: new Vector2(8f, 8f),
                    facing: Vector2.right,
                    out _,
                    out _);

                Assert.IsTrue(lowerHit,
                    "A bullet through the lower solid half (y=10 px) of the raised tile must hit.");

                bool topHit = geometry.TrySweep(
                    fromPx: new Vector2(60f, 60f),
                    deltaPx: new Vector2(0f, -50f),
                    sizePx: new Vector2(8f, 8f),
                    facing: Vector2.down,
                    out Vector2 topContact,
                    out _);

                Assert.IsTrue(topHit, "A vertical sweep onto the raised tile must hit its top.");
                Assert.AreEqual(20f, topContact.y, 1.5f,
                    $"The raised tile's top surface is y=20 px (heightLevel=2 drops a 40 px cell by " +
                    $"20 px); the contact must be reported there, not at the old cell top 40 px. " +
                    $"Got y={topContact.y:F2} px.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        /// <summary>
        /// The same query the Stage B1 dual-run harness uses, so this geometry test and the
        /// projectile comparison cannot drift apart: an 8x8 px box — the AS3 bullet size class —
        /// tested with the exact-geometry polygon query rather than the AABB one, because a chain
        /// segment is zero-thickness and its AABB is not its shape.
        /// </summary>
        private static bool OverlapsChain(PhysicsWorld world, Vector2 centreUnits)
        {
            PolygonGeometry box = PolygonGeometry.CreateBox(
                new Vector2(0.08f, 0.08f),
                0f,
                new PhysicsTransform(centreUnits, PhysicsRotate.identity),
                false);

            return world.TestOverlapGeometry(box, new PhysicsQuery.QueryFilter());
        }

        // ── Fixtures ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A room whose only solids are its border walls: the <c>=</c> row is a catwalk, the <c>H</c>
        /// column a ladder and the two <c>/</c> tiles slopes. Kept as a field so
        /// <c>Build_MixedGeometryFromAscii_MatchesExpectedChainCount</c> can build the same room twice.
        /// </summary>
        private static readonly string[] MixedRoom =
        {
            "################",
            "#..............#",
            "#....====......#",
            "#....H.........#",
            "#....H..../....#",
            "#....H.../.....#",
            "################"
        };

        /// <summary>
        /// <see cref="MixedRoom"/> with the catwalk, ladder and slope tiles blanked to air — the
        /// control the test above compares against.
        /// </summary>
        private static readonly string[] BorderOnlyRoom =
        {
            "################",
            "#..............#",
            "#..............#",
            "#..............#",
            "#..............#",
            "#..............#",
            "################"
        };

        [Test]
        public void TrySweep_TwoMirroredRoomsInSameWorld_IgnoresInitialOverlapWithOtherRoomsChains()
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                // Room A has a solid wall at tile (1, 1) -> x in [40..80], y in [40..80].
                RoomInstance roomA = BuildEmptyRoom(8, 4);
                roomA.tiles[1, 1] = MakeTile(1, 1, TilePhysicsType.Wall);

                // Room B shares the same PhysicsWorld and has a solid wall at tile (3, 2) -> x in [120..160], y in [80..120].
                RoomInstance roomB = BuildEmptyRoom(8, 4);
                roomB.tiles[3, 2] = MakeTile(3, 2, TilePhysicsType.Wall);

                var geomA = new RoomChainGeometry(new UnifiedTileQueryService(roomA), world);
                var geomB = new RoomChainGeometry(new UnifiedTileQueryService(roomB), world);
                geomA.Build();
                geomB.Build();

                // Horizontal 93x6 capsule at (125, 100) facing right:
                // - Reach = 46.5 px -> NearOwnGeometry probe [78.5..171.5] x [53.5..146.5] overlaps
                //   Room A's chain AABB [40..80] x [40..80].
                // - The capsule itself spans y in [97..103], clear of Room A's wall (y <= 80),
                //   while directly overlapping Room B's left wall face at x = 120, y in [80..120].
                bool hitRoomA = geomA.TrySweep(
                    fromPx: new Vector2(125f, 100f),
                    deltaPx: Vector2.zero,
                    sizePx: new Vector2(93f, 6f),
                    facing: Vector2.right,
                    out _,
                    out _);

                bool hitRoomB = geomB.TrySweep(
                    fromPx: new Vector2(125f, 100f),
                    deltaPx: Vector2.zero,
                    sizePx: new Vector2(93f, 6f),
                    facing: Vector2.right,
                    out _,
                    out _);

                Assert.IsTrue(hitRoomB, "Precondition: capsule genuinely overlaps room B's own wall.");
                Assert.IsFalse(hitRoomA,
                    "Room A must not report an initial overlap when the capsule overlaps only room B's chains.");
            }
            finally
            {
                world.Destroy(0);
            }
        }

        /// <summary>
        /// Shape count for a room, in its own world. Lets two rooms' geometry be compared without
        /// hardcoding a count, and without two <see cref="RoomChainGeometry"/> instances sharing one
        /// world.
        /// </summary>
        private static int ShapesFor(RoomInstance room)
        {
            PhysicsWorld world = CreateWorld();
            try
            {
                var geometry = new RoomChainGeometry(new UnifiedTileQueryService(room), world);
                geometry.Build();
                return world.counters.shapeCount;
            }
            finally
            {
                world.Destroy(0);
            }
        }

        private static PhysicsWorld CreateWorld()
        {
            PhysicsWorldDefinition def = PhysicsWorldDefinition.defaultDefinition;
            def.simulateType = PhysicsWorld.SimulationType.Script;
            def.simulationWorkers = 1;
            def.gravity = Vector2.zero;
            return PhysicsWorld.Create(def);
        }

        private static RoomInstance BuildEmptyRoom(int width, int height)
        {
            var room = new RoomInstance
            {
                width = width,
                height = height,
                tiles = new TileData[width, height]
            };
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                    room.tiles[x, y] = MakeTile(x, y, TilePhysicsType.Air);
            return room;
        }

        private static TileData MakeTile(int x, int y, TilePhysicsType type)
        {
            return new TileData
            {
                gridPosition = new Vector2Int(x, y),
                physicsType = type
            };
        }

        private static TileData MakeSlopeTile(int x, int y, int slopeType)
        {
            return new TileData
            {
                gridPosition = new Vector2Int(x, y),
                physicsType = TilePhysicsType.Stair,
                slopeType = slopeType
            };
        }

        private static TileData MakeRaisedTile(int x, int y, TilePhysicsType type, int heightLevel)
        {
            TileData tile = MakeTile(x, y, type);
            tile.heightLevel = heightLevel;
            return tile;
        }
    }

    /// <summary>
    /// Offline tests for <see cref="RoomChainRunRules"/> — the pure run extraction behind
    /// <see cref="RoomChainGeometry"/>, including raised tiles (<c>heightLevel</c> / AS3
    /// <c>zForm</c>). No Box2D types are touched here, so these run in the offline harness.
    /// </summary>
    [TestFixture]
    public class RoomChainRunRulesTests
    {
        [Test]
        public void HeightLevelZero_RunsMatchTheIntegerGrid()
        {
            const int w = 5, h = 4;
            TileData[,] tiles = Grid(w, h);
            tiles[1, 0] = Wall(1, 0, 0);
            tiles[1, 1] = Wall(1, 1, 0);
            tiles[2, 0] = Wall(2, 0, 0);

            List<ChainRun> up = Horizontal(tiles, w, h, facingUp: true);
            Assert.AreEqual(2, up.Count);
            AssertRun(up[0], 2f, 1f, 3f, 1f);
            AssertRun(up[1], 1f, 2f, 2f, 2f);

            List<ChainRun> down = Horizontal(tiles, w, h, facingUp: false);
            Assert.AreEqual(1, down.Count);
            AssertRun(down[0], 1f, 0f, 3f, 0f);

            List<ChainRun> left = Vertical(tiles, w, h, leftSide: true);
            Assert.AreEqual(1, left.Count);
            AssertRun(left[0], 1f, 0f, 1f, 2f);

            List<ChainRun> right = Vertical(tiles, w, h, leftSide: false);
            Assert.AreEqual(2, right.Count);
            AssertRun(right[0], 2f, 1f, 2f, 2f);
            AssertRun(right[1], 3f, 0f, 3f, 1f);
        }

        [TestCase(1, 0.75f)]
        [TestCase(2, 0.5f)]
        [TestCase(3, 0.25f)]
        public void SingleRaisedTile_TopAndSidesUseHeightScale(int heightLevel, float expectedScale)
        {
            const int w = 3, h = 3;
            TileData[,] tiles = Grid(w, h);
            tiles[1, 1] = Wall(1, 1, heightLevel);

            Assert.AreEqual(expectedScale, tiles[1, 1].HeightScale, 1e-6f,
                "TileData.HeightScale is 1 - heightLevel/4 (Tile.setZForm / 4, loc/Tile.as:292).");
            Assert.AreEqual(expectedScale, RoomChainRunRules.HeightScale(heightLevel), 1e-6f);

            List<ChainRun> up = Horizontal(tiles, w, h, facingUp: true);
            Assert.AreEqual(1, up.Count);
            AssertRun(up[0], 1f, 1f + expectedScale, 2f, 1f + expectedScale);

            List<ChainRun> down = Horizontal(tiles, w, h, facingUp: false);
            Assert.AreEqual(1, down.Count);
            AssertRun(down[0], 1f, 1f, 2f, 1f);

            List<ChainRun> left = Vertical(tiles, w, h, leftSide: true);
            Assert.AreEqual(1, left.Count);
            AssertRun(left[0], 1f, 1f, 1f, 1f + expectedScale);

            List<ChainRun> right = Vertical(tiles, w, h, leftSide: false);
            Assert.AreEqual(1, right.Count);
            AssertRun(right[0], 2f, 1f, 2f, 1f + expectedScale);
        }

        [Test]
        public void SolidTileAboveRaisedTile_ExposesUndersideAtCellBoundary()
        {
            const int w = 3, h = 4;
            TileData[,] raised = Grid(w, h);
            raised[1, 1] = Wall(1, 1, heightLevel: 2); // solid [1, 1.5]
            raised[1, 2] = Wall(1, 2, heightLevel: 0); // solid [2, 3]

            List<ChainRun> down = Horizontal(raised, w, h, facingUp: false);
            Assert.AreEqual(2, down.Count,
                "Both the raised tile's bottom (y=1) and the tile above it's underside (y=2) are exposed.");
            AssertRun(down[0], 1f, 1f, 2f, 1f);
            AssertRun(down[1], 1f, 2f, 2f, 2f);

            TileData[,] flush = Grid(w, h);
            flush[1, 1] = Wall(1, 1, heightLevel: 0);
            flush[1, 2] = Wall(1, 2, heightLevel: 0);

            List<ChainRun> flushDown = Horizontal(flush, w, h, facingUp: false);
            Assert.AreEqual(1, flushDown.Count,
                "With a full-height tile below, the tile above's underside is occluded.");
            AssertRun(flushDown[0], 1f, 1f, 2f, 1f);
        }

        [Test]
        public void AdjacentFullWall_NextToRaisedStep_ExposesUpperHalfOnFullWall()
        {
            const int w = 4, h = 3;
            TileData[,] tiles = Grid(w, h);
            tiles[1, 1] = Wall(1, 1, heightLevel: 0);
            tiles[2, 1] = Wall(2, 1, heightLevel: 2); // solid [1, 1.5]

            List<ChainRun> right = Vertical(tiles, w, h, leftSide: false);
            Assert.AreEqual(2, right.Count);
            AssertRun(right[0], 2f, 1.5f, 2f, 2f);
            AssertRun(right[1], 3f, 1f, 3f, 1.5f);

            List<ChainRun> left = Vertical(tiles, w, h, leftSide: true);
            Assert.AreEqual(1, left.Count,
                "The step's left face is occluded by the taller wall; only the wall's left face remains.");
            AssertRun(left[0], 1f, 1f, 1f, 2f);
        }

        [Test]
        public void HorizontalRuns_SplitWhenHeightLevelChanges_AndMergeWhenEqual()
        {
            const int w = 4, h = 3;

            TileData[,] same = Grid(w, h);
            same[1, 1] = Wall(1, 1, 2);
            same[2, 1] = Wall(2, 1, 2);
            List<ChainRun> sameUp = Horizontal(same, w, h, facingUp: true);
            Assert.AreEqual(1, sameUp.Count, "Two tiles of equal height merge into one run.");
            AssertRun(sameUp[0], 1f, 1.5f, 3f, 1.5f);

            TileData[,] stepped = Grid(w, h);
            stepped[1, 1] = Wall(1, 1, 1); // top 1.75
            stepped[2, 1] = Wall(2, 1, 2); // top 1.5
            List<ChainRun> steppedUp = Horizontal(stepped, w, h, facingUp: true);
            Assert.AreEqual(2, steppedUp.Count, "A height change splits the horizontal run.");
            AssertRun(steppedUp[0], 1f, 1.75f, 2f, 1.75f);
            AssertRun(steppedUp[1], 2f, 1.5f, 3f, 1.5f);
        }

        // ── BUL-09: incremental strip dependency + per-strip incremental rebuild ─────────────

        [Test]
        public void ComputeAffectedStrips_InteriorSingleTile_MatchesExactNeighborDependencies()
        {
            AffectedStripRanges r = RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(2, 2, 1, 1));

            Assert.IsFalse(r.IsEmpty);
            Assert.AreEqual(1, r.UpMin);    Assert.AreEqual(2, r.UpMax);
            Assert.AreEqual(2, r.DownMin);  Assert.AreEqual(3, r.DownMax);
            Assert.AreEqual(2, r.LeftMin);  Assert.AreEqual(3, r.LeftMax);
            Assert.AreEqual(1, r.RightMin); Assert.AreEqual(2, r.RightMax);

            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.HorizontalUp, 1)));
            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.HorizontalUp, 2)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.HorizontalUp, 0)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.HorizontalUp, 3)));

            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.HorizontalDown, 2)));
            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.HorizontalDown, 3)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.HorizontalDown, 1)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.HorizontalDown, 4)));

            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.VerticalLeft, 2)));
            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.VerticalLeft, 3)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.VerticalLeft, 1)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.VerticalLeft, 4)));

            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.VerticalRight, 1)));
            Assert.IsTrue(r.Contains(new ChainStripKey(ChainBand.VerticalRight, 2)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.VerticalRight, 0)));
            Assert.IsFalse(r.Contains(new ChainStripKey(ChainBand.VerticalRight, 3)));

            var key = new ChainStripKey(ChainBand.VerticalLeft, 2);
            Assert.IsTrue(key == new ChainStripKey(ChainBand.VerticalLeft, 2));
            Assert.IsFalse(key != new ChainStripKey(ChainBand.VerticalLeft, 2));
            Assert.IsTrue(key != new ChainStripKey(ChainBand.VerticalRight, 2));
            Assert.AreEqual(key.GetHashCode(), new ChainStripKey(ChainBand.VerticalLeft, 2).GetHashCode());
        }

        [Test]
        public void ComputeAffectedStrips_CornerTiles_ClampToGrid()
        {
            AffectedStripRanges bottomLeft = RoomChainRunRules.ComputeAffectedStrips(4, 4, new RectInt(0, 0, 1, 1));
            Assert.AreEqual(0, bottomLeft.UpMin);    Assert.AreEqual(0, bottomLeft.UpMax);
            Assert.AreEqual(0, bottomLeft.DownMin);  Assert.AreEqual(1, bottomLeft.DownMax);
            Assert.AreEqual(0, bottomLeft.LeftMin);  Assert.AreEqual(1, bottomLeft.LeftMax);
            Assert.AreEqual(0, bottomLeft.RightMin); Assert.AreEqual(0, bottomLeft.RightMax);

            AffectedStripRanges topRight = RoomChainRunRules.ComputeAffectedStrips(4, 4, new RectInt(3, 3, 1, 1));
            Assert.AreEqual(2, topRight.UpMin);    Assert.AreEqual(3, topRight.UpMax);
            Assert.AreEqual(3, topRight.DownMin);  Assert.AreEqual(3, topRight.DownMax);
            Assert.AreEqual(3, topRight.LeftMin);  Assert.AreEqual(3, topRight.LeftMax);
            Assert.AreEqual(2, topRight.RightMin); Assert.AreEqual(3, topRight.RightMax);
        }

        [Test]
        public void ComputeAffectedStrips_PrePaddedThreeByThree_CoversFullNeighborhood()
        {
            AffectedStripRanges r = RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(1, 1, 3, 3));

            Assert.AreEqual(0, r.UpMin);    Assert.AreEqual(3, r.UpMax);
            Assert.AreEqual(1, r.DownMin);  Assert.AreEqual(4, r.DownMax);
            Assert.AreEqual(1, r.LeftMin);  Assert.AreEqual(4, r.LeftMax);
            Assert.AreEqual(0, r.RightMin); Assert.AreEqual(3, r.RightMax);
            Assert.IsFalse(r.IsEmpty);
        }

        [Test]
        public void ComputeAffectedStrips_OutOfBoundsRegion_ReturnsEmptyOrClamps()
        {
            AffectedStripRanges farPositive = RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(10, 10, 2, 2));
            Assert.IsTrue(farPositive.IsEmpty);
            Assert.IsFalse(farPositive.Contains(new ChainStripKey(ChainBand.HorizontalUp, 0)));

            AffectedStripRanges farNegative = RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(-10, -10, 2, 2));
            Assert.IsTrue(farNegative.IsEmpty);

            // Off-grid on a single axis must also return Empty rather than rebuilding strips along the other axis.
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(10, 2, 2, 2)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(2, 10, 2, 2)).IsEmpty);

            // A region that starts off-grid and clips into the grid clamps to the exact in-grid
            // neighbour dependency of the clipped mutated rect [0,1) x [0,1).
            AffectedStripRanges clipped = RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(-2, -2, 3, 3));
            Assert.AreEqual(0, clipped.UpMin);    Assert.AreEqual(0, clipped.UpMax);
            Assert.AreEqual(0, clipped.DownMin);  Assert.AreEqual(1, clipped.DownMax);
            Assert.AreEqual(0, clipped.LeftMin);  Assert.AreEqual(1, clipped.LeftMax);
            Assert.AreEqual(0, clipped.RightMin); Assert.AreEqual(0, clipped.RightMax);
        }

        [Test]
        public void ComputeAffectedStrips_EmptyOrZeroSize_ReturnsEmpty()
        {
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(0, 0, 0, 0)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(2, 2, 0, 3)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(2, 2, 3, 0)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 5, new RectInt(2, 2, -1, 2)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(0, 5, new RectInt(0, 0, 1, 1)).IsEmpty);
            Assert.IsTrue(RoomChainRunRules.ComputeAffectedStrips(5, 0, new RectInt(0, 0, 1, 1)).IsEmpty);
        }

        [Test]
        public void IncrementalRebuild_DestroyMiddleOfShelf_MatchesFreshBuild_AndPreservesUnaffectedStrips()
        {
            const int w = 8, h = 5;
            TileData[,] tiles = Grid(w, h);
            for (int x = 1; x <= 6; x++) tiles[x, 1] = Wall(x, 1, 0);

            var state = new IncrementalStrips(tiles, w, h);

            tiles[3, 1] = Air(3, 1);
            // Production notifications already carry a one-tile border (3x3), exercised here first;
            // a tight 1x1 region must behave identically.
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(2, 0, 3, 3));

            tiles[4, 1] = Air(4, 1);
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(4, 1, 1, 1));
        }

        [Test]
        public void IncrementalRebuild_DestroyCornerTile_MatchesFreshBuild_AndPreservesUnaffectedStrips()
        {
            const int w = 6, h = 5;
            TileData[,] tiles = Grid(w, h);
            for (int y = 1; y <= 3; y++)
                for (int x = 1; x <= 3; x++)
                    tiles[x, y] = Wall(x, y, 0);

            var state = new IncrementalStrips(tiles, w, h);

            tiles[1, 1] = Air(1, 1);
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(1, 1, 1, 1));

            // Also touch the outer room corner (0,0) so the grid-edge clamping is exercised by a
            // live incremental rebuild, not only by ComputeAffectedStrips.
            tiles[0, 0] = Wall(0, 0, 0);
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(0, 0, 1, 1));
        }

        [Test]
        public void IncrementalRebuild_MultiTileBlastRegion_MatchesFreshBuild()
        {
            const int w = 9, h = 6;
            TileData[,] tiles = Grid(w, h);
            for (int y = 1; y <= 4; y++)
                for (int x = 1; x <= 7; x++)
                    tiles[x, y] = Wall(x, y, 0);

            var state = new IncrementalStrips(tiles, w, h);

            for (int y = 2; y <= 3; y++)
                for (int x = 3; x <= 5; x++)
                    tiles[x, y] = Air(x, y);

            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(3, 2, 3, 2));
        }

        [Test]
        public void IncrementalRebuild_RaisedTileHeightMutations_MatchesFreshBuildAtEachStep()
        {
            const int w = 7, h = 5;
            TileData[,] tiles = Grid(w, h);
            tiles[1, 1] = Wall(1, 1, 0);
            tiles[2, 1] = Wall(2, 1, 0);
            tiles[3, 1] = Wall(3, 1, 0);
            tiles[2, 2] = Wall(2, 2, 0);

            var state = new IncrementalStrips(tiles, w, h);

            tiles[2, 1] = Wall(2, 1, 2);
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(2, 1, 1, 1));

            tiles[2, 1] = Air(2, 1);
            AssertIncrementalMatchesFresh(tiles, w, h, state, new RectInt(2, 1, 1, 1));
        }

        [Test]
        public void PhysicsWorldService_RebuildRegion_UsesIncrementalGeometryRebuild()
        {
            string service = SourceLint.ReadStripped("Systems/Physics/PhysicsWorldService.cs");
            string body = SourceLint.MethodBody(
                service, "public void RebuildRegion(RoomInstance room, RectInt tileRegion)");

            Assert.That(body, Does.Contain("geometry.RebuildRegion(tileRegion)"),
                "PhysicsWorldService.RebuildRegion must delegate to the incremental geometry rebuild.");
            Assert.That(body, Does.Not.Contain("BuildRoomGeometry"),
                "RebuildRegion must not destroy and recreate every chain in the room.");
        }

        [Test]
        public void RoomChainGeometry_RebuildRegion_UsesComputeAffectedStrips()
        {
            string geometry = SourceLint.ReadStripped("Systems/Physics/RoomChainGeometry.cs");
            string body = SourceLint.MethodBody(geometry, "public void RebuildRegion(RectInt tileRegion)");

            Assert.That(body, Does.Contain("RoomChainRunRules.ComputeAffectedStrips("),
                "RoomChainGeometry.RebuildRegion must compute the affected strips before touching chains.");
            Assert.That(body, Does.Not.Contain("DestroyExistingChains()"),
                "an incremental rebuild must not destroy every chain in the room.");
        }

        // ── Helpers ──────────────────────────────────────────────────────────────────────────

        public readonly struct TaggedRun
        {
            public readonly ChainStripKey Key;
            public readonly ChainRun Run;

            public TaggedRun(ChainStripKey key, ChainRun run)
            {
                Key = key;
                Run = run;
            }
        }

        /// <summary>
        /// Offline mirror of <see cref="RoomChainGeometry"/>'s incremental rebuild: tags every run
        /// with its strip key, drops only affected strips, and re-emits them through the same
        /// per-strip helpers the production builder uses. Lets the dependency math and the
        /// multiset invariant be asserted without Box2D.
        /// </summary>
        private sealed class IncrementalStrips
        {
            private readonly int _width;
            private readonly int _height;
            private readonly TileData[,] _tiles;
            private readonly List<TaggedRun> _runs = new List<TaggedRun>();
            private readonly List<ChainRun> _scratch = new List<ChainRun>();

            public IncrementalStrips(TileData[,] tiles, int width, int height)
            {
                _tiles = tiles;
                _width = width;
                _height = height;
                RebuildAll();
            }

            public IReadOnlyList<TaggedRun> Runs => _runs;

            private bool Solid(int x, int y) => IsSolid(_tiles, _width, _height, x, y);
            private float Scale(int x, int y) => ScaleOf(_tiles, _width, _height, x, y);

            private void RebuildAll()
            {
                _runs.Clear();
                for (int y = 0; y < _height; y++) EmitRow(y, facingUp: true);
                for (int y = 0; y < _height; y++) EmitRow(y, facingUp: false);
                for (int x = 0; x < _width; x++) EmitColumn(x, leftSide: true);
                for (int x = 0; x < _width; x++) EmitColumn(x, leftSide: false);
            }

            public int RebuildRegion(RectInt tileRegion)
            {
                AffectedStripRanges affected = RoomChainRunRules.ComputeAffectedStrips(
                    _width, _height, tileRegion);
                if (affected.IsEmpty) return 0;

                int destroyed = 0;
                int write = 0;
                for (int i = 0; i < _runs.Count; i++)
                {
                    if (affected.Contains(_runs[i].Key))
                    {
                        destroyed++;
                        continue;
                    }
                    if (write != i) _runs[write] = _runs[i];
                    write++;
                }
                if (write < _runs.Count) _runs.RemoveRange(write, _runs.Count - write);

                for (int y = affected.UpMin; y <= affected.UpMax; y++) EmitRow(y, facingUp: true);
                for (int y = affected.DownMin; y <= affected.DownMax; y++) EmitRow(y, facingUp: false);
                for (int x = affected.LeftMin; x <= affected.LeftMax; x++) EmitColumn(x, leftSide: true);
                for (int x = affected.RightMin; x <= affected.RightMax; x++) EmitColumn(x, leftSide: false);

                return destroyed;
            }

            private void EmitRow(int y, bool facingUp)
            {
                _scratch.Clear();
                RoomChainRunRules.BuildHorizontalRunsForRow(
                    _width, _height, y, Solid, Scale, facingUp, _scratch);
                ChainBand band = facingUp ? ChainBand.HorizontalUp : ChainBand.HorizontalDown;
                var key = new ChainStripKey(band, y);
                for (int i = 0; i < _scratch.Count; i++) _runs.Add(new TaggedRun(key, _scratch[i]));
            }

            private void EmitColumn(int x, bool leftSide)
            {
                _scratch.Clear();
                RoomChainRunRules.BuildVerticalRunsForColumn(
                    _width, _height, x, Solid, Scale, leftSide, _scratch);
                ChainBand band = leftSide ? ChainBand.VerticalLeft : ChainBand.VerticalRight;
                var key = new ChainStripKey(band, x);
                for (int i = 0; i < _scratch.Count; i++) _runs.Add(new TaggedRun(key, _scratch[i]));
            }
        }

        private static void AssertIncrementalMatchesFresh(
            TileData[,] tiles, int width, int height, IncrementalStrips incremental, RectInt region)
        {
            AffectedStripRanges affected = RoomChainRunRules.ComputeAffectedStrips(width, height, region);

            List<string> unaffectedBefore = Signatures(incremental.Runs.Where(t => !affected.Contains(t.Key)));
            int expectedDestroyed = incremental.Runs.Count(t => affected.Contains(t.Key));

            int destroyed = incremental.RebuildRegion(region);
            Assert.AreEqual(expectedDestroyed, destroyed,
                "exactly the runs on affected strips may be destroyed; unaffected strips must be preserved.");

            List<string> unaffectedAfter = Signatures(incremental.Runs.Where(t => !affected.Contains(t.Key)));
            CollectionAssert.AreEqual(unaffectedBefore, unaffectedAfter,
                "unaffected strips must retain the exact same runs, identities and relative order.");

            var fresh = new IncrementalStrips(tiles, width, height);
            CollectionAssert.AreEqual(
                Signatures(fresh.Runs).OrderBy(s => s, System.StringComparer.Ordinal).ToList(),
                Signatures(incremental.Runs).OrderBy(s => s, System.StringComparer.Ordinal).ToList(),
                "the incremental rebuild's chain multiset must match a fresh full build 100%.");
        }

        private static List<string> Signatures(IEnumerable<TaggedRun> runs)
        {
            var result = new List<string>();
            foreach (TaggedRun tagged in runs)
            {
                result.Add(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0}:{1}|{2:G9}|{3:G9}|{4:G9}|{5:G9}",
                    tagged.Key.Band, tagged.Key.Index,
                    tagged.Run.X0, tagged.Run.Y0, tagged.Run.X1, tagged.Run.Y1));
            }
            return result;
        }

        private static TileData[,] Grid(int w, int h)
        {
            var tiles = new TileData[w, h];
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++)
                {
                    tiles[x, y] = new TileData
                    {
                        gridPosition = new Vector2Int(x, y),
                        physicsType = TilePhysicsType.Air
                    };
                }
            }
            return tiles;
        }

        private static TileData Wall(int x, int y, int heightLevel)
        {
            return new TileData
            {
                gridPosition = new Vector2Int(x, y),
                physicsType = TilePhysicsType.Wall,
                heightLevel = heightLevel
            };
        }

        private static TileData Air(int x, int y)
        {
            return new TileData
            {
                gridPosition = new Vector2Int(x, y),
                physicsType = TilePhysicsType.Air
            };
        }

        private static bool IsSolid(TileData[,] tiles, int w, int h, int x, int y)
        {
            if (x < 0 || y < 0 || x >= w || y >= h) return false;
            TileData tile = tiles[x, y];
            return tile != null && tile.physicsType == TilePhysicsType.Wall;
        }

        private static float ScaleOf(TileData[,] tiles, int w, int h, int x, int y)
        {
            if (x < 0 || y < 0 || x >= w || y >= h) return 0f;
            TileData tile = tiles[x, y];
            return tile != null ? tile.HeightScale : 0f;
        }

        private static List<ChainRun> Horizontal(TileData[,] tiles, int w, int h, bool facingUp)
        {
            return RoomChainRunRules.BuildHorizontalRuns(
                w, h,
                (x, y) => IsSolid(tiles, w, h, x, y),
                (x, y) => ScaleOf(tiles, w, h, x, y),
                facingUp);
        }

        private static List<ChainRun> Vertical(TileData[,] tiles, int w, int h, bool leftSide)
        {
            return RoomChainRunRules.BuildVerticalRuns(
                w, h,
                (x, y) => IsSolid(tiles, w, h, x, y),
                (x, y) => ScaleOf(tiles, w, h, x, y),
                leftSide);
        }

        private static void AssertRun(ChainRun run, float x0, float y0, float x1, float y1)
        {
            string label = $"run ({run.X0},{run.Y0})-({run.X1},{run.Y1})";
            Assert.AreEqual(x0, run.X0, 1e-5f, "X0 of " + label);
            Assert.AreEqual(y0, run.Y0, 1e-5f, "Y0 of " + label);
            Assert.AreEqual(x1, run.X1, 1e-5f, "X1 of " + label);
            Assert.AreEqual(y1, run.Y1, 1e-5f, "Y1 of " + label);
        }
    }
}
