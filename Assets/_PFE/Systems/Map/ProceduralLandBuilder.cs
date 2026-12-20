using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.ModAPI;
using PFE.Core.Rng;
using PFE.Data.Definitions;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Host-side adapter that translates pure-ModAPI <see cref="ProceduralLandBuildResult"/> and
    /// <see cref="ProceduralLandExpansionResult"/> blueprints into runtime <see cref="RoomTemplate"/>
    /// and <see cref="RoomInstance"/> objects on a <see cref="LandMap"/>.
    /// Keeps mods completely isolated from PFE.View map internals.
    /// </summary>
    public static class ProceduralLandBuilder
    {
        public static bool ApplyBuildResult(
            LandMap landMap,
            ProceduralLandBuildResult result,
            RoomGenerator roomGenerator,
            TileFormDatabase formDatabase,
            Dictionary<Vector3Int, RoomTemplate> outTemplateMap = null,
            IRngService rng = null,
            PFE.Data.Definitions.Campaign.LandDefinition lookLand = null,
            IObjectDefinitionProvider objectDefinitions = null)
        {
            if (landMap == null || result == null || !result.Success)
            {
                return false;
            }

            TileFormDatabase resolvedFormDb = ResolveFormDatabase(roomGenerator, formDatabase);
            var templateMap = outTemplateMap ?? new Dictionary<Vector3Int, RoomTemplate>();
            templateMap.Clear();

            landMap.Initialize(result.BoundsMin, result.BoundsMax);

            // Declare this land's room canvas before anything is positioned in world space. A mod land
            // may build bigger rooms than the authored 48x25; every consumer of
            // WorldConstants.CellSizePixels (room origins, camera, door transitions, land row math)
            // reads it live, so this single call is what makes a per-land canvas work.
            if (result.Rooms != null && result.Rooms.Count > 0)
            {
                ProceduralRoomBlueprint first = result.Rooms[0];
                if (first != null && first.Width > 0 && first.Height > 0)
                {
                    WorldConstants.SetCellSize(first.Width, first.Height);
                }
            }

            var builtRooms = new Dictionary<Vector3Int, RoomInstance>();
            if (result.Rooms != null)
            {
                for (int i = 0; i < result.Rooms.Count; i++)
                {
                    ProceduralRoomBlueprint bp = result.Rooms[i];
                    if (bp == null) continue;

                    RoomTemplate template = ToRoomTemplate(bp, lookLand, objectDefinitions);
                    RoomInstance room = CreateRoomInstance(template, bp.Position, roomGenerator, resolvedFormDb, bp.DifficultyOffset);
                    if (room == null) continue;

                    // Before AddRoom, because AddRoom is what makes the room reachable by coordinate and a
                    // banded land's upper bands are reachable the moment they are registered. See
                    // ProceduralRoomBlueprint.NoMap.
                    room.noMap = bp.NoMap;

                    landMap.AddRoom(room, bp.Position);
                    templateMap[bp.Position] = template;
                    builtRooms[bp.Position] = room;
                }
            }

            // Link symmetric doors between adjacent grid cells.
            //
            // The z loop is the outer one and there is deliberately no z *link* inside it: the host's 22
            // door slots are anchored to a room's own walls, so two rooms on different bands of one cell
            // would be carved through the floor and ceiling — geometry the lattice cannot express and AS3
            // never carved. A band change is a prop the player interacts with (`comein` + `zstep`), not an
            // edge they walk through, which is why the loop only ever tests `(x±1, y, z)` and `(x, y±1, z)`.
            for (int z = result.BoundsMin.z; z < result.BoundsMax.z; z++)
            {
                for (int x = result.BoundsMin.x; x < result.BoundsMax.x; x++)
                {
                    for (int y = result.BoundsMin.y; y < result.BoundsMax.y; y++)
                    {
                        var pos = new Vector3Int(x, y, z);
                        if (!builtRooms.TryGetValue(pos, out RoomInstance currentRoom)) continue;
                        if (!templateMap.TryGetValue(pos, out RoomTemplate currentTemplate)) continue;

                        var rightPos = new Vector3Int(x + 1, y, z);
                        if (builtRooms.TryGetValue(rightPos, out RoomInstance rightRoom) &&
                            templateMap.TryGetValue(rightPos, out RoomTemplate rightTemplate))
                        {
                            LinkRooms(currentRoom, rightRoom, currentTemplate, rightTemplate, vertical: false);
                        }

                        var downPos = new Vector3Int(x, y + 1, z);
                        if (builtRooms.TryGetValue(downPos, out RoomInstance downRoom) &&
                            templateMap.TryGetValue(downPos, out RoomTemplate downTemplate))
                        {
                            LinkRooms(currentRoom, downRoom, currentTemplate, downTemplate, vertical: true);
                        }
                    }
                }
            }

            foreach (var kvp in builtRooms)
            {
                if (templateMap.TryGetValue(kvp.Key, out RoomTemplate template))
                {
                    RoomPopulator.PopulateRoom(kvp.Value, template, kvp.Value.difficulty, rng,
                        objectDefinitions: objectDefinitions);
                }
            }

            if (landMap.HasRoom(result.StartRoomPosition))
            {
                landMap.SwitchRoom(result.StartRoomPosition);
            }
            else if (builtRooms.Count > 0)
            {
                foreach (var pos in builtRooms.Keys)
                {
                    landMap.SwitchRoom(pos);
                    break;
                }
            }

            return true;
        }

        public static bool ApplyExpansion(
            LandMap landMap,
            ProceduralLandExpansionResult expansion,
            RoomGenerator roomGenerator,
            TileFormDatabase formDatabase,
            Dictionary<Vector3Int, RoomTemplate> templateMap,
            IRngService rng = null,
            PFE.Data.Definitions.Campaign.LandDefinition lookLand = null,
            IObjectDefinitionProvider objectDefinitions = null)
        {
            if (landMap == null || expansion == null || !expansion.Expanded || templateMap == null)
            {
                return false;
            }

            if (expansion.NewRooms == null || expansion.NewRooms.Count == 0)
            {
                return false;
            }

            TileFormDatabase resolvedFormDb = ResolveFormDatabase(roomGenerator, formDatabase);
            var newlyBuilt = new List<(Vector3Int pos, RoomInstance room, RoomTemplate template)>();

            for (int i = 0; i < expansion.NewRooms.Count; i++)
            {
                ProceduralRoomBlueprint bp = expansion.NewRooms[i];
                if (bp == null || landMap.HasRoom(bp.Position)) continue;

                RoomTemplate template = ToRoomTemplate(bp, lookLand, objectDefinitions);
                RoomInstance room = CreateRoomInstance(template, bp.Position, roomGenerator, resolvedFormDb, bp.DifficultyOffset);
                if (room == null) continue;

                room.noMap = bp.NoMap;

                landMap.AddRoom(room, bp.Position);
                templateMap[bp.Position] = template;
                newlyBuilt.Add((bp.Position, room, template));
            }

            if (newlyBuilt.Count == 0)
            {
                return false;
            }

            // Stitch new rooms against all existing/new neighbors without modifying existing room entities.
            for (int i = 0; i < newlyBuilt.Count; i++)
            {
                (Vector3Int pos, RoomInstance room, RoomTemplate template) = newlyBuilt[i];

                var leftPos = new Vector3Int(pos.x - 1, pos.y, pos.z);
                RoomInstance leftRoom = landMap.GetRoom(leftPos);
                if (leftRoom != null && templateMap.TryGetValue(leftPos, out RoomTemplate leftTemplate))
                {
                    LinkRooms(leftRoom, room, leftTemplate, template, vertical: false);
                }

                var rightPos = new Vector3Int(pos.x + 1, pos.y, pos.z);
                RoomInstance rightRoom = landMap.GetRoom(rightPos);
                if (rightRoom != null && templateMap.TryGetValue(rightPos, out RoomTemplate rightTemplate))
                {
                    LinkRooms(room, rightRoom, template, rightTemplate, vertical: false);
                }

                var abovePos = new Vector3Int(pos.x, pos.y - 1, pos.z);
                RoomInstance aboveRoom = landMap.GetRoom(abovePos);
                if (aboveRoom != null && templateMap.TryGetValue(abovePos, out RoomTemplate aboveTemplate))
                {
                    LinkRooms(aboveRoom, room, aboveTemplate, template, vertical: true);
                }

                var belowPos = new Vector3Int(pos.x, pos.y + 1, pos.z);
                RoomInstance belowRoom = landMap.GetRoom(belowPos);
                if (belowRoom != null && templateMap.TryGetValue(belowPos, out RoomTemplate belowTemplate))
                {
                    LinkRooms(room, belowRoom, template, belowTemplate, vertical: true);
                }
            }

            for (int i = 0; i < newlyBuilt.Count; i++)
            {
                RoomPopulator.PopulateRoom(newlyBuilt[i].room, newlyBuilt[i].template, newlyBuilt[i].room.difficulty, rng,
                    objectDefinitions: objectDefinitions);
            }

            landMap.minBounds = expansion.NewBoundsMin;
            landMap.maxBounds = expansion.NewBoundsMax;
            return true;
        }

        /// <summary>
        /// Translate one blueprint into a <see cref="RoomTemplate"/>.
        /// </summary>
        /// <param name="bp">The provider's room.</param>
        /// <param name="lookLand">
        /// The authored land that defines this biome's look, when the caller resolved one — see
        /// <c>CampaignCatalog.GetBiomeLand</c>. Used <b>only as a fallback</b>, for the one environment
        /// field a provider can legitimately leave blank: an empty <c>BackgroundWall</c>. A room with no
        /// backwall draws the camera's clear colour where the wall should be, so "unset" must never reach
        /// the renderer — and the biome's own backwall is the right answer, because it is the wall the
        /// biome's windows and holes were authored against. A value the provider sets always wins, which
        /// is what keeps a mod free to override one room without re-declaring the biome.
        /// </param>
        /// <param name="objectDefinitions">
        /// Optional lookup to resolve each <see cref="ObjectSpawnData.definition"/>; defaults to
        /// <see cref="ResourcesObjectDefinitionProvider.Shared"/> so every mod-placed prop, wall fixture,
        /// door, hatch, trap, and enemy receives its canonical size, wall flag, and placement bucket.
        /// </param>
        public static RoomTemplate ToRoomTemplate(
            ProceduralRoomBlueprint bp,
            PFE.Data.Definitions.Campaign.LandDefinition lookLand = null,
            IObjectDefinitionProvider objectDefinitions = null)
        {
            if (bp == null) throw new ArgumentNullException(nameof(bp));

            IObjectDefinitionProvider objDefs = objectDefinitions ?? ResourcesObjectDefinitionProvider.Shared;

            var template = ScriptableObject.CreateInstance<RoomTemplate>();
            string roomName = !string.IsNullOrEmpty(bp.RoomId)
                ? bp.RoomId
                // `z` belongs in the fallback. A banded provider stacks several rooms on one (x, y), and
                // omitting z makes every band of a cell resolve to the same id — duplicate `room.id`, one
                // RoomKey for four rooms. A provider that sets RoomId hides this; one that does not would
                // have had its upper bands silently overwrite the lower ones.
                : $"mod_{bp.Archetype}_{bp.Position.x}_{bp.Position.y}_{bp.Position.z}";
            template.id = roomName;
            template.name = roomName;
            template.type = !string.IsNullOrEmpty(bp.Archetype) ? bp.Archetype : "pass";
            template.fixedPosition = bp.Position;
            template.difficultyLevel = Mathf.Clamp(bp.Danger, 0, 20);
            template.allowRandom = false;
            template.maxInstances = 1;
            template.tileDataString = bp.TileDataString ?? string.Empty;

            // The provider's canvas, or the authored grid when it declares none. Every blueprint in
            // one land must carry the same size; the host's door slots are anchored to the room's own
            // walls, so unequal neighbours would carve at different world positions.
            template.width = bp.Width > 0 ? bp.Width : WorldConstants.ROOM_WIDTH;
            template.height = bp.Height > 0 ? bp.Height : WorldConstants.ROOM_HEIGHT;
            int roomHeight = template.height;

            template.doorQuality = new int[24];
            if (bp.DoorPorts != null)
            {
                for (int i = 0; i < bp.DoorPorts.Length && i < 22; i++)
                {
                    template.doorQuality[i] = bp.DoorPorts[i];
                }
            }

            // RoomTemplate stores objects, spawnPoints, and backgroundDecorations in canonical AS3
            // top-down row space (0 = ceiling), matching AS3ToUnityConverter and base-game .asset
            // rooms. Every downstream consumer (RoomPopulator, RoomSetup/SpawnPoint, RoomBackdropRenderer)
            // performs the single AS3 -> Unity Y-up flip at runtime.
            template.objects = new List<ObjectSpawnData>();
            if (bp.Objects != null)
            {
                for (int i = 0; i < bp.Objects.Count; i++)
                {
                    ProceduralObjectSpawn obj = bp.Objects[i];
                    if (obj == null) continue;
                    objDefs.TryGetObject(obj.Id, out MapObjectDefinition def);
                    template.objects.Add(new ObjectSpawnData
                    {
                        id = obj.Id,
                        type = obj.Type,
                        definition = def,
                        tileCoord = obj.As3TileCoord,
                        parameters = obj.Parameters ?? string.Empty
                    });
                }
            }

            template.spawnPoints = new List<SpawnPointData>();
            if (bp.HasPlayerSpawn)
            {
                template.spawnPoints.Add(new SpawnPointData
                {
                    tileCoord = bp.As3PlayerSpawn,
                    type = SpawnType.Player
                });
            }
            else
            {
                template.spawnPoints.Add(new SpawnPointData
                {
                    tileCoord = new Vector2Int(4, roomHeight - 5),
                    type = SpawnType.Player
                });
            }

            template.backgroundDecorations = new List<BackgroundDecorationData>();
            if (bp.BackgroundDecorations != null)
            {
                for (int i = 0; i < bp.BackgroundDecorations.Count; i++)
                {
                    ProceduralBackDecoration back = bp.BackgroundDecorations[i];
                    if (back == null) continue;
                    template.backgroundDecorations.Add(new BackgroundDecorationData
                    {
                        id = back.Id,
                        tileCoord = back.As3TileCoord
                    });
                }
            }

            template.environment = new RoomEnvironmentData();
            if (bp.Environment != null)
            {
                template.environment.borderType = bp.Environment.BorderType;
                template.environment.musicTrack = bp.Environment.MusicTrack ?? "music_0";
                template.environment.colorScheme = bp.Environment.ColorScheme ?? string.Empty;
                template.environment.hasSky = bp.Environment.HasSky;

                // Empty means "the biome decides", not "no wall": `RoomBackdropRenderer` treats an empty
                // name as `getObj("")` == null and falls back to `tBackWall` (Grafon.as:735-739), which is
                // an opaque concrete wall — the wrong wall for a biome whose backwall is, say, a window
                // wall you are meant to see the land's `fon` through. See ToRoomTemplate's `lookLand`.
                string backwall = bp.Environment.BackgroundWall;
                if (string.IsNullOrEmpty(backwall) && lookLand != null && !bp.Environment.HasSky)
                {
                    backwall = lookLand.backwallTexture;
                }
                template.environment.backgroundWall = backwall ?? string.Empty;
                template.environment.waterType = bp.Environment.WaterType;
                template.environment.radiation = bp.Environment.Radiation;
                template.environment.waterRadiation = bp.Environment.WaterRadiation;
                template.environment.visibilityMultiplier = bp.Environment.VisibilityMultiplier > 0f
                    ? bp.Environment.VisibilityMultiplier
                    : 1f;
                template.environment.darkness = bp.Environment.Darkness;
            }

            return template;
        }

        private static RoomInstance CreateRoomInstance(
            RoomTemplate template,
            Vector3Int position,
            RoomGenerator roomGenerator,
            TileFormDatabase formDatabase,
            float difficultyOffset = 0f)
        {
            if (roomGenerator != null && roomGenerator.FormDatabase != null)
            {
                LocationBuildContext? cellContext = null;
                if (difficultyOffset != 0f)
                {
                    LocationBuildContext baseCtx = roomGenerator.BuildContext;
                    cellContext = new LocationBuildContext(
                        biome: baseCtx.Biome,
                        landConfig: baseCtx.LandConfig,
                        landDifLevel: baseCtx.LandDifLevel,
                        difficultyOffset: baseCtx.DifficultyOffset + difficultyOffset,
                        noHolesPlace: baseCtx.NoHolesPlace,
                        postMusic: baseCtx.PostMusic);
                }
                return roomGenerator.GenerateRoom(template, position, cellContext);
            }

            var generator = new RoomGenerator(formDatabase);
            return generator.GenerateRoom(template, position);
        }

        private static TileFormDatabase ResolveFormDatabase(RoomGenerator roomGenerator, TileFormDatabase explicitDb)
        {
            if (explicitDb != null)
            {
                explicitDb.Initialize();
                return explicitDb;
            }

            if (roomGenerator?.FormDatabase != null)
            {
                roomGenerator.FormDatabase.Initialize();
                return roomGenerator.FormDatabase;
            }

            TileFormDatabase fallback = ScriptableObject.CreateInstance<TileFormDatabase>();
            fallback.Initialize();
            return fallback;
        }

        public static void LinkRooms(
            RoomInstance roomA,
            RoomInstance roomB,
            RoomTemplate templateA,
            RoomTemplate templateB,
            bool vertical)
        {
            int startP = vertical ? 6 : 0;
            int endP = vertical ? 10 : 5;

            for (int p = startP; p <= endP; p++)
            {
                int pTarget = p + 11;
                int qualityA = templateA.doorQuality != null && p < templateA.doorQuality.Length ? templateA.doorQuality[p] : 0;
                int qualityB = templateB.doorQuality != null && pTarget < templateB.doorQuality.Length ? templateB.doorQuality[pTarget] : 0;
                int amount = Math.Min(qualityA, qualityB);
                if (amount < 2) continue;

                DoorInstance doorA = roomA.doors.Find(d => d.doorIndex == p);
                DoorInstance doorB = roomB.doors.Find(d => d.doorIndex == pTarget);

                if (doorA != null && doorB != null)
                {
                    doorA.isActive = true;
                    doorA.quality = (DoorQuality)amount;
                    doorA.targetRoomPosition = roomB.landPosition;
                    doorA.targetDoorIndex = pTarget;

                    doorB.isActive = true;
                    doorB.quality = (DoorQuality)amount;
                    doorB.targetRoomPosition = roomA.landPosition;
                    doorB.targetDoorIndex = p;

                    DoorCarver.CarveDoor(roomA, p, amount);
                    DoorCarver.CarveDoor(roomB, pTarget, amount);
                }
            }
        }
    }
}
