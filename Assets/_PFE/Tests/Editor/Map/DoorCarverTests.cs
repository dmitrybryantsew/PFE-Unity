using NUnit.Framework;
using UnityEngine;
using PFE.Systems.Map;

namespace PFE.Tests.Editor.Map
{
    [TestFixture]
    public class DoorCarverTests
    {
        [Test]
        public void ApplyBorder_UsesExistingRoomBounds()
        {
            RoomInstance room = CreateAirRoom();

            DoorCarver.ApplyBorder(room, 1);

            Assert.AreEqual(WorldConstants.ROOM_WIDTH, room.width);
            Assert.AreEqual(WorldConstants.ROOM_HEIGHT, room.height);
            Assert.AreEqual(0, room.borderOffset);
        }

        [Test]
        public void ApplyBorder_AssignsComposableBorderMaterial()
        {
            RoomInstance room = CreateAirRoom();

            DoorCarver.ApplyBorder(room, 1);

            TileData bottomLeft = room.tiles[0, 0];
            Assert.AreEqual(TilePhysicsType.Wall, bottomLeft.physicsType);
            Assert.AreEqual("A", bottomLeft.GetFrontGraphic());
            Assert.AreEqual("A", bottomLeft.GetBackGraphic());
            Assert.IsTrue(bottomLeft.indestructible);
        }

        [Test]
        public void CarveDoor_CarvesExistingEdgeCells()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            DoorCarver.CarveDoor(room, 0, (int)DoorQuality.Narrow);

