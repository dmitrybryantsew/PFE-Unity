using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Core;
using PFE.Data;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Loot;
using PFE.Systems.Map.Generation;

namespace PFE.Systems.Map
{
    /// <summary>
    /// World builder - procedural world generation.
    /// From AS3: Land.buildRandomLand(), Land.buildSpecifLand()
    /// </summary>
    public class WorldBuilder
    {
        private LandMap landMap;
        private RoomGenerator roomGenerator;
        private List<RoomTemplate> allTemplates;
        private PfeDebugSettings _debugSettings;

        // World configuration
        private Vector3Int minBounds;
        private Vector3Int maxBounds;
        private int landStage;
        private bool hasRoofTemplates;
        private bool loggedMissingRoofWarning;

        // Starting position
        private Vector3Int startPosition;
        private PFE.Core.Rng.IRngService _rng;

        /// <summary>
        /// The world's generation root. Every land stream is derived from it, so the map a peer builds
        /// is a function of the save's seed rather than of the build order in this process.
        /// </summary>
        private readonly PFE.Core.Rng.IWorldSeed _worldSeed;

        /// <summary>
        /// The synthetic land id the legacy <see cref="BuildRandomWorld"/> path keys its stream with.
        /// Deliberately not a real land id: the boot-time builder draws from every loaded template, so
        /// its map is a different shape from any land's and must not share that land's stream.
        /// </summary>
        public const string RandomWorldLandId = "random-world";

        /// <summary>
        /// Prob rooms already built this run, by id — AS3 <c>this.probs[id] != null</c>
        /// (<c>Land.as:821</c>). Reset per land build, because AS3's <c>probs</c> map is per
        /// <c>Land</c> instance and a land is rebuilt on every descent.
        /// </summary>
        private readonly HashSet<string> _builtProbRooms = new HashSet<string>(StringComparer.Ordinal);

        private bool _loggedMissingProbContext;

        /// <summary>
        /// Supplies the detached prob-room collection and the run's completion record — the two things
        /// <c>Land.newRandomProb</c> needs that a land does not carry. See <see cref="IProbDoorContext"/>.
        ///
        /// <para><b>Left null by default, and that is the safe direction.</b> With no context no prob door
        /// is placed, which is exactly the behaviour before this existed. A caller that has both the
        /// <c>prob</c> land's rooms and the trigger store sets it; the alternative — a door placed with no
        /// room behind it — is an interactive object that visibly does nothing.</para>
        /// </summary>
        public IProbDoorContext ProbContext { get; set; }

        [VContainer.Inject]
        public WorldBuilder(PFE.Core.Rng.IRngService rng = null,
            PFE.Core.Rng.IWorldSeed worldSeed = null)
        {
            _worldSeed = worldSeed ?? PFE.Core.Rng.WorldSeed.Default;
            _rng = rng != null ? rng.GetStream(PFE.Core.Rng.RngStream.Spawn) : new PFE.Core.Rng.PcgRngService().GetStream(PFE.Core.Rng.RngStream.Spawn);
        }

        /// <summary>
        /// Initialize world builder.
        /// </summary>
        public void Initialize(LandMap map, RoomGenerator generator, List<RoomTemplate> templates, PfeDebugSettings debugSettings = null, PFE.Core.Rng.IRngService rng = null)
        {
            landMap = map;
            roomGenerator = generator;
            allTemplates = templates;
            _debugSettings = debugSettings;
            if (rng != null) _rng = rng.GetStream(PFE.Core.Rng.RngStream.Spawn);

            // Set default bounds (4x6x1 world like AS3)
            minBounds = new Vector3Int(0, 0, 0);
            maxBounds = new Vector3Int(4, 6, 1);
            startPosition = new Vector3Int(0, 0, 0);
            landStage = 1;
            hasRoofTemplates = false;
            loggedMissingRoofWarning = false;
        }

        /// <summary>
        /// Build random world (procedural generation).
        /// From AS3: Land.buildRandomLand()
        /// </summary>
        /// <param name="locationContext">
        /// The land these rooms belong to, or <c>null</c> for "no land known".
        ///
        /// <para><b>Reset, not inherited, and that matters.</b> <c>roomGenerator</c> is a shared instance,
        /// so a context left over from a previous <c>BuildLand</c> would be picked up here — the rooms
        /// would be given the biome and difficulty of a land they are not part of. Passing <c>null</c>
        /// therefore actively clears it. This method is the boot-time builder reached from
        /// <c>GameManager.BuildWorldAsync</c>, which has no <c>LandDefinition</c> at all (it draws from
        /// every loaded template), so <c>null</c> is the normal case here — see
        /// <see cref="LocationBuildContext.None"/>.</para>
        /// </param>
        public bool BuildRandomWorld(
            int stage = 1,
            Vector3Int? customMin = null,
            Vector3Int? customMax = null,
            LocationBuildContext? locationContext = null)
        {
            if (allTemplates == null || allTemplates.Count == 0)
            {
                Debug.LogError("[WorldBuilder] No room templates available");
                return false;
            }

            roomGenerator.ConfigureLocation(locationContext ?? LocationBuildContext.None);

            // This path has no LandDefinition, so it has no land id — but it still builds a whole
            // world, and a whole world still has to agree between two machines. A fixed synthetic land
            // id keyed by the stage gives it the same determinism a real land gets, instead of leaving
            // it on the constructor's shared cursor.
            _rng = PFE.Core.Rng.WorldRng.ForLand(_worldSeed, RandomWorldLandId, stage);
            roomGenerator.ConfigureLandStream(_rng);
            LootRuntime.LandRng = _rng;

            // Apply custom bounds if provided
            minBounds = customMin ?? minBounds;
            maxBounds = customMax ?? maxBounds;
            landStage = stage;
            loggedMissingRoofWarning = false;
            hasRoofTemplates = HasTemplateType("roof");

            // Initialize land map
            landMap.Initialize(minBounds, maxBounds);
            MapIntegrityDiagnostics.LogBuildPath("Random", allTemplates.Count, minBounds, maxBounds, _debugSettings);

            // Reset room generator usage counts
            roomGenerator.ResetUsageCounts();

            MapGenerationDiagnostics.LogTemplateSummary(
                allTemplates,
                stage,
                minBounds,
                maxBounds,
                roomGenerator != null && roomGenerator.IsPrototypeMode,
                _debugSettings);

            // Generate rooms for each position
            for (int x = minBounds.x; x < maxBounds.x; x++)
            {
                for (int y = minBounds.y; y < maxBounds.y; y++)
                {
                    Vector3Int position = new Vector3Int(x, y, 0);

                    // Determine room type based on position
                    RoomTemplate template = SelectRoomForPosition(position, stage);

                    if (template == null)
                    {
                        Debug.LogWarning($"[WorldBuilder] Could not select room for position {position}");
                        continue;
                    }

                    // Generate room
                    RoomInstance room = roomGenerator.GenerateRoom(template, position);
                    landMap.AddRoom(room, position);
                    MapIntegrityDiagnostics.LogRoomSnapshot("GeneratedRandomRoom", room, template, _debugSettings);

                    // The cell's z = 1 interior, when the template declares one. It MUST land in the room
                    // grid, not the special-room bucket, or the Z door has nothing to toggle to — see
                    // BuildBackgroundLayer.
                    BuildBackgroundLayer(room, template, position, _debugSettings);
                }
                
            }

            // Build door connections
            BuildDoorConnections();
            RoomSetup.FinalizeAllRooms(landMap, allTemplates, _debugSettings, _rng);
            // Activate starting room
            if (landMap.HasRoom(startPosition))
            {
                landMap.SwitchRoom(startPosition);
            }
            else
            {
                Debug.LogError($"[WorldBuilder] Starting room at {startPosition} was not created");
                return false;
            }

            if (_debugSettings?.LogWorldBuilderSummary != false)
                Debug.Log($"[WorldBuilder] Built random world: {landMap.GetRoomCount()} rooms, bounds {minBounds} to {maxBounds}");
            return true;
        }

