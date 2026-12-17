using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Systems.Map;

namespace PFE.Tests.EditMode.Systems.Map
{
    /// <summary>
    /// Pins the camera-fit arithmetic for an oversized room — the Thunder Head arena
    /// (<c>rooms_thunder/room_0_0</c>, <c>&lt;options sky="1" zoom="3"/&gt;</c>): 48×25 cells scaled
    /// by 3 → 144×75 cells = 5760×3000 px. AS3 fits the whole arena onto one stage at
    /// <c>setZoom(2)</c> (<c>Camera.as:123-126</c>, <c>scaleV = min(1280/5760, 800/3000) = 0.2222</c>)
    /// and centres it; the port used to follow the player at ortho 5, showing ~1/9 of the room.
    /// </summary>
    [TestFixture]
    public class RoomFitCameraTests
    {
        [SetUp]
        public void SetUp()
        {
            CameraFollow.AutoFitOversizedSkyRooms = true;
        }

        [TearDown]
        public void TearDown()
        {
            CameraFollow.AutoFitOversizedSkyRooms = true;
        }

        private static RoomInstance Room(int width, int height, bool sky) => new RoomInstance
        {
            width = width,
            height = height,
            landPosition = Vector3Int.zero,
            environment = new RoomEnvironment { hasSky = sky },
        };

        private static RoomInstance Arena() => Room(
            WorldConstants.ROOM_WIDTH * 3,
            WorldConstants.ROOM_HEIGHT * 3,
            sky: true);

        [Test]
        public void OnlyRoomsBiggerThanTheAuthoredGridNeedTheFit()
        {
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(null));
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(new RoomInstance()),
                "a standard 48x25 non-sky room keeps the existing camera behaviour");
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(Room(64, 32, sky: false)),
                "a large non-sky RandomRooms room keeps the follow camera");
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(
                    Room(WorldConstants.ROOM_WIDTH * 3, WorldConstants.ROOM_HEIGHT * 3, sky: false)),
                "even a 144x75 room keeps the follow camera when it is not a sky room");
            Assert.IsTrue(CameraFollow.NeedsWholeRoomFit(Arena()),
                "the 144x75 Thunder Head arena is an oversized sky room");
        }

        [Test]
        public void LargeNonSkyRoomsStayOnTheFollowCamera()
        {
            // RandomRooms generates 64x32 by default, up to 500x250; none of these is an AS3 sky room.
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(Room(64, 32, sky: false)));
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(Room(144, 75, sky: false)));
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(Room(500, 250, sky: false)));
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(new RoomInstance
            {
                width = 144,
                height = 75,
                environment = null,
            }), "a missing environment is not a sky room");
        }

        [Test]
        public void StandardSizedSkyRoomsDoNotNeedTheFit()
        {
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(
                    Room(WorldConstants.ROOM_WIDTH, WorldConstants.ROOM_HEIGHT, sky: true)),
                "a 48x25 sky room is not oversized and keeps the follow camera");
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(
                Room(WorldConstants.ROOM_WIDTH - 1, WorldConstants.ROOM_HEIGHT, sky: true)));
        }

        [Test]
        public void OversizedSkyRoomFitCanBeToggledOff()
        {
            Assert.IsTrue(CameraFollow.AutoFitOversizedSkyRooms, "auto-fit defaults to ON");
            Assert.IsTrue(CameraFollow.NeedsWholeRoomFit(Arena()));

            CameraFollow.AutoFitOversizedSkyRooms = false;
            Assert.IsFalse(CameraFollow.NeedsWholeRoomFit(Arena()),
                "toggling auto-fit OFF keeps the follow camera even in the Thunder Head arena");

            CameraFollow.AutoFitOversizedSkyRooms = true;
            Assert.IsTrue(CameraFollow.NeedsWholeRoomFit(Arena()));
        }

        [Test]
        public void ArenaFitOrthoSizeShowsTheWholeRoomOnTheLimitingAxis()
        {
            RoomInstance arena = Arena();

            // 16:9: 28.8 units half-width / 1.7778 = 16.2 (width-bound), height needs 15.
            Assert.AreEqual(16.2f, CameraFollow.GetRoomFitOrthoSize(arena, 16f / 9f), 1e-3f);

            // 4:3: 28.8 / 1.3333 = 21.6 (width-bound).
            Assert.AreEqual(21.6f, CameraFollow.GetRoomFitOrthoSize(arena, 4f / 3f), 1e-3f);

            // 32:9: 28.8 / 3.5556 = 8.1 → the height (15) is now the limiting axis.
            Assert.AreEqual(15f, CameraFollow.GetRoomFitOrthoSize(arena, 32f / 9f), 1e-3f);

            // The view at the fitted size must contain the whole room in both axes.
            foreach (float aspect in new[] { 16f / 9f, 4f / 3f, 32f / 9f, 21f / 9f })
            {
                float ortho = CameraFollow.GetRoomFitOrthoSize(arena, aspect);
                float viewHeightUnits = ortho * 2f;
                float viewWidthUnits = viewHeightUnits * aspect;
                Assert.GreaterOrEqual(viewHeightUnits, 30f - 1e-3f, "view height covers the 3000 px arena");
                Assert.GreaterOrEqual(viewWidthUnits, 57.6f - 1e-3f, "view width covers the 5760 px arena");
            }
        }

        [Test]
        public void ArenaFitCentreIsTheRoomCentre()
        {
            Vector3 center = CameraFollow.GetRoomFitCenter(Arena());
            Assert.AreEqual(28.8f, center.x, 1e-3f);   // 5760 px / 2 / 100
            Assert.AreEqual(15f, center.y, 1e-3f);     // 3000 px / 2 / 100
        }
    }
}