            int rightCol = WorldConstants.ROOM_WIDTH - 1;
            // AS3 Location.setDoor() for right index 0 carves TOP-DOWN rows 3 and 3 - 1, i.e.
            // Unity rows ROOM_HEIGHT - 1 - 3 = 21 and 22. (These read 23/24 while ROOM_HEIGHT was 27.)
            int row0 = WorldConstants.ROOM_HEIGHT - 1 - 3;
            int row1 = row0 + 1;
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[rightCol, row0].physicsType);
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[rightCol, row1].physicsType);
            Assert.AreEqual(string.Empty, room.tiles[rightCol, row0].GetFrontGraphic());
        }

        [Test]
        public void CarveDoor_ConvertsAs3BottomRowToUnityBottomRow()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            DoorCarver.CarveDoor(room, 6, (int)DoorQuality.Narrow);

            Assert.AreEqual(TilePhysicsType.Air, room.tiles[5, 0].physicsType);
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[6, 0].physicsType);
            Assert.AreEqual(TilePhysicsType.Wall, room.tiles[5, WorldConstants.ROOM_HEIGHT - 1].physicsType);
            Assert.AreEqual(TilePhysicsType.Wall, room.tiles[6, WorldConstants.ROOM_HEIGHT - 1].physicsType);
        }

        // ── CarveTile only rewrites a tile the oracle calls solid (AS3 Tile.hole) ───────────────────
        //
        // `Tile.hole()` (Tile.as:260-269) is `if (phis > 0) { phis = 0; return true; } phis = 0;
        // return false;` — it touches `phis` and nothing else, so for a tile the oracle considers
        // non-solid it is a complete no-op on `vid` and `front`. A ladder and a catwalk are phis == 0
        // here too (they are the port's `Stair` / `Platform` split of the phis == 0 case — see the
        // remarks on TilePhysicsType), so carving a port across authored climbable geometry has to
        // leave them intact: the port's body does more than `phis = 0`, it clears the visual.

        [Test]
        public void CarveDoor_LeavesAuthoredClimbableGeometryInTheInnerColumnAlone()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            int rightCol = WorldConstants.ROOM_WIDTH - 1;
            int innerCol = rightCol - 1;
            int row0 = WorldConstants.ROOM_HEIGHT - 1 - 3; // right door 0 -> AS3 row 3
            int row1 = row0 + 1;

            room.tiles[innerCol, row0].physicsType = TilePhysicsType.Stair;
            room.tiles[innerCol, row0].stairType = 1;
            room.tiles[innerCol, row0].SetFrontGraphic("ladder");
            room.tiles[innerCol, row1].physicsType = TilePhysicsType.Platform;

            DoorCarver.CarveDoor(room, 0, (int)DoorQuality.Narrow);

            // Positive control: the solid border cells must still be carved, or the assertions below
            // would be measuring a carve that never ran.
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[rightCol, row0].physicsType,
                "the border wall cells must still be carved");
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[rightCol, row1].physicsType);

            Assert.AreEqual(TilePhysicsType.Stair, room.tiles[innerCol, row0].physicsType,
                "a ladder across the port must survive the carve");
            Assert.AreEqual(1, room.tiles[innerCol, row0].stairType);
            Assert.AreEqual("ladder", room.tiles[innerCol, row0].GetFrontGraphic(),
                "AS3 Tile.hole() never touches `front`, so the port must not clear it");
            Assert.AreEqual(TilePhysicsType.Platform, room.tiles[innerCol, row1].physicsType,
                "a catwalk across the port must survive the carve");
        }

        [Test]
        public void ApplyBorder_MainFramesExistingSolidEdges_WhenRamkaIsZero()
        {
            RoomInstance room = CreateAirRoom();
            room.tiles[0, 10].physicsType = TilePhysicsType.Wall;

            DoorCarver.ApplyBorder(room, 0);

            TileData edgeTile = room.tiles[0, 10];
            Assert.AreEqual(TilePhysicsType.Wall, edgeTile.physicsType);
            Assert.AreEqual("A", edgeTile.GetFrontGraphic());
            Assert.AreEqual("A", edgeTile.GetBackGraphic());
            Assert.IsTrue(edgeTile.indestructible);
        }

        [Test]
        public void ApplyBorder_WhenRamkaIsZero_LeavesBorderPlatformsAndStairsUntouched()
        {
            RoomInstance room = CreateAirRoom();
            room.tiles[0, 5].physicsType = TilePhysicsType.Platform;
            room.tiles[0, 5].isLedge = true;
            room.tiles[0, 6].physicsType = TilePhysicsType.Stair;
            room.tiles[0, 6].stairType = 1;

            DoorCarver.ApplyBorder(room, 0);

            Assert.AreEqual(TilePhysicsType.Platform, room.tiles[0, 5].physicsType,
                "AS3 Location.mainFrame() converts phis >= 1 cells only; a border catwalk (phis == 0) must not become a solid wall.");
            Assert.IsFalse(room.tiles[0, 5].indestructible);
            Assert.AreEqual(TilePhysicsType.Stair, room.tiles[0, 6].physicsType,
                "A border ladder (phis == 0) must not be promoted into an indestructible border wall.");
            Assert.AreEqual(1, room.tiles[0, 6].stairType);
            Assert.IsFalse(room.tiles[0, 6].indestructible);
        }

        [Test]
        public void ApplyBorder_ConvertsAs3BottomRamkaToUnityBottomRow()
        {
            RoomInstance room = CreateAirRoom();

            DoorCarver.ApplyBorder(room, 3);

            Assert.AreEqual(TilePhysicsType.Wall, room.tiles[12, 0].physicsType);
            Assert.AreEqual("A", room.tiles[12, 0].GetFrontGraphic());
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[12, WorldConstants.ROOM_HEIGHT - 1].physicsType);
        }

        [Test]
        public void FinalizeSpecificRoom_DoesNotCarveTemplateDoors()
        {
            RoomInstance room = CreateAirRoom();
            int rightCol = WorldConstants.ROOM_WIDTH - 1;
            int doorRow0 = WorldConstants.ROOM_HEIGHT - 1 - 3; // right door 0 -> AS3 row 3
            int doorRow1 = doorRow0 + 1;                       // AS3 row 2
            room.tiles[rightCol, doorRow0].physicsType = TilePhysicsType.Wall;
            room.tiles[rightCol, doorRow1].physicsType = TilePhysicsType.Wall;
            room.doors.Add(new DoorInstance
            {
                doorIndex = 0,
                side = DoorSide.Right,
                quality = DoorQuality.Narrow,
                isActive = true
            });

            var template = ScriptableObject.CreateInstance<RoomTemplate>();
            template.environment.waterLevel = WorldConstants.ROOM_HEIGHT;

            RoomSetup.FinalizeSpecificRoom(room, template);

            Assert.AreEqual(TilePhysicsType.Wall, room.tiles[rightCol, doorRow0].physicsType);
            Assert.AreEqual(TilePhysicsType.Wall, room.tiles[rightCol, doorRow1].physicsType);

            Object.DestroyImmediate(template);
        }

        // ── The doorway's `place = false` marking (AS3 Location.setNoObj) ───────────────────────────
        //
        // `canPlaceObjects` is the port's `Tile.place`. Its ONLY writer in the oracle is `setNoObj`,
        // reached only from `setDoor`, and its only reader is the placement guard
        // (RoomPopulator.SkipsAuthoredPlacement). The port used to mark the whole two-tile border ring
        // from RoomSetup instead; because that ran BEFORE PopulateRoom it deleted 1515 authored
        // placements across 335 of the 550 shipped rooms, `rooms_plant/яма` among them (38 of 44
        // objects — every unit, every trap, most of the loot). These tests pin the oracle's span and,
        // just as importantly, pin what must stay placeable.

        [Test]
        public void CarveDoor_BottomDoor_MarksTheOracleSpanAndLeavesTheRestOfTheRowPlaceable()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // Bottom door 6: AS3 `_loc3_ = (6-6)*9 + 4 = 4`, so the opening is columns 5 and 6 and
            // `setNoObj(_loc3_+1, spaceY-1, 0, -2)` marks AS3 rows spaceY-1 .. spaceY-3 at each.
            DoorCarver.CarveDoor(room, 6, (int)DoorQuality.Narrow);

            int bottomRow = 0;                              // AS3 row height-1
            int innerRow = 1;                               // AS3 row height-2
            int deepRow = 2;                                // AS3 row height-3

            Assert.IsFalse(room.tiles[5, bottomRow].canPlaceObjects, "column 5, bottom row");
            Assert.IsFalse(room.tiles[6, bottomRow].canPlaceObjects, "column 6, bottom row");
            Assert.IsFalse(room.tiles[5, innerRow].canPlaceObjects, "column 5, inner row");
            Assert.IsFalse(room.tiles[6, innerRow].canPlaceObjects, "column 6, inner row");
            Assert.IsFalse(room.tiles[5, deepRow].canPlaceObjects, "column 5, third row");
            Assert.IsFalse(room.tiles[6, deepRow].canPlaceObjects, "column 6, third row");

            // The regression controls. `innerRow` is exactly where `яма` stands its garrison
            // (AS3 row 23 of 25); it must be placeable everywhere except the two door columns.
            Assert.IsTrue(room.tiles[20, innerRow].canPlaceObjects, "far column on the door's own row");
            Assert.IsTrue(room.tiles[5, 4].canPlaceObjects, "same column, above the marked span");
            Assert.IsTrue(room.tiles[20, bottomRow].canPlaceObjects, "far column on the bottom row");
        }

        [Test]
        public void CarveDoor_LeftDoor_MarksTheWallColumnPlusFiveInward()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // Left door 11: AS3 `_loc3_ = (11-11)*4 + 3 = 3`, and `setNoObj(0, _loc3_, 5, 0)` spans
            // six columns (0..5 inclusive) on each of the two carved rows.
            DoorCarver.CarveDoor(room, 11, (int)DoorQuality.Narrow);

            int row0 = WorldConstants.ROOM_HEIGHT - 1 - 3;  // AS3 row 3
            int row1 = row0 + 1;                            // AS3 row 2

            for (int x = 0; x <= 5; x++)
            {
                Assert.IsFalse(room.tiles[x, row0].canPlaceObjects, $"column {x} on AS3 row 3");
                Assert.IsFalse(room.tiles[x, row1].canPlaceObjects, $"column {x} on AS3 row 2");
            }

            Assert.IsTrue(room.tiles[6, row0].canPlaceObjects, "one column past the span");
            Assert.IsTrue(room.tiles[0, WorldConstants.ROOM_HEIGHT - 1].canPlaceObjects,
                "the far wall, well outside the span");
        }

        [Test]
        public void CarveDoor_RightDoor_MarksTheWallColumnPlusFiveInward()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // Right door 0: AS3 `_loc3_ = 0*4 + 3 = 3`, and `setNoObj(spaceX-1, _loc3_, -5, 0)` walks
            // six columns BACK from the wall (a negative span still includes the anchor).
            DoorCarver.CarveDoor(room, 0, (int)DoorQuality.Narrow);

            int rightCol = WorldConstants.ROOM_WIDTH - 1;
            int row0 = WorldConstants.ROOM_HEIGHT - 1 - 3;
            int row1 = row0 + 1;

            for (int x = rightCol - 5; x <= rightCol; x++)
            {
                Assert.IsFalse(room.tiles[x, row0].canPlaceObjects, $"column {x} on AS3 row 3");
                Assert.IsFalse(room.tiles[x, row1].canPlaceObjects, $"column {x} on AS3 row 2");
            }

            Assert.IsTrue(room.tiles[rightCol - 6, row0].canPlaceObjects, "one column past the span");
        }

        [Test]
        public void CarveDoor_TopDoor_MarksThreeRowsInwardFromTheBorder()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // Top door 17: `_loc3_ = (17-17)*9 + 4 = 4`, `setNoObj(_loc3_+1, 0, 0, 2)` marks AS3 rows
            // 0..2 — the border row and two rows in.
            DoorCarver.CarveDoor(room, 17, (int)DoorQuality.Narrow);

            int as3Row0 = WorldConstants.ROOM_HEIGHT - 1;
            for (int y = as3Row0; y >= as3Row0 - 2; y--)
            {
                Assert.IsFalse(room.tiles[5, y].canPlaceObjects, $"column 5, AS3 row {as3Row0 - y}");
                Assert.IsFalse(room.tiles[6, y].canPlaceObjects, $"column 6, AS3 row {as3Row0 - y}");
            }

            Assert.IsTrue(room.tiles[5, as3Row0 - 3].canPlaceObjects, "one row past the span");
            Assert.IsTrue(room.tiles[20, as3Row0].canPlaceObjects, "far column on the border row");
        }

        [Test]
        public void CarveDoor_WideDoor_ExtendsTheSpanOnlyOnTheHorizontalSides()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // AS3 adds `setNoObj(_loc3_, …)` / `(_loc3_+3, …)` in the `param2 > 2` branch of the TOP and
            // BOTTOM arms only; the left and right wide branches hole a third row and mark nothing.
            DoorCarver.CarveDoor(room, 6, (int)DoorQuality.Normal);
            DoorCarver.CarveDoor(room, 11, (int)DoorQuality.Normal);

            Assert.IsFalse(room.tiles[4, 0].canPlaceObjects, "bottom wide: column _loc3_");
            Assert.IsFalse(room.tiles[7, 0].canPlaceObjects, "bottom wide: column _loc3_+3");

            int leftRow0 = WorldConstants.ROOM_HEIGHT - 1 - 3;
            Assert.IsTrue(room.tiles[6, leftRow0].canPlaceObjects,
                "left wide: the extra column must NOT be marked");
        }

        [Test]
        public void CarveDoor_BelowTheCarveThreshold_MarksNothing()
        {
            RoomInstance room = CreateAirRoom();
            DoorCarver.ApplyBorder(room, 1);

            // AS3 `if(param2 < 2) return;` — a blocked door is not an opening and has no slot.
            DoorCarver.CarveDoor(room, 6, (int)DoorQuality.Blocked);

            for (int x = 0; x < WorldConstants.ROOM_WIDTH; x++)
            {
                for (int y = 0; y < WorldConstants.ROOM_HEIGHT; y++)
                {
                    Assert.IsTrue(room.tiles[x, y].canPlaceObjects, $"({x},{y}) must be untouched");
                }
            }
        }

        /// <summary>
        /// Two neighbours only line up when they share a canvas. This pins the invariant that makes a
        /// per-land room size legal: the slot lattice is anchored to the room's own walls (right =
        /// <c>width-1</c>, bottom = <c>height-1</c>) and the rows/columns are absolute tile offsets, so
        /// slot p in one room and slot p+11 in its neighbour carve the same world coordinate as long as
        /// the two canvases are equal — and do not when they are not.
        /// </summary>
        [Test]
        public void CarveDoor_AdjacentRoomsShareTheOpeningRow_WhenTheirCanvasesMatch()
        {
            const int width = 64;
            const int height = 32;

            RoomInstance left = CreateAirRoom(width, height, new Vector3Int(0, 0, 0));
            RoomInstance right = CreateAirRoom(width, height, new Vector3Int(1, 0, 0));
            DoorCarver.ApplyBorder(left, 1);
            DoorCarver.ApplyBorder(right, 1);

            Vector2 leftOrigin = WorldCoordinates.RoomOriginPixel(left);
            Vector2 rightOrigin = WorldCoordinates.RoomOriginPixel(right);
            Assert.AreEqual(width * WorldConstants.TILE_SIZE, rightOrigin.x - leftOrigin.x,
                "Adjacent cells must be exactly one canvas apart");

            for (int p = 0; p <= 5; p++)
            {
                DoorCarver.CarveDoor(left, p, (int)DoorQuality.Narrow);
                DoorCarver.CarveDoor(right, p + 11, (int)DoorQuality.Narrow);

                int as3Row = p * 4 + 3;
                int unityRow = height - 1 - as3Row;

                Assert.AreEqual(TilePhysicsType.Air, left.tiles[width - 1, unityRow].physicsType,
                    $"left room slot {p} must be carved at its own right wall");
                Assert.AreEqual(TilePhysicsType.Air, right.tiles[0, unityRow].physicsType,
                    $"right room slot {p + 11} must be carved at its own left wall");

                float leftWorldY = leftOrigin.y + unityRow * WorldConstants.TILE_SIZE;
                float rightWorldY = rightOrigin.y + unityRow * WorldConstants.TILE_SIZE;
                Assert.That(rightWorldY, Is.EqualTo(leftWorldY).Within(0.001f), $"slot {p} opening rows must coincide in world space");
            }
        }

        [Test]
        public void CarveDoor_AdjacentRoomsDoNotAlign_WhenTheirCanvasesDiffer()
        {
            RoomInstance left = CreateAirRoom(64, 32, new Vector3Int(0, 0, 0));
            RoomInstance right = CreateAirRoom(64, 36, new Vector3Int(1, 0, 0));
            DoorCarver.ApplyBorder(left, 1);
            DoorCarver.ApplyBorder(right, 1);

            DoorCarver.CarveDoor(left, 0, (int)DoorQuality.Narrow);
            DoorCarver.CarveDoor(right, 11, (int)DoorQuality.Narrow);

            Vector2 leftOrigin = WorldCoordinates.RoomOriginPixel(left);
            Vector2 rightOrigin = WorldCoordinates.RoomOriginPixel(right);

            float leftWorldY = leftOrigin.y + (32 - 1 - 3) * WorldConstants.TILE_SIZE;
            float rightWorldY = rightOrigin.y + (36 - 1 - 3) * WorldConstants.TILE_SIZE;

            // Not an endorsement — a guard. If this ever starts passing, some host path has begun
            // compensating for unequal canvases and the "one canvas per land" rule can be revisited.
            Assert.That(rightWorldY, Is.Not.EqualTo(leftWorldY).Within(0.001f),
                "Unequal canvases put the two halves of a door at different world rows");
        }

        // ── Water placement (AS3 Location.as:586 `j >= waterLevel` → Unity Y-up bottom band) ────────

        [TestCase(17, 8, Description = "random_sewer (conf 2) row 1: bottom 8 rows wet (y=0..7)")]
        [TestCase(21, 4, Description = "random_canter (conf 5) row 2: bottom 4 rows wet (y=0..3)")]
        [TestCase(13, 12, Description = "authored wlevel=13: bottom 12 rows wet (y=0..11)")]
        [TestCase(7, 18, Description = "authored wlevel=7: bottom 18 rows wet (y=0..17)")]
        [TestCase(22, 3, Description = "authored wlevel=22: bottom 3 rows wet (y=0..2)")]
        [TestCase(0, 25, Description = "full flood (sewer row 2 / wlevel=0): all 25 rows wet")]
        [TestCase(-1, 25, Description = "negative waterLevel clamps to full flood without OOB")]
        [TestCase(25, 0, Description = "waterLevel == height: no water")]
        [TestCase(100, 0, Description = "default unset waterLevel=100: no water")]
        public void ApplyWaterLevel_MapsAs3TopDownRowToUnityBottomRows(int as3WaterLevel, int expectedWetRows)
        {
            RoomInstance room = CreateAirRoom();

            DoorCarver.ApplyWaterLevel(room, as3WaterLevel);

            for (int y = 0; y < room.height; y++)
            {
                bool expectedWet = y < expectedWetRows;
                Assert.AreEqual(expectedWet, room.tiles[0, y].hasWater,
                    $"waterLevel={as3WaterLevel}, unity y={y} (AS3 j={room.height - 1 - y})");
                Assert.AreEqual(expectedWet, room.tiles[room.width - 1, y].hasWater,
                    $"right edge: waterLevel={as3WaterLevel}, unity y={y}");
            }
        }

        [Test]
        public void ApplyWaterLevel_IsAdditiveAndPreservesIntrinsicWaterTilesAboveWaterline()
        {
            RoomInstance room = CreateAirRoom();
            // Simulate an authored '*' water tile near the ceiling (y = 20, above waterLevel=21 -> y=0..3)
            room.tiles[10, 20].hasWater = true;

            DoorCarver.ApplyWaterLevel(room, 21);

            Assert.IsTrue(room.tiles[10, 20].hasWater, "intrinsic '*' water tile above waterline must survive");
            Assert.IsTrue(room.tiles[10, 0].hasWater, "floor row must be flooded");
            Assert.IsTrue(room.tiles[10, 3].hasWater, "top of Canterlot water band (y=3) must be flooded");
            Assert.IsFalse(room.tiles[10, 4].hasWater, "row above Canterlot water band (y=4) must stay dry");
            Assert.IsFalse(room.tiles[10, 24].hasWater, "ceiling row must stay dry");
        }

        [Test]
        public void ApplyWaterLevel_ZoomedRoom_AppliesBandWithinCeilingAnchoredAuthoredGrid()
        {
            RoomInstance room = CreateAirRoom(144, 75, new Vector3Int(0, 0, 0));
            room.environment.worldScale = 3f; // authoredHeight = 25, yOffset = 50

            DoorCarver.ApplyWaterLevel(room, 17);

            Assert.IsFalse(room.tiles[0, 49].hasWater, "extra zoomed rows below authored grid stay dry");
            for (int y = 50; y <= 57; y++)
            {
                Assert.IsTrue(room.tiles[0, y].hasWater, $"authored bottom band row y={y} must be wet");
            }
            Assert.IsFalse(room.tiles[0, 58].hasWater, "authored row above waterline must be dry");
            Assert.IsFalse(room.tiles[0, 74].hasWater, "ceiling row must be dry");
        }

        [Test]
        public void ResolveEffectiveWaterLevel_RoomWlevelOverridesCellWater_AndCellWaterAppliesWhenUnset()
        {
            Assert.AreEqual(17, RoomSetup.ResolveEffectiveWaterLevel(RoomEnvironment.DefaultNoWaterLevel, 17),
                "sewer cell water=17 applies when room has no authored wlevel");
            Assert.AreEqual(21, RoomSetup.ResolveEffectiveWaterLevel(RoomEnvironment.DefaultNoWaterLevel, 21),
                "canterlot cell water=21 applies when room has no authored wlevel");
            Assert.AreEqual(0, RoomSetup.ResolveEffectiveWaterLevel(RoomEnvironment.DefaultNoWaterLevel, 0),
                "sewer row 2 full flood (0) applies when room has no authored wlevel");
            Assert.AreEqual(13, RoomSetup.ResolveEffectiveWaterLevel(13, 21),
                "authored room wlevel overrides land cell water (AS3 Location.as:299-302 then :434-437)");
            Assert.AreEqual(RoomEnvironment.DefaultNoWaterLevel, RoomSetup.ResolveEffectiveWaterLevel(RoomEnvironment.DefaultNoWaterLevel, -1),
                "unset cell (-1) and unset room (100) stay dry");
        }

        [Test]
        public void FinalizeRoom_AppliesCellWaterToBottomRowsAndUpdatesRoomEnvironment()
        {
            RoomInstance room = CreateAirRoom();
            var template = ScriptableObject.CreateInstance<RoomTemplate>();
            template.environment.waterLevel = RoomEnvironment.DefaultNoWaterLevel;

            RoomSetup.FinalizeRoom(room, template, cellWaterLevel: 21);

            Assert.AreEqual(21, room.environment.waterLevel, "effective cell waterLevel should be recorded on room.environment");
            Assert.IsTrue(room.tiles[10, 0].hasWater, "floor row must be flooded");
            Assert.IsTrue(room.tiles[10, 3].hasWater, "top of Canterlot water band (y=3) must be flooded");
            Assert.IsFalse(room.tiles[10, 4].hasWater, "row above waterline must stay dry");
            Assert.IsFalse(room.tiles[10, 24].hasWater, "ceiling row must NOT be flooded");

            Object.DestroyImmediate(template);
        }

        [Test]
        public void WaterOverlayHelpers_MatchAs3TipWaterFramesAndAlpha()
        {
            Assert.AreEqual(0, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(0, 4), "wtip 0 -> frame 1 (blue)");
            Assert.AreEqual(1, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(1, 4), "wtip 1 -> frame 2 (sewer green)");
            Assert.AreEqual(2, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(2, 4), "wtip 2 -> frame 3 (dark)");
            Assert.AreEqual(3, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(3, 4), "wtip 3 -> frame 4 (canterlot pink)");
            Assert.AreEqual(3, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(99, 4), "out-of-range clamps to last frame");
            Assert.AreEqual(0, PFE.Systems.Map.Rendering.RoomBackdropRenderer.ResolveWaterFrameIndex(-1, 4), "negative clamps to 0");
            Assert.AreEqual(0.6f, PFE.Systems.Map.Rendering.RoomBackdropRenderer.WaterOverlayAlpha, 0.0001f, "AS3 Grafon.as:178 visVoda.alpha");
        }

        private static RoomInstance CreateAirRoom()
        {
            return CreateAirRoom(WorldConstants.ROOM_WIDTH, WorldConstants.ROOM_HEIGHT, new Vector3Int(0, 0, 0));
        }

        private static RoomInstance CreateAirRoom(int width, int height, Vector3Int position)
        {
            RoomInstance room = new RoomInstance
            {
                id = "door_carver_test",
                landPosition = position,
                width = width,
                height = height
            };
            room.InitializeTiles();
            return room;
        }
    }
}