        /// <summary>
        /// Build specific world (hand-crafted level).
        /// From AS3: Land.buildSpecifLand()
        /// </summary>
        /// <param name="locationContext">
        /// The land these rooms belong to, or <c>null</c> for "no land known" — which also clears any
        /// context left on the shared generator by a previous build. See
        /// <see cref="BuildRandomWorld"/>'s parameter of the same name for why the reset matters.
        /// </param>
        public bool BuildSpecificWorld(
            List<RoomTemplate> levelTemplates,
            Vector3Int? preferredStartPosition = null,
            LocationBuildContext? locationContext = null)
        {
            if (levelTemplates == null || levelTemplates.Count == 0)
            {
                Debug.LogError("[WorldBuilder] No level templates provided");
                return false;
            }

            // Re-point the builder's shared template list at THIS build's collection.
            //
            // `allTemplates` is what the two post-passes read: `BuildDoorConnections` pairs door
            // instances through it (:654-669) and `FinalizeSpecificAllRooms` resolves each room's
            // `templateId` against it (:289). It was only ever assigned by `Initialize` (boot, with
            // EVERY collection's templates) and by `BuildLand` (which sets it to the ONE land being
            // built, :931). `BuildSpecificWorld` — the authored-land path — assigned neither, so a
            // direct caller inherited whatever the previous build left behind.
            //
            // The consequence is route-dependent and looks exactly like "the land is empty": enter a
            // procedural land first (`BuildLand` narrows the list to that land's collection), then
            // enter an authored land. The authored build finds no template for any of its own rooms,
            // so `FinalizeSpecificAllRooms` skips every one of them — silently, since it has no else
            // branch — and `RoomPopulator.PopulateRoom` never runs. The rooms still draw, because
            // tiles come from `roomGenerator.GenerateRoom(template, …)` with the template passed
            // explicitly; only the units, props, checkpoints, area triggers and door connections go
            // missing. A jump straight from boot works, because `Initialize` left the list holding
            // every collection.
            //
            // Measured: `nio` entered after `random_plant` produced `rooms_nio/room_-1_0_-1_0_0` with
            // `tiles=1200`, `room.units.Count == 0` and no objects, while the room asset authors three
            // `raider` placements, boxes, a checkpoint, an area trigger and doors.
            //
            // `roomGenerator` is deliberately NOT re-initialised here: `GenerateRoom` takes its
            // template as an argument and uses no pool, and `Initialize` would reset the per-land
            // usage counts that `BuildLand` has already set up for this entry.
            allTemplates = levelTemplates;

            roomGenerator.ConfigureLocation(locationContext ?? LocationBuildContext.None);

            // Calculate bounds from template positions
            Vector3Int calcMin = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue);
            Vector3Int calcMax = new Vector3Int(int.MinValue, int.MinValue, int.MinValue);

            foreach (var template in levelTemplates)
            {
                if (HasFixedPosition(template))
                {
                    calcMin.x = Mathf.Min(calcMin.x, template.fixedPosition.x);
                    calcMin.y = Mathf.Min(calcMin.y, template.fixedPosition.y);
                    calcMin.z = Mathf.Min(calcMin.z, template.fixedPosition.z);

                    calcMax.x = Mathf.Max(calcMax.x, template.fixedPosition.x + 1);
                    calcMax.y = Mathf.Max(calcMax.y, template.fixedPosition.y + 1);
                    calcMax.z = Mathf.Max(calcMax.z, template.fixedPosition.z + 1);
                }
            }

            if (calcMin.x == int.MaxValue)
            {
                Debug.LogError("[WorldBuilder] No fixed-position templates provided");
                return false;
            }

            minBounds = calcMin;
            maxBounds = calcMax;

            // Initialize land map
            landMap.Initialize(minBounds, maxBounds);
            MapIntegrityDiagnostics.LogBuildPath("Specific", levelTemplates.Count, minBounds, maxBounds, _debugSettings);

            // Place rooms at fixed positions
            foreach (var template in levelTemplates)
            {
                if (HasFixedPosition(template))
                {
                    RoomInstance room = roomGenerator.GenerateRoom(template, template.fixedPosition);
                    landMap.AddRoom(room, template.fixedPosition);
                    MapIntegrityDiagnostics.LogRoomSnapshot("GeneratedSpecificRoom", room, template, _debugSettings);

                    // The cell's z = 1 interior. Same registration as every other path — see
                    // BuildBackgroundLayer.
                    BuildBackgroundLayer(room, template, template.fixedPosition, _debugSettings);

                    // Track starting position
                    if (template.type == "beg0" || template.type == "beg1")
                    {
                        startPosition = template.fixedPosition;
                    }
                }
            }

            if (preferredStartPosition.HasValue && landMap.HasRoom(preferredStartPosition.Value))
            {
                startPosition = preferredStartPosition.Value;
            }
            else
            {
                // A named entry that names nothing is a data/land-definition disagreement, and the two
                // ways it can happen look identical from the outside: `locx/locy` pointing at a cell this
                // collection never built, or a checkpoint recording a room the land no longer has. Report
                // it by value, because the fallback below silently drops the player in the first room —
                // which is exactly what a broken entry looks like from the player's seat.
                if (preferredStartPosition.HasValue)
                {
                    Debug.LogWarning($"[WorldBuilder] Entry cell {preferredStartPosition.Value} holds no " +
                                     "room in this collection; falling back to the first placed room.");
                }

                // `startPosition` is a field and survives a rebuild, so it can still name a room in the
                // PREVIOUS land that happens to exist here too. Only trust it when this build put a room
                // there; otherwise take the first placed template.
                if (!landMap.HasRoom(startPosition))
                {
                    foreach (var template in levelTemplates)
                    {
                        if (HasFixedPosition(template))
                        {
                            startPosition = template.fixedPosition;
                            break;
                        }
                    }
                }
            }

            // Build door connections for fixed/authored rooms (NO synthetic fallback doors through solid walls, connect all authored matching doors)
            BuildDoorConnections(allowFallback: false, connectAllMatching: true);
            RoomSetup.FinalizeSpecificAllRooms(landMap, allTemplates, _debugSettings, _rng);
            // Activate starting room
            if (landMap.HasRoom(startPosition))
            {
                landMap.SwitchRoom(startPosition);
            }

            if (_debugSettings?.LogWorldBuilderSummary != false)
                Debug.Log($"[WorldBuilder] Built specific world: {landMap.GetRoomCount()} rooms");
            return true;
        }

        /// <summary>
        /// Select room template for a position.
        /// From AS3: Land.newRandomLoc(), Land.newTipLoc()
        /// </summary>
        private RoomTemplate SelectRoomForPosition(Vector3Int position, int stage)
        {
            // Get adjacent rooms to avoid repetition
            List<RoomTemplate> exclude = new List<RoomTemplate>();
            RoomInstance leftRoom = landMap.GetRoom(new Vector3Int(position.x - 1, position.y, position.z));
            RoomInstance upRoom = landMap.GetRoom(new Vector3Int(position.x, position.y - 1, position.z));

            if (leftRoom != null)
            {
                RoomTemplate leftTemplate = FindTemplateById(leftRoom.templateId);
                if (leftTemplate != null) exclude.Add(leftTemplate);
            }

            if (upRoom != null)
            {
                RoomTemplate upTemplate = FindTemplateById(upRoom.templateId);
                if (upTemplate != null) exclude.Add(upTemplate);
            }

            // Check if this is the starting position
            if (position == startPosition)
            {
                return roomGenerator.SelectRoomByType("beg0");
            }

            // Check if this is top row (rooftop rooms)
            if (position.y == maxBounds.y - 1)
            {
                if (hasRoofTemplates)
                {
                    RoomTemplate roofRoom = roomGenerator.SelectRoomByType("roof", exclude);
                    if (roofRoom != null) return roofRoom;
                }
                else if (!loggedMissingRoofWarning)
                {
                    loggedMissingRoofWarning = true;
                    Debug.LogWarning("[WorldBuilder] No 'roof' templates available. Top row will use random fallback rooms.");
                }
            }

            // Select random room with exclusion
            return roomGenerator.SelectRandomRoom(stage, null, exclude);
        }

        /// <summary>
        /// Build door connections between adjacent rooms.
        /// From AS3: Land door connection system (lines 418-494)
        /// </summary>
        private void BuildDoorConnections(bool allowFallback = true, bool connectAllMatching = false)
        {
            int attemptedConnections = 0;
            int connectedConnections = 0;
            int noMatchConnections = 0;
            int fallbackConnections = 0;

            // Clear existing door connections
            foreach (var room in landMap.GetAllRooms())
            {
                foreach (var door in room.doors)
                {
                    door.isActive = false;
                }
            }

            // Build connections for each room
            for (int x = minBounds.x; x < maxBounds.x; x++)
            {
                for (int y = minBounds.y; y < maxBounds.y; y++)
                {
                    Vector3Int pos = new Vector3Int(x, y, 0);
                    RoomInstance room1 = landMap.GetRoom(pos);

                    if (room1 == null) continue;

                    // Check right neighbor
                    if (x < maxBounds.x - 1)
                    {
                        RoomInstance room2 = landMap.GetRoom(new Vector3Int(x + 1, y, 0));
                        if (room2 != null)
                        {
                            attemptedConnections++;
                            if (BuildConnection(room1, room2, DoorSide.Right, pos, new Vector3Int(x + 1, y, 0), out bool usedFallback, allowFallback, connectAllMatching))
                            {
                                connectedConnections++;
                                if (usedFallback)
                                {
                                    fallbackConnections++;
                                }
                            }
                            else
                            {
                                noMatchConnections++;
                            }
                        }
                    }

                    // Check bottom neighbor
                    if (y < maxBounds.y - 1)
                    {
                        RoomInstance room2 = landMap.GetRoom(new Vector3Int(x, y + 1, 0));
                        if (room2 != null)
                        {
                            attemptedConnections++;
                            if (BuildConnection(room1, room2, DoorSide.Bottom, pos, new Vector3Int(x, y + 1, 0), out bool usedFallback, allowFallback, connectAllMatching))
                            {
                                connectedConnections++;
                                if (usedFallback)
                                {
                                    fallbackConnections++;
                                }
                            }
                            else
                            {
                                noMatchConnections++;
                            }
                        }
                    }
                }
            }

            if (_debugSettings?.LogWorldBuilderSummary != false)
                Debug.Log(
                    $"[WorldBuilder] Door connection summary: attempted={attemptedConnections}, connected={connectedConnections}, " +
                    $"fallback={fallbackConnections}, unmatched={noMatchConnections}");
        }

