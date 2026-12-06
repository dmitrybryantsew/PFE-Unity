using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core;
using PFE.Mods.RandomRooms.Unity;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using UnityEditor;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Tests.EditMode
{
    /// <summary>
    /// End-to-end host-seam integration tests exercising the full materialization pipeline:
    /// RandomRoomsLandProvider -> WorldBuilder.BeginExternalLand -> ProceduralLandBuilder.ApplyBuildResult
    /// -> RoomGenerator -> DoorCarver -> RoomPopulator -> RoomSetup.
    ///
    /// Guards against the host-seam regressions that blueprint-only unit tests could not see:
    /// double Y-flipping, unresolved MapObjectDefinitions, floating floor props, ghost "player" props,
    /// misclassified Mane enemies, open void perimeter holes, solid vertical door triggers, and
    /// unscaled enemy levels.
    /// </summary>
    [TestFixture]
    public class Phase7HostSeamTests
    {
        private TileFormDatabase _formDb;
        private CampaignCatalog _catalog;

        [OneTimeSetUp]
        public void OneTimeSetup()
        {
            _formDb = AssetDatabase.LoadAssetAtPath<TileFormDatabase>("Assets/_PFE/Data/TileFormDatabase.asset");
            if (_formDb != null) _formDb.Initialize();

            string[] guids = AssetDatabase.FindAssets("t:CampaignCatalog");
            if (guids != null && guids.Length > 0)
            {
                _catalog = AssetDatabase.LoadAssetAtPath<CampaignCatalog>(AssetDatabase.GUIDToAssetPath(guids[0]));
            }
        }

        [TearDown]
        public void TearDown()
        {
            WorldConstants.ResetCellSize();
        }

        [TestCase("plant", 0, 1)]
        [TestCase("sewer", 10, 1)]
        [TestCase("stable", 12, 1)]
        [TestCase("mane", 15, 1)]
        [TestCase("mane", 24, 25)]
        [TestCase("plant", 24, 25)]
        public void MaterializedLand_GroundsProps_ResolvesDefinitions_AndScalesEnemies(
            string biome, int expectedMinEnemyLevel, int playerLevel)
        {
            Assert.IsNotNull(_formDb, "TileFormDatabase.asset must be loadable in EditMode");

            LandDefinition biomeLand = _catalog != null ? _catalog.GetBiomeLand(biome) : null;
            if (biomeLand == null)
            {
                biomeLand = Resources.Load<LandDefinition>($"Campaign/Lands/random_{biome}");
            }
            Assert.IsNotNull(biomeLand, $"Authored random_{biome} LandDefinition must exist");

            var landMap = new LandMap();
            var roomGen = new RoomGenerator(_formDb);
            // WorldBuilder's constructor is the RNG/seed injection seam only; the map and generator go
            // through Initialize. `BeginExternalLand` dereferences `roomGenerator`
            // (WorldBuilder.cs:976,981), so the map/generator pair must be installed first.
            var worldBuilder = new WorldBuilder();
            worldBuilder.Initialize(landMap, roomGen, new List<RoomTemplate>());

            int runDifficulty = DifficultyRules.RunDifficulty(firstRoomSeen: playerLevel > 1, playerLevel: playerLevel);
            LocationBuildContext ctx = worldBuilder.BeginExternalLand(biomeLand, "random_rooms", 0, runDifficulty);

            var provider = new RandomRoomsLandProvider(new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "2",
                    [RandomRoomsLandProvider.SettingLandHeight] = "2",
                    [RandomRoomsLandProvider.SettingEndlessGrowth] = "false",
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "48",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "25"
                }
            });

            ProceduralLandBuildResult build = provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = "random_rooms",
                Biome = biome,
                Seed = 1337u,
                LandDifficulty = ctx.LandDifLevel,
                PlayerLevel = playerLevel
            });

            var templates = new Dictionary<Vector3Int, RoomTemplate>();
            bool ok = ProceduralLandBuilder.ApplyBuildResult(
                landMap, build, roomGen, _formDb, templates, lookLand: biomeLand);
            Assert.IsTrue(ok);

            int totalUnits = 0;
            int checkedFloorProps = 0;

            foreach (var kvp in templates)
            {
                RoomInstance room = landMap.GetRoom(kvp.Key);
                RoomTemplate tpl = kvp.Value;
                Assert.IsNotNull(room);

                // 1. Enemy level honors the biome floor and player level scaling.
                Assert.GreaterOrEqual(room.difficulty.enemyLevel, expectedMinEnemyLevel,
                    $"{biome} room {kvp.Key} enemyLevel {room.difficulty.enemyLevel} fell below expected floor {expectedMinEnemyLevel}");

                // 2. Zero ghost "player" objects spawned into room.objects.
                foreach (var obj in room.objects)
                {
                    Assert.AreNotEqual("player", obj.objectId,
                        $"Ghost 'player' map object spawned in {biome} room {kvp.Key}");
                }

                // 3. Player spawn resolves in Air directly above a supporting tile (no double Y-flip).
                Vector2 spawnPx = RoomSetup.FindPlayerSpawnPixels(room);
                int spawnX = Mathf.FloorToInt(spawnPx.x / WorldConstants.TILE_SIZE);
                int spawnY = Mathf.FloorToInt(spawnPx.y / WorldConstants.TILE_SIZE);
                TileData spawnTile = room.GetTileAtCoord(new Vector2Int(spawnX, spawnY));
                Assert.IsNotNull(spawnTile, $"Spawn pixel {spawnPx} fell outside room {kvp.Key}");
                Assert.AreEqual(TilePhysicsType.Air, spawnTile.physicsType,
                    $"Player spawn landed inside solid tile at ({spawnX},{spawnY}) in {biome} room {kvp.Key}");

                // 4. Every floor-mounted furniture prop sits directly on solid/platform support (no double Y-flip).
                foreach (var obj in room.objects)
                {
                    if (!RRFurnish.OBJECTS.TryGetValue(obj.objectId, out int[] dims) || dims[2] != 0) continue;
                    int tx = Mathf.FloorToInt(obj.position.x / WorldConstants.TILE_SIZE);
                    int ty = Mathf.FloorToInt(obj.position.y / WorldConstants.TILE_SIZE);
                    TileData below = room.GetTileAtCoord(new Vector2Int(tx, ty - 1));
                    Assert.IsNotNull(below, $"Floor prop '{obj.objectId}' at ({tx},{ty}) has no tile below in {biome}");
                    // A destructible wall is still `Wall` — destructibility is `indestructible` /
                    // `hitPoints` (`TileData.IsDamageable`), never a physics type, so there is no
                    // separate `Destructible` member to test for.
                    bool supported = below.physicsType == TilePhysicsType.Wall ||
                                     below.physicsType == TilePhysicsType.Platform;
                    Assert.IsTrue(supported,
                        $"Floor prop '{obj.objectId}' at unity tile ({tx},{ty}) is floating over {below.physicsType} in {biome} room {kvp.Key}");
                    checkedFloorProps++;
                }

                // 5. All active vertical doors have tilePosition on Air (never solid Wall).
                foreach (var door in room.doors)
                {
                    if (!door.isActive) continue;
                    TileData doorTile = room.GetTileAtCoord(door.tilePosition);
                    Assert.IsNotNull(doorTile);
                    Assert.AreNotEqual(TilePhysicsType.Wall, doorTile.physicsType,
                        $"Active door {door.doorIndex} ({door.side}) tilePosition {door.tilePosition} is inside solid Wall!");
                }

                // 6. All background decorations stay within interior bounds and ceiling lights have ceiling support.
                foreach (var back in room.backgroundDecorations)
                {
                    if (!RRFurnish.BACKS.TryGetValue(back.decorationId, out int[] bdims)) continue;
                    int bw = bdims[0];
                    int bh = bdims[1];
                    Assert.GreaterOrEqual(back.tileCoord.x, 1, $"Back '{back.decorationId}' x={back.tileCoord.x} hits left border");
                    Assert.LessOrEqual(back.tileCoord.x + bw - 1, room.width - 2, $"Back '{back.decorationId}' overflows right border");
                    Assert.GreaterOrEqual(back.tileCoord.y, 1, $"Back '{back.decorationId}' y={back.tileCoord.y} hits top border");
                    Assert.LessOrEqual(back.tileCoord.y + bh - 1, room.height - 2, $"Back '{back.decorationId}' overflows bottom border");

                    if (back.decorationId.StartsWith("light") || back.decorationId.StartsWith("stlight"))
                    {
                        int unityCeilingY = WorldCoordinates.As3RowToUnityRow(back.tileCoord.y - 1, room.height);
                        TileData ceilTile = room.GetTileAtCoord(new Vector2Int(back.tileCoord.x, unityCeilingY));
                        Assert.IsNotNull(ceilTile);
                        Assert.AreEqual(TilePhysicsType.Wall, ceilTile.physicsType,
                            $"Ceiling light '{back.decorationId}' at AS3 ({back.tileCoord.x},{back.tileCoord.y}) floats without solid ceiling above");
                    }
                }

                totalUnits += room.units.Count;
            }

            Assert.Greater(totalUnits, 0, $"{biome} land must materialize real units (not static props)");
            Assert.Greater(checkedFloorProps, 0, $"{biome} land must materialize floor props");
        }

        [Test]
        public void ProfileLand_200x100_HasSealedPerimeter_NoDoubleFlip_AndBuildsFast()
        {
            Assert.IsNotNull(_formDb);

            var provider = new RandomRoomsLandProvider();
            var sw = Stopwatch.StartNew();
            ProceduralLandBuildResult build = provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = RandomRoomsLandProvider.ProfileLandId,
                Biome = "mane",
                Seed = RandomRoomsLandProvider.DefaultProfileSeed,
                LandDifficulty = 15f,
                PlayerLevel = 15
            });
            sw.Stop();

            Assert.IsTrue(build.Success);
            Assert.AreEqual(1, build.Rooms.Count);
            Assert.Less(sw.ElapsedMilliseconds, 500,
                $"200x100 rr_profile build took {sw.ElapsedMilliseconds} ms (target < 500 ms)");

            ProceduralRoomBlueprint bp = build.Rooms[0];
            for (int p = 0; p < 22; p++)
            {
                Assert.AreEqual(0, bp.DoorPorts[p], $"1x1 rr_profile must have zero open perimeter ports (slot {p})");
            }

            var landMap = new LandMap();
            var roomGen = new RoomGenerator(_formDb);
            // WorldBuilder's constructor is the RNG/seed injection seam only; the map and generator go
            // through Initialize. `BeginExternalLand` dereferences `roomGenerator`
            // (WorldBuilder.cs:976,981), so the map/generator pair must be installed first.
            var worldBuilder = new WorldBuilder();
            worldBuilder.Initialize(landMap, roomGen, new List<RoomTemplate>());
            LandDefinition maneLand = _catalog != null ? _catalog.GetBiomeLand("mane") : null;
            worldBuilder.BeginExternalLand(maneLand, RandomRoomsLandProvider.ProfileLandId, 0, 14);

            bool ok = ProceduralLandBuilder.ApplyBuildResult(landMap, build, roomGen, _formDb, lookLand: maneLand);
            Assert.IsTrue(ok);

            RoomInstance room = landMap.currentRoom;
            Assert.IsNotNull(room);
            Assert.AreEqual(200, room.width);
            Assert.AreEqual(100, room.height);

            // Outer perimeter must be 100% sealed (no void holes).
            for (int x = 0; x < room.width; x++)
            {
                Assert.AreEqual(TilePhysicsType.Wall, room.tiles[x, 0].physicsType, $"Bottom perimeter hole at x={x}");
                Assert.AreEqual(TilePhysicsType.Wall, room.tiles[x, room.height - 1].physicsType, $"Top perimeter hole at x={x}");
            }
            for (int y = 0; y < room.height; y++)
            {
                Assert.AreEqual(TilePhysicsType.Wall, room.tiles[0, y].physicsType, $"Left perimeter hole at y={y}");
                Assert.AreEqual(TilePhysicsType.Wall, room.tiles[room.width - 1, y].physicsType, $"Right perimeter hole at y={y}");
            }

            Assert.Greater(room.units.Count, 20, "200x100 Mane profile room must spawn real units");
            Assert.GreaterOrEqual(room.difficulty.enemyLevel, 15, "Mane profile room must honor Mane difficulty floor");
        }

        [Test]
        public void Showroom_IsPeaceful_AndHasSealedOuterEdges()
        {
            Assert.IsNotNull(_formDb);
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = RandomRoomsLandProvider.ShowroomLandId,
                Biome = "stable",
                Seed = 5555u
            });

            var landMap = new LandMap();
            var roomGen = new RoomGenerator(_formDb);
            bool ok = ProceduralLandBuilder.ApplyBuildResult(landMap, build, roomGen, _formDb);
            Assert.IsTrue(ok);

            foreach (ProceduralRoomBlueprint bp in build.Rooms)
            {
                RoomInstance room = landMap.GetRoom(bp.Position);
                Assert.IsNotNull(room);
                Assert.AreEqual(0, room.units.Count, $"Showroom cell {bp.Position} must be peaceful (0 enemies)");

                if (bp.Position.x == build.BoundsMax.x - 1)
                {
                    for (int p = 0; p < 6; p++) Assert.AreEqual(0, bp.DoorPorts[p], "Showroom right outer edge must be sealed");
                }
                if (bp.Position.y == build.BoundsMax.y - 1)
                {
                    for (int p = 6; p < 11; p++) Assert.AreEqual(0, bp.DoorPorts[p], "Showroom bottom outer edge must be sealed");
                }
            }
        }

        private sealed class StubSettings : IModSettings
        {
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>();
            public int GetInt(string key, int fallback = 0) =>
                Values.TryGetValue(key, out string v) && int.TryParse(v, out int i) ? i : fallback;
            public float GetFloat(string key, float fallback = 0f) =>
                Values.TryGetValue(key, out string v) && float.TryParse(v, out float f) ? f : fallback;
            public bool GetBool(string key, bool fallback = false) =>
                Values.TryGetValue(key, out string v) && bool.TryParse(v, out bool b) ? b : fallback;
            public string GetString(string key, string fallback = "") =>
                Values.TryGetValue(key, out string v) ? v : fallback;
        }
    }
}
