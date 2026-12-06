using NUnit.Framework;
using PFE.Systems.Map;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Tests.Editor.Physics
{
    /// <summary>
    /// <see cref="TileCollisionMath.IsRestingOnSolidTile"/> — the motor's resting fast path.
    ///
    /// <para><b>Why this fixture exists at all.</b> The predicate decides whether a substep skips the
    /// room's shelf-prop scan, and it lives in a <see cref="MonoBehaviour"/>'s step loop, where no offline
    /// test can reach it: <c>new GameObject().AddComponent&lt;TilePhysicsController&gt;()</c> is a native
    /// call and throws <c>SecurityException</c> outside the Editor. So the predicate was moved into the
    /// math class and this fixture drives it directly. Everything here is plain data plus a static
    /// method — no <c>ScriptableObject</c>, no <c>MonoBehaviour</c>, no scene.</para>
    ///
    /// <para><b>The claim under test.</b> A unit at rest on a solid tile is <i>not</i> detected by the
    /// probe at its own feet (the point falls in the cell above the floor, which is air), which is why
    /// the old motor fell into the prop scan. One pixel lower is inside the floor's cell and answers.
    /// If that claim were wrong, the fast path would either be unnecessary or wrong, and both are worth
    /// a red test.</para>
    /// </summary>
    public class RestingOnSolidTileTests
    {
        private const float Hw = 10f;
        private const float PlatformThreshold = 8f;

        /// <summary>A 40 px cell whose top edge is at y = 240, i.e. the boundary the unit stands on.</summary>
        private const int FloorRow = 5;
        private const float FloorTopY = (FloorRow + 1) * 40f;

        private static RoomInstance CreateRoomWithFloorAt(int row, TilePhysicsType type)
        {
            RoomInstance room = new RoomInstance
            {
                id = "resting_test_room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = new Vector3Int(0, 0, 0)
            };
            room.InitializeTiles();
            room.tiles[5, row].physicsType = type;
            return room;
        }

        private static bool Resting(RoomInstance room, float feetY,
                                    float moveY = 0f, float carryY = 0f, float dy = 0f,
                                    bool canFallThrough = false)
        {
            return TileCollisionMath.IsRestingOnSolidTile(
                room, 220f, feetY, Hw,
                0f, 0f,
                PlatformThreshold, canFallThrough,
                moveY, carryY, dy,
                out _);
        }

        // ── The premise ─────────────────────────────────────────────────────────────────────────

        [Test]
        public void TheFeetProbeOnATileTopEdge_FindsAir_BecauseItLandsInTheCellAbove()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            bool atTheEdge = TileCollisionMath.CheckGroundCollisionAt(
                room, 220f, FloorTopY, Hw, 0f, 0f, PlatformThreshold, false, out _);

            // 240 / 40 == 6, and row 6 is air. This is the whole reason the fast path exists: the
            // motor's own ground probe cannot see the floor it is standing on.
            Assert.IsFalse(atTheEdge, "the probe at the cell boundary must read the air cell above the floor");

            bool onePixelDown = TileCollisionMath.CheckGroundCollisionAt(
                room, 220f, FloorTopY - 1f, Hw, 0f, 0f, PlatformThreshold, false, out _);

            Assert.IsTrue(onePixelDown, "one pixel lower is inside the floor's own cell");
        }

        [Test]
        public void ARestingUnitOnASolidTile_IsGrounded()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            Assert.IsTrue(Resting(room, FloorTopY));
        }

        [Test]
        public void AUnitOverAir_IsNotResting()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            // Two rows up: the probe at 319 lands in row 7, which is air, and 318 is air too.
            Assert.IsFalse(Resting(room, FloorTopY + 80f));
        }

        // ── The three motion terms ──────────────────────────────────────────────────────────────

        [Test]
        public void AUnitMovingVertically_IsNotResting()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            Assert.IsFalse(Resting(room, FloorTopY, moveY: 2f), "a rising unit must still be tested against props");
            Assert.IsFalse(Resting(room, FloorTopY, moveY: -2f), "a falling unit must still be tested against props");
        }

        [Test]
        public void AUnitCarriedByItsSupport_IsNotResting()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            // The case `moveY == 0` alone would get wrong: dy and the carry cancel, so the net move is
            // zero while the unit is actually riding a rising platform. Skipping the prop scan there
            // would drop the rider.
            Assert.IsFalse(Resting(room, FloorTopY, carryY: 3f));
        }

        [Test]
        public void AUnitDriftingVertically_IsNotResting()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Wall);

            // The tolerance is the same 0.5 px/frame the end-of-step re-assert uses, and it is `>=`:
            // exactly 0.5 is a drift, not a rest. Deliberately only the negative here — asserting the
            // 0.49 case would make this test depend on the one-pixel probe offset as well, and it would
            // then be killed by a mutant that has nothing to do with the tolerance.
            Assert.IsFalse(Resting(room, FloorTopY, dy: 0.5f));
        }

        // ── Catwalks: the same boundary, and a flag that must survive ───────────────────────────

        [Test]
        public void AUnitOnACatwalk_IsResting_AndReportsThePlatformFlag()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Platform);

            bool resting = TileCollisionMath.IsRestingOnSolidTile(
                room, 220f, FloorTopY, Hw, 0f, 0f, PlatformThreshold, false,
                0f, 0f, 0f,
                out bool hitPlatform);

            // A catwalk's top edge is a cell boundary exactly like a wall's, so the feet probe misses it
            // for the same reason — which means the fast path DOES reach platform tiles. If it dropped
            // `hitPlatform`, a unit would stand on a catwalk without `isOnPlatform` ever being set.
            Assert.IsTrue(resting, "a resting unit on a catwalk is supported");
            Assert.IsTrue(hitPlatform, "and the motor must still learn it is on a platform");
        }

        [Test]
        public void AUnitThatAskedToFallThrough_IsNotHeldByACatwalk()
        {
            RoomInstance room = CreateRoomWithFloorAt(FloorRow, TilePhysicsType.Platform);

            Assert.IsFalse(Resting(room, FloorTopY, canFallThrough: true),
                "`throu` must let the unit drop through a catwalk, exactly as the feet probe already does");
        }
    }
}