        /// <summary>
        /// Build door connection between two adjacent rooms.
        /// </summary>
        private bool BuildConnection(
            RoomInstance room1,
            RoomInstance room2,
            DoorSide side,
            Vector3Int pos1,
            Vector3Int pos2,
            out bool usedFallback,
            bool allowFallback = true,
            bool connectAllMatching = false)
        {
            usedFallback = false;

            // Get available doors from both rooms
            List<DoorConnection> possibleConnections = FindMatchingDoors(room1, room2, side);

            if (possibleConnections.Count == 0)
            {
                if (allowFallback && roomGenerator != null && roomGenerator.IsPrototypeMode)
                {
                    if (TryBuildPrototypeFallbackConnection(room1, room2, side, pos1, pos2))
                    {
                        usedFallback = true;
                        return true;
                    }
                }

                return false;
            }

            // Determine number of doors to activate
            int doorCount = connectAllMatching
                ? possibleConnections.Count
                : ((side == DoorSide.Right) ? _rng.Range(2, 4) : 1);

            // Activate doors
            for (int i = 0; i < doorCount && possibleConnections.Count > 0; i++)
            {
                int idx = connectAllMatching ? 0 : _rng.Range(0, possibleConnections.Count);
                DoorConnection connection = possibleConnections[idx];
                possibleConnections.RemoveAt(idx);

                // Activate door in both rooms
                DoorInstance door1 = GetDoorByIndex(room1, connection.door1Index);
                DoorInstance door2 = GetDoorByIndex(room2, connection.door2Index);

                if (door1 != null && door2 != null)
                {
                    door1.isActive = true;
                    door2.isActive = true;

                    // Set connection data
                    door1.targetRoomPosition = pos2;
                    door1.targetDoorIndex = connection.door2Index;

                    door2.targetRoomPosition = pos1;
                    door2.targetDoorIndex = connection.door1Index;

                    door1.quality = connection.quality;
                    door2.quality = connection.quality;
                }
            }

            return true;
        }

        /// <summary>
        /// Find matching doors between two adjacent rooms.
        /// </summary>
        private List<DoorConnection> FindMatchingDoors(RoomInstance room1, RoomInstance room2, DoorSide side)
        {
            List<DoorConnection> connections = new List<DoorConnection>();

            int start1, end1, start2;

            // Determine door index ranges based on side
            if (side == DoorSide.Right)
            {
                // Right side of room1 (0-5) with left side of room2 (11-16)
                start1 = 0; end1 = 5;
                start2 = 11;
            }
            else // Bottom
            {
                // Bottom of room1 (6-10) with top of room2 (17-21)
                start1 = 6; end1 = 10;
                start2 = 17;
            }

            // Find matching doors
            for (int i = start1; i <= end1; i++)
            {
                DoorInstance door1 = GetDoorByIndex(room1, i);
                if (door1 == null || door1.quality == DoorQuality.None) continue;

                // Calculate corresponding door index in room2
                int offset = i - start1;
                int j = start2 + offset;

                DoorInstance door2 = GetDoorByIndex(room2, j);
                if (door2 == null || door2.quality == DoorQuality.None) continue;

                // Use minimum quality of both doors
                DoorQuality quality = (DoorQuality)Mathf.Min((int)door1.quality, (int)door2.quality);

                // Only connect if quality is at least Narrow
                if (quality >= DoorQuality.Narrow)
                {
                    connections.Add(new DoorConnection
                    {
                        door1Index = i,
                        door2Index = j,
                        quality = quality
                    });
                }
            }

            return connections;
        }

        /// <summary>
        /// Get door by index from room.
        /// </summary>
        private DoorInstance GetDoorByIndex(RoomInstance room, int index)
        {
            foreach (var door in room.doors)
            {
                if (door.doorIndex == index)
                    return door;
            }
            return null;
        }

        /// <summary>
        /// Build, register and finish a cell's <c>z = 1</c> interior — the room a <c>comein</c> (Z door)
        /// toggles to — when <paramref name="template"/> declares one via <c>&lt;options back="…"&gt;</c>.
        ///
        /// <para><b>Registering it in <see cref="LandMap.rooms"/> at <c>z + 1</c> is the whole point.</b>
        /// AS3 stores the interior at <c>locs[x][y][1]</c> (<c>Land.as:392-406</c>), and
        /// <c>Land.gotoLoc(5)</c> flips <c>locZ</c> and looks it up there (<c>:1333</c>, <c>:1351</c>).
        /// <c>LandMap.GetLayerToggleTarget</c> is the port of that lookup and reads <b>only</b> <c>rooms</c>,
        /// so an interior that is built but registered anywhere else is invisible to the toggle and every Z
        /// door in the cell is refused. That was the bug: the authored path
        /// (<see cref="BuildSpecificWorld"/>) registered it correctly while the two procedural paths did not —
        /// <see cref="BuildRandomWorld"/> and the <c>MapBridge</c> override put it in the
        /// <c>specialRooms</c> bucket at the <i>same</i> cell via <c>AddSpecialRoom("background", …)</c>, and
        /// <see cref="BuildProceduralLand"/> — the live campaign path — never read
        /// <c>backgroundRoomId</c> at all. Every build path now goes through this one method so the four
        /// copies cannot drift apart again.</para>
        ///
        /// <para><b>What the interior does and does not get.</b> AS3 runs <c>mainFrame()</c>,
        /// <c>setObjects()</c> and <c>preStep()</c> on <c>locs[x][y][1]</c> (<c>Land.as:667-670</c>) but never
        /// <c>setDoor()</c> — the door pass reads <c>[0]</c> only (<c>:417-494</c>). So it is populated here
        /// and its border is left alone, which is exactly <see cref="RoomSetup.FinalizeSpecificRoom"/>; the
        /// two whole-map finalisers skip it via <see cref="RoomInstance.noMap"/>, so it is never populated
        /// twice and never carved.</para>
        ///
        /// <para><see cref="RoomInstance.noMap"/> is also set because the port's minimap is keyed on
        /// <c>x</c>/<c>y</c> alone and would otherwise draw both layers into one cell
        /// (<c>Land.as:402</c>).</para>
        /// </summary>
        /// <returns>The interior room, or <c>null</c> when the template declares none or the layer is taken.</returns>
        public RoomInstance BuildBackgroundLayer(
            RoomInstance room,
            RoomTemplate template,
            Vector3Int roomPos,
            PfeDebugSettings debugSettings = null)
        {
            if (room == null || template == null) return null;
            if (string.IsNullOrEmpty(template.backgroundRoomId)) return null;

            RoomTemplate backTemplate = FindTemplateById(template.backgroundRoomId, template);
            if (backTemplate == null)
            {
                Debug.LogWarning(
                    $"[WorldBuilder] Background room template '{template.backgroundRoomId}' was not found for " +
                    $"room template '{template.id}' — the Z door in this cell will have nowhere to go.");
                return null;
            }

            Vector3Int backPos = new Vector3Int(roomPos.x, roomPos.y, roomPos.z + 1);

            // One room per coordinate. Keep the incumbent and name the room that lost, the same shape as
            // AddRoom's own duplicate warning, so a clash is visible instead of a load-order coin flip.
            if (landMap.HasRoom(backPos))
            {
                Debug.LogWarning(
                    $"[WorldBuilder] {backPos} already holds '{landMap.GetRoom(backPos).id}'; keeping it and " +
                    $"dropping the background layer of '{room.id}'.");
                return null;
            }

            RoomInstance backRoom = roomGenerator.GenerateRoom(backTemplate, backPos);
            if (backRoom == null) return null;

            backRoom.roomType = "back";
            backRoom.noMap = true;
            landMap.AddRoom(backRoom, backPos);

            // The layer is real, so the land's declared bounds have to contain it. AS3's own `maxLocZ`
            // default is 2 and `saveObjs` walks `z < maxLocZ` (Land.as:55, :1203) — an exclusive max over
            // z = 0 and z = 1 — so a `z` bound of 1 would leave the interior outside the land it belongs to
            // (`LandMap.IsInBounds` is exclusive too).
            if (backPos.z + 1 > maxBounds.z) maxBounds.z = backPos.z + 1;
            if (backPos.z + 1 > landMap.maxBounds.z) landMap.maxBounds.z = backPos.z + 1;

            // AS3's setObjects()/mainFrame() on the z = 1 layer — and nothing that carves.
            RoomSetup.FinalizeSpecificRoom(backRoom, backTemplate, debugSettings, _rng);

            room.backgroundRoom = backRoom;
            room.hasBackgroundLayer = true;
            return backRoom;
        }

        /// <summary>
        /// Find template by ID.
        /// </summary>
        private RoomTemplate FindTemplateById(string id, RoomTemplate context = null)
        {
            if (string.IsNullOrEmpty(id)) return null;

            foreach (var template in allTemplates)
            {
                if (template.GetContentId() == id)
                    return template;
            }

            if (context != null && !string.IsNullOrWhiteSpace(context.sourceCollectionId))
            {
                foreach (var template in allTemplates)
                {
                    if (template.id == id && template.sourceCollectionId == context.sourceCollectionId)
                        return template;
                }
            }

            foreach (var template in allTemplates)
            {
                if (template.id == id)
                    return template;
            }
            return null;
        }

        private bool TryBuildPrototypeFallbackConnection(
            RoomInstance room1,
            RoomInstance room2,
            DoorSide side,
            Vector3Int pos1,
            Vector3Int pos2)
        {
            int index1;
            int index2;

            if (side == DoorSide.Right)
            {
                index1 = 2;   // Right side middle slot.
                index2 = 14;  // Left side mirrored middle slot.
            }
            else
            {
                index1 = 8;   // Bottom side middle slot.
                index2 = 19;  // Top side mirrored middle slot.
            }

            DoorInstance door1 = AddOrGetDoor(room1, index1);
            DoorInstance door2 = AddOrGetDoor(room2, index2);

            if (door1 == null || door2 == null)
            {
                return false;
            }

            door1.isActive = true;
            door2.isActive = true;

            door1.quality = DoorQuality.Narrow;
            door2.quality = DoorQuality.Narrow;

            door1.targetRoomPosition = pos2;
            door1.targetDoorIndex = index2;

            door2.targetRoomPosition = pos1;
            door2.targetDoorIndex = index1;

            return true;
        }

        private DoorInstance AddOrGetDoor(RoomInstance room, int index)
        {
            DoorInstance existing = GetDoorByIndex(room, index);
            if (existing != null)
            {
                return existing;
            }

            DoorInstance created = new DoorInstance
            {
                doorIndex = index,
                side = GetDoorSide(index),
                quality = DoorQuality.Narrow,
                isActive = false,
                tilePosition = GetDoorTilePosition(index)
            };

            room.doors.Add(created);
            return created;
        }

        private DoorSide GetDoorSide(int doorIndex)
        {
            if (doorIndex >= 0 && doorIndex <= 5) return DoorSide.Right;
            if (doorIndex >= 6 && doorIndex <= 10) return DoorSide.Bottom;
            if (doorIndex >= 11 && doorIndex <= 16) return DoorSide.Left;
            return DoorSide.Top;
        }

        private Vector2Int GetDoorTilePosition(int doorIndex)
        {
            int width = WorldConstants.ROOM_WIDTH;   // 48
            int height = WorldConstants.ROOM_HEIGHT; // 27

            if (doorIndex >= 0 && doorIndex <= 5)
            {
                // RIGHT side: AS3 formula = index * 4 + 3
                int y = height - 1 - (doorIndex * 4 + 3);
                return new Vector2Int(width - 1, y);
            }
            else if (doorIndex >= 6 && doorIndex <= 10)
            {
                // BOTTOM side: DoorCarver carves [baseCol+1, baseCol+2] for quality 2
                int x = (doorIndex - 6) * 9 + 5;
                return new Vector2Int(x, 0);
            }
            else if (doorIndex >= 11 && doorIndex <= 16)
            {
                // LEFT side: AS3 formula = (index - 11) * 4 + 3
                int y = height - 1 - ((doorIndex - 11) * 4 + 3);
                return new Vector2Int(0, y);
            }
            else if (doorIndex >= 17 && doorIndex <= 21)
            {
                // TOP side: DoorCarver carves [baseCol+1, baseCol+2] for quality 2
                int x = (doorIndex - 17) * 9 + 5;
                return new Vector2Int(x, height - 1);
            }

            return Vector2Int.zero;
        }

        private bool HasTemplateType(string type)
        {
            if (allTemplates == null || allTemplates.Count == 0 || string.IsNullOrEmpty(type))
            {
                return false;
            }

            foreach (var template in allTemplates)
            {
                if (template != null && template.type == type)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasFixedPosition(RoomTemplate template)
        {
            return template != null && template.fixedPosition.z >= 0;
        }

        // =====================================================================
        // PROCEDURAL LAND BUILD — AS3 Land.buildRandomLand (Land.as:163-682)
        // =====================================================================

        /// <summary>
        /// AS3 <c>Land</c>'s constructor fields (<c>Land.as:118-140</c>) for the land about to be built:
        /// the difficulty, plus the two land-scoped loot fields. Returns the
        /// <see cref="LocationBuildContext"/> the land's rooms are generated with.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is one method and not lines inside <see cref="BuildLand"/>.</b> The port has
        /// two build entry points that are both a land entry: <see cref="BuildLand"/> (procedural, and
        /// the authored sub-branch it dispatches to) and a direct <see cref="BuildSpecificWorld"/> call
        /// from <c>MapBridge.PerformLandTransition</c> for an authored land, which must keep the caller's
        /// resolved entry room and therefore cannot go through <see cref="BuildLand"/>'s own entry-cell
        /// choice. Both owe the oracle's constructor fields; computing them in only one place would leave
        /// every authored land's rooms at <c>landDifLevel 0</c> (the <c>None</c> context) and the loot
        /// runtime holding the <i>previous</i> land's <c>gameStage</c>/<c>lootLimit</c>.</para>
        ///
        /// <para><b>The difficulty branches differ in an easy-to-flatten way</b> (<c>Land.as:120-124</c>
        /// vs <c>:131-135</c>): a procedural land takes <c>max(run, act.dif)</c> — the authored
        /// difficulty is a FLOOR — while an authored land takes <c>act.dif</c> and <c>autoLevel</c> makes
        /// it take <c>run</c> <b>instead</b>, so an <c>autoLevel</c> land can be built <i>below</i> its
        /// authored difficulty. Two lands author <c>autolevel='1'</c> (<c>test</c>, <c>rbl</c>,
        /// <c>GameData.as:9,53</c>) and <c>rbl</c> is the fallback land, so that arm is live. The
        /// expression itself lives in <see cref="DifficultyRules.LandDifficulty"/> so it is assertable
        /// offline.</para>
        ///
        /// <para><b><c>lootLimit</c> uses the RAW <c>param3</c>, not the floored <c>landDifLevel</c></b>
        /// — on a procedural land with <c>act.dif</c> 8 and run 2 the cap is 5 while the difficulty is 8.
        /// That is the oracle's own arithmetic (<c>Land.as:139</c>), reproduced deliberately; see
        /// <see cref="DifficultyRules.LootLimit"/>.</para>
        ///
        /// <para><b>Why the loot fields go to a static.</b> The oracle reads them through the globals
        /// <c>World.w.land.lootLimit</c> / <c>.gameStage</c> / <c>.rnd</c> and <c>loc.land.act.id</c> inside
        /// <c>LootGen</c> (<c>:264</c>, <c>:131</c>, <c>:698</c>, <c>:652</c>) — a room does not carry
        /// them, the CURRENT land does. The port streams one land at a time, so <c>LootRuntime</c> holding
        /// the live land's values is the same shape, and it means the two loot sinks need no new plumbing
        /// to see them. Four fields, all land-scoped: <c>LandGameStage</c>, <c>LandLootLimit</c>,
        /// <c>LandActId</c>, <c>LandRnd</c>.</para>
        /// </remarks>
        /// <param name="land">
        /// The land being entered, or <c>null</c> for a land that did not resolve from the catalogue.
        /// The loot fields are still published in that case — they depend on the run, not on the land's
        /// authored row, and leaving the previous land's stage in place would gate this land's loot on a
        /// stage it does not have. The returned context is <see cref="LocationBuildContext.None"/>.
        /// </param>
        /// <param name="runDifficulty">AS3 <c>param3</c>; see <see cref="BuildLand"/>.</param>
        public LocationBuildContext EnterLand(LandDefinition land, int runDifficulty)
        {
            LootRuntime.LandGameStage = land != null ? land.stage : 0;
            LootRuntime.LandLootLimit = DifficultyRules.LootLimit(runDifficulty);
            LootRuntime.LandActId = land != null ? land.landId ?? string.Empty : string.Empty;
            LootRuntime.LandRnd = land != null && land.isProcedural;

            if (land == null) return LocationBuildContext.None;

            float landDifLevel = DifficultyRules.LandDifficulty(
                procedural: land.isProcedural,
                actDif: land.baseDifficulty,
                runDifficulty: runDifficulty,
                autoLevel: land.autoLevel);

            return new LocationBuildContext(
                biome: land.biomeId,
                landConfig: land.configId,
                landDifLevel: landDifLevel,
                // AS3's depth bonus is non-zero only for a procedural land (`if(this.rnd)` guards the
                // conf 0/1/2 offsets, Land.as:960-974), so the land-scoped value is 0 and the per-cell
                // offset is added by BuildRandomWorld.
                difficultyOffset: 0f,
                noHolesPlace: land.isProcedural,
                postMusic: land.postMusic);
        }

        /// <summary>
        /// AS3 <c>Land</c>'s constructor preamble for a land whose rooms are built <b>outside</b> this
        /// builder — a procedural mod land, whose blueprints come from an
        /// <c>IProceduralLandProvider</c> and are materialised by <c>ProceduralLandBuilder</c>.
        ///
        /// <para><b>Why this has to exist.</b> <see cref="BuildLand"/> is the port's <c>Land</c>
        /// constructor, and everything before its first room is land-scoped, not path-scoped: the
        /// difficulty context (<c>landDifLevel</c>, biome, config), the per-land RNG stream, the loot
        /// stream, and the loot statics. A mod land skipped all of it, so its rooms were generated
        /// against whatever the <i>previous</i> land had left on the shared
        /// <see cref="RoomGenerator"/> singleton — or against <see cref="LocationBuildContext.None"/>
        /// on a fresh boot. Concretely: every enemy in a RandomRooms Mane land spawned at level 0 with
        /// the wrong <c>tipEnemy</c> family, and the same land produced different enemies depending on
        /// which land the player had come from.</para>
        ///
        /// <para><b>Why not just call <see cref="BuildLand"/>.</b> It requires a template list and a
        /// layout plan, and a mod land has neither — it supplies finished blueprints. This is the part
        /// of that method that does not depend on where the rooms come from, factored out so the two
        /// paths cannot drift: a change to the land preamble lands in both.</para>
        /// </summary>
        /// <param name="land">
        /// The land whose row supplies the land-scoped facts — for a mod land, the authored
        /// <c>random_&lt;biome&gt;</c> land the caller resolved as this land's look. <c>null</c> is the
        /// documented degraded case: <see cref="LocationBuildContext.None"/>, exactly as an
        /// unresolvable land gets on the authored path.
        /// </param>
        /// <param name="landId">The id to key this land's stream with. Not necessarily
        /// <paramref name="land"/>'s: a mod land has its own id and borrows only the row.</param>
        /// <param name="landStage">AS3 <c>LandAct.landStage</c> — runtime state, never land data.</param>
        /// <param name="runDifficulty">AS3 <c>param3</c>; see <see cref="BuildLand"/>.</param>
        /// <returns>The context the rooms must be generated with.</returns>
        public LocationBuildContext BeginExternalLand(
            LandDefinition land, string landId, int landStage, int runDifficulty)
        {
            // Loot statics are published even for a null land — they depend on the run, not on the
            // row, and leaving the previous land's stage behind would gate this land's loot on a
            // stage it does not have. See EnterLand.
            LocationBuildContext context = EnterLand(land, runDifficulty);

            this.landStage = landStage;

            // One stream per land, derived from the world seed (WorldBuilder.BuildLand's remarks):
            // the injected cursor is shared by every land in the process, which is exactly why the
            // same land used to produce different enemies depending on what had been built before it.
            _rng = PFE.Core.Rng.WorldRng.ForLand(_worldSeed, landId, landStage);
            roomGenerator.ConfigureLandStream(_rng);
            LootRuntime.LandRng = _rng;

            // Before any room is generated: `Location.biom`, `locDifLevel` and `tipEnemy` are read
            // when the room is constructed, not when it is populated.
            roomGenerator.ConfigureLocation(context);
            return context;
        }

        /// <summary>
        /// Build a land from its definition, taking the procedural or the authored path the way AS3 does
        /// (<c>Land.as:118</c>: the <c>rnd</c> attribute selects <c>buildRandomLand</c>, else
        /// <c>buildSpecifLand</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>This is the seam that was missing.</b> Before it existed, every land — procedural or
        /// authored — went through <see cref="BuildSpecificWorld"/>, and because an AS3 procedural room
        /// carries no <c>x</c>/<c>y</c>/<c>z</c> the importer gives every procedural template
        /// <c>fixedPosition == (0,0,0)</c>. <see cref="HasFixedPosition"/> therefore accepts all of them,
        /// the bounds collapse to a single cell, and every room is stacked on (0,0,0): a one-room land with
        /// no neighbour to walk to. That is the "a random land builds nothing and its rooms never
        /// transition" symptom.</para>
        /// </remarks>
        /// <param name="land">The land. Its <c>isProcedural</c> flag picks the path.</param>
        /// <param name="templates">The land's own room collection (see <c>MapBridge.ResolveCollectionName</c>).</param>
        /// <param name="landStage">AS3 <c>LandAct.landStage</c> — runtime state, never land data.</param>
        /// <param name="visited">AS3 <c>LandAct.visited</c> — gates the <c>beg*</c> entry room.</param>
        /// <param name="forceRegenerate">AS3 <c>Game.crea</c>. The plan is rebuilt every call today, so
        /// this is carried for the wiring's sake rather than consumed.</param>
        /// <param name="mbaseVisited">AS3 <c>triggers["mbase_visited"] &gt; 0</c> (conf 4's entry room).</param>
        /// <param name="runDifficulty">
        /// AS3 <c>Land</c>'s <c>param3</c> — the <b>run</b> difficulty the land is built at
        /// (<c>Game.as:353-361</c>). The default <c>0</c> is the oracle's own value for a first land
        /// entry, not a sentinel: <c>firstroom</c> is 0 until a land has been entered, so <c>param3</c>
        /// really is 0 there. See <see cref="DifficultyRules.RunDifficulty"/> for the rule and
        /// <c>MapBridge.PerformLandTransition</c> for the caller that computes it.
        /// </param>
        public bool BuildLand(LandDefinition land, List<RoomTemplate> templates, int landStage,
            bool visited, bool forceRegenerate = false, bool mbaseVisited = false, int runDifficulty = 0)
        {
            if (land == null)
            {
                Debug.LogError("[WorldBuilder] BuildLand: null land definition");
                return false;
            }

            if (templates == null || templates.Count == 0)
            {
                Debug.LogError($"[WorldBuilder] BuildLand: land '{land.landId}' has no room templates");
                return false;
            }

            // AS3 `Land`'s constructor fields (Land.as:118-140) — the difficulty and the two land-scoped
            // loot fields. See EnterLand for why this is one shared method rather than lines here.
            LocationBuildContext landContext = EnterLand(land, runDifficulty);

            this.landStage = landStage;

            // ── One stream per land, derived from the world seed ─────────────────────────────────
            //
            // Everything below this line draws from _rng: the layout plan, door carving, prob-room
            // selection, checkpoint teleports, template choice and every room's difficulty. It is a
            // pure function of (world seed, landId, landStage), so a land built on another machine —
            // or rebuilt here after a different route through the campaign — produces the same map.
            //
            // The injected cursor from the constructor is deliberately discarded here. It is shared by
            // every land in the process, which is exactly why the room sets never matched: the same
            // land produced a different map depending on which land had been built before it.
            _rng = PFE.Core.Rng.WorldRng.ForLand(_worldSeed, land.landId, landStage);
            roomGenerator.ConfigureLandStream(_rng);

            // The loot stream descends from the same land stream rather than from a compile-time
            // default, so a world seed actually controls what a chest can contain.
            LootRuntime.LandRng = _rng;

            // Re-point the shared selection pool at THIS land's collection. The generator is injected as a
            // singleton, and a procedural land must never draw a room out of another land's file.
            allTemplates = templates;
            roomGenerator.Initialize(templates);

            // AS3 `Land.newLoc` stamps the land onto every Location it builds: `_loc6_.biom = this.act.biom`
            // (:948), `landX/landY` from the grid coordinates (:950-951), and the difficulty from
            // `landDifLevel` (:982). The port's analogue is this context, and it has to be set BEFORE any
            // room is generated — including the prob rooms, which AS3 also builds through the *current*
            // land (`buildProb` runs on `this`, Land.as:789).
            roomGenerator.ConfigureLocation(landContext);

            if (!land.isProcedural)
            {
                // Authored (AS3 buildSpecifLand): x/y/z come from the room XML, so bounds and placement are
                // the templates' own. The entry cell is the land's declared locx/locy.
                var entry = new Vector3Int(land.entryCoordinates.x, land.entryCoordinates.y, 0);
                return BuildSpecificWorld(templates, entry, landContext);
            }

            LandLayoutPlan plan = LandLayoutPlanner.Plan(land, landStage, visited, _rng, mbaseVisited);
            return BuildProceduralLand(land, plan, landContext);
        }

        /// <summary>
        /// AS3 <c>Land.buildRandomLand()</c> (<c>Land.as:163-682</c>): fill the grid from the plan, carve the
        /// doors between neighbours, then finalise every room and place its exit / checkpoint.
        /// </summary>
        /// <param name="landContext">
        /// The land-scoped context from <see cref="EnterLand"/> — biome, land config and the land's
        /// difficulty. Passed rather than recomputed because the difficulty must be the SAME number for
        /// every cell: recomputing it per cell would be a second source of truth, and a per-cell
        /// <c>runDifficulty</c> could drift the moment the caller's inputs changed mid-build.
        /// </param>
        private bool BuildProceduralLand(LandDefinition land, LandLayoutPlan plan, in LocationBuildContext landContext)
        {
            minBounds = new Vector3Int(plan.BoundsMin.x, plan.BoundsMin.y, 0);
            maxBounds = new Vector3Int(plan.BoundsMax.x, plan.BoundsMax.y, 1);

            landMap.Initialize(minBounds, maxBounds);
            roomGenerator.ResetUsageCounts();

            // AS3's `probs` map is per Land instance and a land is rebuilt on each descent, so a prob
            // room built during the previous visit is not "already built" this time.
            _builtProbRooms.Clear();
            hasRoofTemplates = HasTemplateType("roof");
            loggedMissingRoofWarning = false;
            MapIntegrityDiagnostics.LogBuildPath("Procedural", plan.CellCount, minBounds, maxBounds, _debugSettings);

            var rooms = new Dictionary<Vector2Int, RoomInstance>();
            var cells = new Dictionary<Vector2Int, LandCellPlan>();
            var templatesByCell = new Dictionary<Vector2Int, RoomTemplate>();
            var doorSlots = new Dictionary<Vector2Int, int[]>();

            // ---- Pass 1: one room per planned cell (Land.as:184-410) ----
            //
            // Column-major, exactly as AS3: `_loc4_` (x) is the OUTER loop and `_loc5_` (y) the inner one
            // (Land.as:185-190). That is not cosmetic — `newRandomLoc` excludes the LEFT (x-1) and UP (y-1)
            // neighbour, and the draws come off one shared stream, so a row-major walk would pick a
            // different room for every cell that has both neighbours.
            for (int x = 0; x < plan.GridSize.x; x++)
            {
                for (int y = 0; y < plan.GridSize.y; y++)
                {
                    if (!plan.TryGetCell(x, y, out LandCellPlan cell)) continue;

                    var key = new Vector2Int(x, y);
                    var pos = new Vector3Int(x, y, 0);

                    RoomTemplate template = SelectTemplateForCell(
                        cell, ExcludedNeighbourTemplates(templatesByCell, x, y));
                    if (template == null)
                    {
                        Debug.LogWarning($"[WorldBuilder] '{land.landId}': no room for cell ({x},{y}) " +
                                         $"fill={cell.Fill} tip='{cell.Tip}' stage={cell.SelectionStage}");
                        continue;
                    }

                    // The only per-cell input to setLocDif is the depth bonus
                    // (`LandLayoutPlanner.DifficultyOffsetFor`, Land.as:958-975); everything else is
                    // land-scoped and comes from the context EnterLand built. Passing it here rather than
                    // mutating the generator per cell keeps the land-scoped half from being written 30
                    // times a build.
                    RoomInstance room = roomGenerator.GenerateRoom(template, pos, new LocationBuildContext(
                        biome: landContext.Biome,
                        landConfig: plan.Conf,
                        landDifLevel: landContext.LandDifLevel,
                        difficultyOffset: cell.DifficultyOffset,
                        noHolesPlace: true,
                        postMusic: landContext.PostMusic));

                    // AS3 Land.as:356-386 / Location.as:323-330: a conf-10 cell sets `home`, which
                    // turns into `Location.homeStable`, and a conf-11 cell sets `atk` → `homeAtk`.
                    // The flags have to land before FinalizeRoom → RoomPopulator.PopulateRoom on
                    // pass 3, because CreateUnit applies both rules to every record it spawns
                    // (Location.as:1224-1238): homeStable forces F_PLAYER, homeAtk calls hack(2) on
                    // every turret. `stable_pi_atk` (conf 11) is the shipped consumer.
                    room.homeStable = cell.Home;
                    room.homeAtk = cell.Atk;

                    landMap.AddRoom(room, pos);

                    // The cell's z = 1 interior. AS3 fills `locs[x][y][1]` from the cell's own
                    // `<options back="…">` in the same pass that places the room (Land.as:391-406), so this
                    // belongs here and not in a later pass. Without it every Z door in a procedural land is
                    // refused — the live campaign path (MapBridge → BuildLand) had no `backgroundRoomId`
                    // reader at all, while the authored path registered the layer correctly. See
                    // BuildBackgroundLayer.
                    BuildBackgroundLayer(room, template, pos, _debugSettings);

                    // AS3 mirrors the door array per cell with p = 0.5 (Land.as:192), and never on a beg* cell.
                    int[] slots = DoorSlotsOf(room);
                    if (cell.Mirror) DoorMatchMath.MirrorInPlace(slots);

                    rooms[key] = room;
                    cells[key] = cell;
                    templatesByCell[key] = template;
                    doorSlots[key] = slots;
                }
            }

            if (rooms.Count == 0)
            {
                Debug.LogError($"[WorldBuilder] Procedural land '{land.landId}' produced no rooms");
                return false;
            }

            // ---- Pass 2: doors between neighbours (Land.as:411-494) ----
            int carvedSlots = 0;
            foreach (var kv in rooms)
            {
                int x = kv.Key.x;
                int y = kv.Key.y;

                if (rooms.TryGetValue(new Vector2Int(x + 1, y), out RoomInstance right))
                {
                    carvedSlots += CarveNeighbourPair(
                        kv.Value, doorSlots[kv.Key], right, doorSlots[new Vector2Int(x + 1, y)],
                        DoorWall.Right, new Vector3Int(x + 1, y, 0), new Vector3Int(x, y, 0));
                }

                if (rooms.TryGetValue(new Vector2Int(x, y + 1), out RoomInstance below))
                {
                    carvedSlots += CarveNeighbourPair(
                        kv.Value, doorSlots[kv.Key], below, doorSlots[new Vector2Int(x, y + 1)],
                        DoorWall.Bottom, new Vector3Int(x, y + 1, 0), new Vector3Int(x, y, 0));
                }
            }

            // ---- Pass 3: finalise each room, then place its own objects ----
            foreach (var kv in rooms)
            {
                LandCellPlan cell = cells[kv.Key];
                RoomInstance room = kv.Value;

                // The conf's ramka and cell water (conf 2 sewer row 1=17 / row 2=0, conf 5 Canterlot
                // row 2=21) must reach FinalizeRoom so water is resolved with AS3 precedence and applied
                // BEFORE RoomPopulator.PopulateRoom (which tests tile.hasWater for sewer/Canterlot fish).
                RoomSetup.FinalizeRoom(room, templatesByCell[kv.Key],
                    borderTypeOverride: cell.Ramka > 0 ? cell.Ramka : -1,
                    debugSettings: _debugSettings,
                    cellWaterLevel: cell.Water);

                // AS3 `Land.as:568-571` — a conf-2 land forbids pets on every cell below the top two
                // rows. Per CELL, not per template, so it cannot live on RoomEnvironmentData: the same
                // room template is reachable at several rows and only the lower ones are affected.
                //
                // `!cell.PetOn`, not `cell.PetOn == false` on a default: LandCellPlan is constructed
                // with `PetOn = true` (LandLayoutPlanner:132) and only the conf-2 rule clears it, so the
                // absent case is already the permissive one. The flag was planned since the layout
                // planner landed and had no consumer, which is why pets followed the player into every
                // challenge room.
                if (!cell.PetOn && room.environment != null) room.environment.petsOff = true;

                // AS3 `Land.as:254` — conf 3's pass column is bottomless: `_loc1_.bezdna = true` is set
                // on the generated Location of every `passroof`/`pass` cell at x == 2, and that is what
                // makes the shaft a shaft — a crate shoved into it falls out of the world instead of
                // stacking on the room's last row and bridging the drop.
                //
                // Applied per CELL here rather than from the template, for the same reason `petsOff` is:
                // the flag is a property of this cell's position in the layout, not of the room the
                // cell happens to instantiate, and the same template is reachable at several cells.
                if (cell.Bezdna && room.environment != null) room.environment.bezdna = true;

                // `plan.LandStage`, not the builder's `landStage` field: the field is assigned by
                // `BuildLand` and would be a second source of truth for the same number.
                PlaceCellObjects(land, room, cell, plan.LandStage);
            }

            // ---- Entry (AS3 `Land.as:1180-1181`, `enterLand`: `locX = act.begLocX`, `locY = act.begLocY`) ----
            //
            // The entry cell is the land's own declared `locx`/`locy`, NOT the grid origin. Three of the
            // seven procedural lands do not start at (0,0): `random_mane` (conf 3) starts at (0,4) and
            // `random_encl` (conf 6) at (0,7) — the bottom row in AS3 space. Starting every land at (0,0)
            // drops the player into a cell the conf's own rules never meant to be an entrance (conf 3
            // puts its `passroof` shaft at x==2, conf 6 puts two exits on the top row).
            startPosition = ResolveProceduralEntry(land.entryCoordinates, plan.GridSize);
            if (startPosition.x != land.entryCoordinates.x || startPosition.y != land.entryCoordinates.y)
            {
                Debug.LogWarning($"[WorldBuilder] '{land.landId}': entry {land.entryCoordinates} is outside " +
                                 $"the {plan.GridSize.x}x{plan.GridSize.y} grid; clamped to " +
                                 $"({startPosition.x},{startPosition.y}).");
            }

            if (!landMap.HasRoom(startPosition))
            {
                Debug.LogWarning($"[WorldBuilder] '{land.landId}': entry cell {land.entryCoordinates} " +
                                 "holds no room; falling back to the first built cell.");
                foreach (var kv in rooms)
                {
                    startPosition = new Vector3Int(kv.Key.x, kv.Key.y, 0);
                    break;
                }
            }
            landMap.SwitchRoom(startPosition);

            if (_debugSettings?.LogWorldBuilderSummary != false)
            {
                Debug.Log($"[WorldBuilder] Built procedural land '{land.landId}' (conf {plan.Conf}, stage " +
                          $"{plan.LandStage}): {rooms.Count} rooms on {plan.GridSize.x}x{plan.GridSize.y}, " +
                          $"{carvedSlots} door slots carved, entry {startPosition}");
            }
            return true;
        }

        /// <summary>
        /// The cell the player lands in: AS3 <c>act.begLocX</c>/<c>act.begLocY</c>, clamped into the grid.
        ///
        /// <para><b>Why the clamp exists.</b> <c>begLocX/begLocY</c> is authored land data and the grid size
        /// is authored land data, and the two are only guaranteed to agree for the land they were written
        /// for. A <c>locx</c> past <c>mx</c> would otherwise name a cell that was never filled and the
        /// player would spawn in the void — a silent black screen rather than a build error.</para>
        ///
        /// <para><b>Pure, and public, so it is assertable offline.</b> The surrounding build needs a live
        /// <c>LandMap</c> and therefore the editor; this arithmetic does not, and the seven procedural
        /// lands disagree about where they start, so it is worth a fixture. The caller reports the clamp.</para>
        /// </summary>
        /// <param name="entry">AS3 <c>locx</c>/<c>locy</c> — the land's declared entry cell.</param>
        /// <param name="gridSize">The planned grid, after any conf-specific clamp.</param>
        public static Vector3Int ResolveProceduralEntry(Vector2Int entry, Vector2Int gridSize)
        {
            int x = Mathf.Clamp(entry.x, 0, Mathf.Max(0, gridSize.x - 1));
            int y = Mathf.Clamp(entry.y, 0, Mathf.Max(0, gridSize.y - 1));
            return new Vector3Int(x, y, 0);
        }

        /// <summary>
        /// Pick the template for one cell: AS3 <c>newTipLoc</c> when the plan names a tip, else
        /// <c>newRandomLoc</c> (which also honours a tip when the conf sets one, e.g. conf 3's <c>roof</c>).
        /// </summary>
        private RoomTemplate SelectTemplateForCell(LandCellPlan cell, List<RoomTemplate> exclude)
        {
            if (cell.Fill == CellFill.Tip && !string.IsNullOrEmpty(cell.Tip))
            {
                RoomTemplate byTip = roomGenerator.SelectRoomByType(cell.Tip, exclude);
                if (byTip != null) return byTip;

                // AS3 newTipLoc traces "нет локации <tip>" and falls back to a random room — a silent art
                // failure. Reported here rather than swallowed.
                Debug.LogWarning($"[WorldBuilder] No room of tip '{cell.Tip}'; falling back to a random room.");
            }

            string requiredType = string.IsNullOrEmpty(cell.Tip) ? null : cell.Tip;
            return roomGenerator.SelectRandomRoom(cell.SelectionStage, requiredType, exclude);
        }

        /// <summary>
        /// AS3 <c>newRandomLoc</c> excludes the LEFT (<c>x-1</c>) and UP (<c>y-1</c>) neighbour's room
        /// (<c>Land.as:897-903</c>). Both are already placed because the grid fills row-major from the top.
        /// </summary>
        private static List<RoomTemplate> ExcludedNeighbourTemplates(
            Dictionary<Vector2Int, RoomTemplate> templatesByCell, int x, int y)
        {
            var exclude = new List<RoomTemplate>(2);
            if (templatesByCell.TryGetValue(new Vector2Int(x - 1, y), out RoomTemplate left)) exclude.Add(left);
            if (templatesByCell.TryGetValue(new Vector2Int(x, y - 1), out RoomTemplate up)) exclude.Add(up);
            return exclude;
        }

        /// <summary>The room's 22 door slots as a quality array (<c>0</c> where the room declares none).</summary>
        private static int[] DoorSlotsOf(RoomInstance room)
        {
            var slots = new int[DoorMatchMath.DoorSlotCount];
            if (room.doors == null) return slots;

            foreach (DoorInstance door in room.doors)
            {
                if (door.doorIndex >= 0 && door.doorIndex < slots.Length)
                {
                    slots[door.doorIndex] = (int)door.quality;
                }
            }
            return slots;
        }

        /// <summary>
        /// AS3 pass 3 (<c>Land.as:458-494</c>): match the shared wall, then draw the carves — 3 with
        /// replacement on the right, 1 on the lower side — and activate the slots on both rooms.
        /// </summary>
        private int CarveNeighbourPair(RoomInstance roomA, int[] slotsA, RoomInstance roomB, int[] slotsB,
            DoorWall wall, Vector3Int posB, Vector3Int posA)
        {
            List<DoorMatch> matches = DoorMatchMath.Match(slotsA, slotsB, wall);
            if (matches.Count == 0) return 0;

            List<DoorMatch> carves = DoorMatchMath.SelectCarves(matches, wall, _rng);

            foreach (DoorMatch m in carves)
            {
                ActivateDoor(roomA, m.AIndex, (DoorQuality)m.Quality, posB, m.BIndex);
                ActivateDoor(roomB, m.BIndex, (DoorQuality)m.Quality, posA, m.AIndex);
            }
            return carves.Count;
        }

        /// <summary>
        /// Mark one slot active on a room, creating the <see cref="DoorInstance"/> when the mirror moved a
        /// door onto a slot the room did not originally declare.
        /// </summary>
        private void ActivateDoor(RoomInstance room, int index, DoorQuality quality,
            Vector3Int targetRoom, int targetIndex)
        {
            DoorInstance door = GetDoorByIndex(room, index);
            if (door == null)
            {
                door = new DoorInstance
                {
                    doorIndex = index,
                    side = GetDoorSide(index),
                    tilePosition = GetDoorTilePosition(index),
                };
                room.doors.Add(door);
            }

            door.isActive = true;
            door.quality = quality;
            door.targetRoomPosition = targetRoom;
            door.targetDoorIndex = targetIndex;
        }

        /// <summary>
        /// The cell's own objects: the exit box (AS3 <c>createExit</c>), the checkpoint
        /// (AS3 <c>createCheck</c>) and the trial / battle door (AS3 <c>newRandomProb</c> →
        /// <c>createDoorProb</c>).
        /// </summary>
        private void PlaceCellObjects(LandDefinition land, RoomInstance room, LandCellPlan cell, int landStage)
        {
            if (cell.SuppressPlacement) return;

            if (cell.Exit != ExitKind.None)
            {
                string suffix = cell.Exit == ExitKind.Deep ? "1" : string.Empty;
                RoomPopulator.PlaceExit(room, land.exitLandId, suffix);

                // AS3 does NOT have a special "build the exit room" step, and that is the whole trap here.
                // The exit box is created with `prob = exitProb + param` (Location.as:2119), and the tail
                // of Location.createObj pushes every non-empty `prob` it sees into `land.probIds`
                // (:2080-2082) — which Land.buildProbs then builds like any other prob (Land.as:752-768).
                // So the exit room is a prob room, reached by the same machinery as a trial door, and the
                // only reason it needs naming here is that this port has no `probIds` list to push into:
                // without this call the box points at a room nobody built, and the entry refuses.
                //
                // Note the id is `exitLandId + suffix` — the *room* is `exit_plant1` for a Deep exit while
                // the box's prefix is still `exit_plant`. Both exist in the prob collection.
                //
                // `isBoss: false` — an exit room has no `<prob>` child at all, so AS3's Probation reads
                // `tip` as 0 and `tip != 2` turns the pet off there too (Probation.as:100-103).
                BuildAndRegisterProbRoom(room, (land.exitLandId ?? string.Empty) + suffix, isBoss: false);
            }

            if (cell.Checkpoint != CheckpointKind.None)
            {
                bool isBegin = cell.Checkpoint == CheckpointKind.Begin;
                ObjectInstance checkpoint = RoomPopulator.PlaceCheckpointMarker(room, isBegin);

                // AS3's second statement at the same branch (Location.as:2040-2046): the difficulty
                // override that turns the return teleport on. Applied AFTER the placement, as the oracle
                // does, rather than as one of its arguments — and the locked-variant id roll above stays
                // opt-in and off, because that one's consumer (lockpicking) still has no surface.
                //
                // `land.isProcedural` is AS3's `this.land.rnd`, and this branch only runs for a
                // procedural land anyway (checkpoints are planned by LandLayoutPlanner), so passing it
                // keeps the rule honest rather than hard-coding true.
                RoomPopulator.ApplyCheckpointTeleOn(checkpoint, land.isProcedural, _rng);

                // AS3's THIRD statement (Location.as:2101-2104) — the entry cell's checkpoint always arms
                // the return on the land's first stage, whatever the difficulty roll above said:
                //   `if(this.land.act.landStage == 0 && param1) this.cp.teleOn = true;`
                //
                // This is the half that was missing, and it is the one the player notices: without it a
                // Normal-difficulty run reaches `random_plant` stage 0 and the checkpoint the player is
                // standing on has no way back to the camp unless a 33 % roll happened to pass. It is
                // ordered after the difficulty override because the oracle's statement is.
                RoomPopulator.ApplyBeginCheckpointTeleOn(checkpoint, isBegin, landStage);
            }

            if (cell.Prob != ProbKind.None)
            {
                PlaceProbDoor(land, room, cell);
            }
        }

        /// <summary>
        /// AS3 <c>Land.newRandomProb(loc, maxlevel, imp)</c> (<c>Land.as:809-863</c>): choose a prob room
        /// and drop a <c>doorprob</c> / <c>doorboss</c> into the cell.
        ///
        /// <para><b>The plan already decided <i>whether</i> this cell gets a prob door</b> — the conf
        /// branches record <see cref="ProbKind.Forced"/> (the <c>imp</c> call) or
        /// <see cref="ProbKind.Chance"/> (the plain one) — so all that is left here is <i>which</i> prob,
        /// which is <see cref="ProbSelection"/>'s job, and the placement, which is
        /// <see cref="RoomPopulator.PlaceProbDoor"/>'s.</para>
        ///
        /// <para><b>Two orderings are copied from the oracle rather than chosen.</b> The roll is only
        /// spent when <see cref="ProbSelection.NeedsRoll"/> says so (<c>:839-846</c> draws in one branch
        /// only), and the prob room is only built when the door was actually placed
        /// (<c>:857-861</c> returns early when <c>createDoorProb</c> fails). Both matter because the draw
        /// comes off the stream shared by every later placement in the land.</para>
        /// </summary>
        private void PlaceProbDoor(LandDefinition land, RoomInstance room, LandCellPlan cell)
        {
            if (land == null || land.probRooms == null || land.probRooms.Count == 0)
            {
                // A cell that the conf marked for a prob door in a land that declares no <prob> children.
                // AS3 returns false from newRandomProb and places nothing; there is nothing to build from.
                return;
            }

            if (ProbContext == null || ProbContext.ProbRoomTemplates == null ||
                ProbContext.ProbRoomTemplates.Count == 0)
            {
                if (!_loggedMissingProbContext)
                {
                    _loggedMissingProbContext = true;
                    Debug.LogWarning(
                        $"[WorldBuilder] '{land.landId}' has {land.probRooms.Count} <prob> room(s) and the " +
                        "plan places prob doors, but no IProbDoorContext is available, so no doorprob / " +
                        "doorboss is placed. Supply the `prob` land's rooms and the trigger store to " +
                        "enable them; the doors are withheld rather than placed without a room behind them.");
                }
                return;
            }

            bool wantImp = cell.Prob == ProbKind.Forced;

            List<ProbRoomDefinition> eligible =
                ProbSelection.Eligible(land.probRooms, landStage, _builtProbRooms, ProbContext.CompletedProbKeys);
            if (eligible.Count == 0) return;

            int roll = ProbSelection.NeedsRoll(eligible, wantImp) ? _rng.Range(0, eligible.Count) : 0;
            ProbSelection.Choice choice = ProbSelection.SelectFrom(eligible, wantImp, roll);
            if (choice == null) return;

            if (RoomPopulator.PlaceProbDoor(room, choice.doorObjectId, choice.probId) == null)
            {
                // No spawn point in this room: AS3 returns false and does NOT build the prob room, so the
                // room is not marked built and a later cell may still open it.
                return;
            }

            _builtProbRooms.Add(choice.probId);

            BuildAndRegisterProbRoom(room, choice.probId, choice.isBoss);
        }

        /// <summary>
        /// Build the detached room a prob id names and register it so the door can open into it — the
        /// second half of AS3's prob pipeline (<c>Land.buildProb</c>, <c>Land.as:771-807</c>), which
        /// <c>buildProbs</c> runs for every id collected in <c>probIds</c> (<c>:752-768</c>).
        ///
        /// <para><b>Shared by the two callers because AS3 shares it.</b> A trial/battle door and the
        /// bottom-row exit box reach this by the same route in the oracle — both place an object whose
        /// <c>prob</c> attribute is non-empty, and <c>Location.createObj</c>'s tail collects it
        /// (<c>:2080-2082</c>). The port has no collection step, so each placement site calls this
        /// directly; a second copy of the find/build/register sequence is how one of them silently stops
        /// registering.</para>
        ///
        /// <para><b>Idempotent by lookup, not by a flag.</b> <c>ProbDoorContext.TryGetRoom</c> answers
        /// "already built", which is the port of <c>buildProb</c>'s opening
        /// <c>if(this.probs[nprob] != null) return false;</c> (<c>:774-777</c>) — and unlike a separate
        /// set it cannot disagree with the registry the runtime actually reads.</para>
        /// </summary>
        /// <param name="room">
        /// The room the door stands in. Used only to name the failure: a prob room that cannot be built
        /// leaves a door that leads nowhere, and which door matters.
        /// </param>
        /// <param name="probId">AS3 <c>nprob</c>. Empty means the land declared no exit — nothing to do.</param>
        /// <param name="isBoss">
        /// AS3 <c>tip == "2"</c> for this prob. Every other challenge room forbids the pet companion
        /// (<c>Probation.as:100-103</c>), so this has to reach <see cref="ProbRoomBuilder.Build"/>. The
        /// exit room passes <c>false</c>: it is built from no <c>&lt;prob&gt;</c> child, so its
        /// <c>tip</c> is 0.
        /// </param>
        private void BuildAndRegisterProbRoom(RoomInstance room, string probId, bool isBoss)
        {
            if (string.IsNullOrEmpty(probId)) return;

            if (ProbContext == null)
            {
                if (!_loggedMissingProbContext)
                {
                    _loggedMissingProbContext = true;
                    Debug.LogWarning(
                        "[WorldBuilder] No IProbDoorContext is available, so no prob room (including a " +
                        "land's exit room) can be built. Supply the `prob` land's rooms — see " +
                        "MapBridge, which builds the context before the land is built.");
                }
                return;
            }

            if (ProbContext.TryGetRoom(probId, out _)) return;

            RoomTemplate template = ProbRoomBuilder.FindRoom(ProbContext.ProbRoomTemplates, probId);
            if (template == null)
            {
                // The door exists and its room is missing from the collection. AS3's loop simply finds no
                // room and leaves `probs[id]` unset, so the door leads nowhere — reported rather than
                // silent, because the cause is always a data mismatch between the land's <prob> list (or
                // its `exit` attribute) and the rooms_prob collection.
                Debug.LogWarning(
                    $"[WorldBuilder] prob '{probId}' has no room in the prob collection, so the door placed " +
                    $"for it (in '{room?.id}') opens into nothing.");
                return;
            }

            RoomInstance probRoom = ProbRoomBuilder.Build(roomGenerator, template, probId, _rng, isBoss);
            if (probRoom != null)
            {
                ProbContext.RegisterProbRoom(probId, probRoom);
            }
        }

        /// <summary>
        /// Door connection data.
        /// </summary>
        private struct DoorConnection
        {
            public int door1Index;
            public int door2Index;
            public DoorQuality quality;
        }
    }
}
