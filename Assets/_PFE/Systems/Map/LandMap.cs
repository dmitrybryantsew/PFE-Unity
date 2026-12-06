using System;
using System.Collections.Generic;
using PFE.Systems.Audio;
using UnityEngine;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Land map - 3D world container for rooms.
    /// From AS3: Land class - manages room grid and streaming.
    /// </summary>
    public class LandMap
    {
        private readonly IMusicService _music;

        public LandMap(IMusicService music = null)
        {
            _music = music;
        }

        /// <summary>
        /// The service active rooms play prop landing samples through — thread E, replacing the retired
        /// <c>SoundBus.Current</c>. Pushed once by <c>GameLifetimeScope</c> (optional scene service, so
        /// a soundless scene leaves this null and every room stays silent, the oracle's answer for a
        /// prop with no <c>@fall</c>).
        ///
        /// <para><b>Stamped per heartbeat rather than at room creation.</b> Rooms come from two births —
        /// <c>RoomGenerator</c> and save restore — and this is the one owner that sees both, because only
        /// <see cref="currentRoom"/> ever steps its physics layer (<c>Land.step()</c>'s port) and the
        /// stamp lands in the same call that steps it.</para>
        /// </summary>
        public ISoundService SoundService { get; set; }

        // Room storage
        private Dictionary<Vector3Int, RoomInstance> rooms = new Dictionary<Vector3Int, RoomInstance>();

        // Current state
        public RoomInstance currentRoom { get; private set; }
        public RoomInstance previousRoom { get; private set; }
        private Vector3Int currentCoord;

        // Bounds
        public Vector3Int minBounds;
        public Vector3Int maxBounds;

        // Special rooms storage (probation, boss rooms, etc.)
        private Dictionary<string, Dictionary<Vector3Int, RoomInstance>> specialRooms = new Dictionary<string, Dictionary<Vector3Int, RoomInstance>>();

        /// <summary>
        /// Initialize land map.
        /// </summary>
        public void Initialize(Vector3Int min, Vector3Int max)
        {
            minBounds = min;
            maxBounds = max;

            // A new land means a new cell size. The authored default is 48x25; a procedural land
            // overrides it right after this call (ProceduralLandBuilder.ApplyBuildResult), and every
            // land that never declares one keeps the authored grid. Resetting here is what stops a
            // mod land's canvas leaking into the next land that is built.
            WorldConstants.ResetCellSize();

            // Clear existing
            rooms.Clear();
            specialRooms.Clear();
            currentRoom = null;
            previousRoom = null;
        }

        /// <summary>
        /// Add a room to the map.
        /// </summary>
        public void AddRoom(RoomInstance room, Vector3Int position)
        {
            if (room == null)
            {
                Debug.LogError($"Attempted to add null room at position {position}");
                return;
            }

            // A bare `rooms[position] = room` resolves a coordinate clash by insertion order, and
            // that order comes from Resources.LoadAll / list order — i.e. arbitrarily. That is how
            // room_0_0_1 and room_0_0 both came to occupy (0,0,0) and the player spawned into the
            // upper level. Keep the incumbent so the outcome is deterministic, and name the room
            // that lost so a duplicate land coordinate is visible rather than silent.
            if (rooms.TryGetValue(position, out RoomInstance incumbent) && incumbent != room)
            {
                Debug.LogWarning(
                    $"[LandMap] Two rooms claim {position}: keeping '{incumbent.id}', dropping " +
                    $"'{room.id}'. A duplicate land coordinate is a data bug — check the room's " +
                    $"x/y/z in the source XML (z is a separate axis, not a backdrop).");
                return;
            }

            room.landPosition = position;
            rooms[position] = room;
        }

        /// <summary>
        /// Get room at position.
        /// </summary>
        public RoomInstance GetRoom(Vector3Int position)
        {
            if (rooms.ContainsKey(position))
            {
                return rooms[position];
            }
            return null;
        }

        /// <summary>
        /// Check if room exists at position.
        /// </summary>
        public bool HasRoom(Vector3Int position)
        {
            return rooms.ContainsKey(position);
        }

        /// <summary>
        /// The cell a layer toggle from <paramref name="from"/> would land in, or <c>null</c> when there
        /// is nothing there.
        ///
        /// <para>Port of the <c>param1 == 5</c> branch of <c>Land.gotoLoc</c>
        /// (<c>Land.as:1302</c>): x and y are unchanged and <c>locZ = 1 - locZ</c>
        /// (<c>:1330-1332</c>), then the result is looked up in <c>locs[x][y][z]</c> (<c>:1351</c>).
        /// A missing cell makes AS3 return <c>null</c> and leave the player where they are
        /// (<c>:1335-1346</c>) — it does not fall back to anything.</para>
        ///
        /// <para><b>Why this is a separate operation rather than a fifth adjacency.</b>
        /// <see cref="GetAdjacentPositions"/> exists to serve <c>gotoLoc(1..4)</c> and
        /// <see cref="FindPath"/>'s BFS, and in AS3 those are strictly in-plane. Case 5 is the only
        /// direction that touches z, and it is reached from an object's script rather than from a
        /// boundary crossing — so folding it into the adjacency set would make the pathfinder believe
        /// two layers of one cell are connected, which they are not.</para>
        /// </summary>
        public Vector3Int? GetLayerToggleTarget(Vector3Int from)
        {
            Vector3Int target = new Vector3Int(from.x, from.y, 1 - from.z);
            return HasRoom(target) ? target : (Vector3Int?)null;
        }

        /// <summary>
        /// The cell <paramref name="delta"/> layers away from <paramref name="from"/> on the same
        /// <c>(x, y)</c>, or <c>null</c> when nothing is there.
        ///
        /// <para><b>Why this exists next to <see cref="GetLayerToggleTarget"/> rather than replacing it.</b>
        /// AS3's <c>locZ = 1 - locZ</c> (<c>Land.as:1330-1332</c>) is a <i>flip</i>, and a flip is only a
        /// step when the stack is exactly two deep: at <c>D = 2</c>, <c>1 - z</c> and
        /// <c>z + (z == 0 ? +1 : -1)</c> are the same number. A land with more than two bands cannot be
        /// expressed as a flip at all — <c>1 - 2</c> is <c>-1</c>, not <c>3</c> — so a multi-band door has
        /// to say how far it goes. Authored story lands keep using the flip, unchanged, which is what
        /// keeps their behaviour pinned to the oracle.</para>
        ///
        /// <para><b>The step is not an adjacency either.</b> Same reasoning as the toggle: two bands of one
        /// cell share <c>(x, y)</c> and one Unity world origin, and <see cref="GetAdjacentPositions"/> serves
        /// <c>gotoLoc(1..4)</c> and <see cref="FindPath"/>, both of which are strictly in-plane in AS3.
        /// Folding z into the adjacency set would make the pathfinder believe bands are connected by
        /// walking, which they are not.</para>
        /// </summary>
        /// <param name="from">The cell the player is standing in.</param>
        /// <param name="delta">
        /// How many bands to move: negative goes towards the street, positive towards the interior.
        /// Zero is refused — that is not a step, and returning <paramref name="from"/> would let a caller
        /// "transition" into the room it is already in.
        /// </param>
        public Vector3Int? GetLayerStepTarget(Vector3Int from, int delta)
        {
            if (delta == 0)
            {
                return null;
            }

            Vector3Int target = new Vector3Int(from.x, from.y, from.z + delta);
            return HasRoom(target) ? target : (Vector3Int?)null;
        }

        /// <summary>
        /// Switch to room at position.
        /// From AS3: Land.ativateLoc()
        /// </summary>
        public bool SwitchRoom(Vector3Int position, Vector2? spawnPos = null)
        {
            RoomInstance targetRoom = GetRoom(position);
            if (targetRoom == null)
            {
                Debug.LogError($"No room at position {position}");
                return false;
            }

            // Deactivate current room
            if (currentRoom != null)
            {
                previousRoom = currentRoom;
                currentRoom.Deactivate();
            }

            // Activate new room
            currentRoom = targetRoom;
            currentCoord = position;
            currentRoom.Activate();

            // Trigger ambient music for this room
            string track = currentRoom.environment.musicTrack;
            if (!string.IsNullOrEmpty(track))
                _music?.PlayAmbient(track);

            return true;
        }

        /// <summary>
        /// Update the tracked current room WITHOUT touching activation state, music or the
        /// room's own Activate/Deactivate callbacks.
        ///
        /// <see cref="SwitchRoom"/> is the world-build / load path and does all of that. But a
        /// door transition goes through <c>RoomStreamingManager.ActivateRoom</c>, which flips
        /// <c>isActive</c> and never told LandMap anything — so <c>currentRoom</c> stayed on the
        /// room the player started in. Because <see cref="RoomInstance.Update"/> early-returns
        /// when the room is not active, and the streaming manager had just deactivated that old
        /// room, <c>LandMap.Update()</c> became a no-op: the room the player is actually standing
        /// in never ticked its units or objects.
        ///
        /// Bookkeeping is mirrored from SwitchRoom (previousRoom / currentCoord) so the two paths
        /// stay consistent. Activation is deliberately left to the streaming manager.
        /// </summary>
        public void SetCurrentRoom(RoomInstance room)
        {
            if (room == null || room == currentRoom)
            {
                return;
            }

            previousRoom = currentRoom;
            currentRoom = room;
            currentCoord = room.landPosition;
        }

        /// <summary>
        /// Get current room position.
        /// </summary>
        public Vector3Int GetCurrentPosition()
        {
            return currentCoord;
        }

        /// <summary>
        /// Get all rooms.
        /// </summary>
        public IEnumerable<RoomInstance> GetAllRooms()
        {
            return rooms.Values;
        }

        /// <summary>
        /// Get room count.
        /// </summary>
        public int GetRoomCount()
        {
            return rooms.Count;
        }

        /// <summary>
        /// Global cheat / debug flag matching AS3 World.w.drawAllMap.
        /// When true, map rendering and queries treat all rooms as visible.
        /// </summary>
        public bool DrawAllMap { get; set; } = false;

        /// <summary>
        /// Reveals all rooms on this land map by marking their isVisited flag true.
        /// Matches the AS3 console command 'map'.
        /// </summary>
        public void RevealAllRooms(bool visited = true)
        {
            foreach (var room in rooms.Values)
            {
                if (room != null)
                {
                    room.isVisited = visited;
                }
            }
            DrawAllMap = visited;
        }

        /// <summary>
        /// Update active room.
        /// From AS3: Land.step()
        /// </summary>
        public void Update()
        {
            Update(RoomObjectPhysicsLayer.LegacyPerFrameDeltaTime);
        }

        /// <summary>
        /// Update the active room with an explicit simulation step. The step is forwarded to the
        /// current room only — the previous room gets <see cref="RoomInstance.UpdateLimited"/>, which
        /// runs no physics.
        /// </summary>
        public void Update(float deltaTime)
        {
            if (currentRoom != null)
            {
                currentRoom.SoundService = SoundService;
                currentRoom.Update(deltaTime);
            }

            // Optionally update previous room (limited updates)
            if (previousRoom != null && previousRoom != currentRoom)
            {
                previousRoom.UpdateLimited();
            }
        }

        /// <summary>
        /// Add a special room (probation, boss, etc.).
        /// From AS3: Land.buildProb()
        /// </summary>
        public void AddSpecialRoom(string probId, RoomInstance room, Vector3Int position)
        {
            if (!specialRooms.ContainsKey(probId))
            {
                specialRooms[probId] = new Dictionary<Vector3Int, RoomInstance>();
            }

            room.landPosition = position;
            specialRooms[probId][position] = room;
        }

        /// <summary>
        /// Get special room.
        /// </summary>
        public RoomInstance GetSpecialRoom(string probId, Vector3Int position)
        {
            if (specialRooms.ContainsKey(probId) && specialRooms[probId].ContainsKey(position))
            {
                return specialRooms[probId][position];
            }
            return null;
        }

        /// <summary>
        /// Visit every special room this land holds, with the prob id it was built under.
        ///
        /// <para>The save writer is the caller. <see cref="specialRooms"/> is keyed by prob id and then
        /// by position — two dictionaries, which JsonUtility cannot carry — so the writer flattens it
        /// into one entry per room and needs a way to walk it without taking a copy.</para>
        /// </summary>
        public void ForEachSpecialRoom(Action<string, Vector3Int, RoomInstance> visit)
        {
            if (visit == null) return;

            foreach (KeyValuePair<string, Dictionary<Vector3Int, RoomInstance>> prob in specialRooms)
            {
                foreach (KeyValuePair<Vector3Int, RoomInstance> room in prob.Value)
                {
                    if (room.Value != null) visit(prob.Key, room.Key, room.Value);
                }
            }
        }

        /// <summary>
        /// Check if position is within bounds.
        /// </summary>
        public bool IsInBounds(Vector3Int position)
        {
            return position.x >= minBounds.x && position.x < maxBounds.x &&
                   position.y >= minBounds.y && position.y < maxBounds.y &&
                   position.z >= minBounds.z && position.z < maxBounds.z;
        }

        /// <summary>
        /// Get adjacent room positions.
        /// </summary>
        public List<Vector3Int> GetAdjacentPositions(Vector3Int position)
        {
            List<Vector3Int> adjacent = new List<Vector3Int>();

            Vector3Int[] directions = new Vector3Int[]
            {
                new Vector3Int(1, 0, 0),   // Right
                new Vector3Int(-1, 0, 0),  // Left
                new Vector3Int(0, 1, 0),   // Down
                new Vector3Int(0, -1, 0),  // Up
            };

            foreach (var dir in directions)
            {
                Vector3Int adjacentPos = position + dir;
                if (IsInBounds(adjacentPos))
                {
                    adjacent.Add(adjacentPos);
                }
            }

            return adjacent;
        }

        /// <summary>
        /// Find path between two positions (simple BFS).
        /// </summary>
        public List<Vector3Int> FindPath(Vector3Int start, Vector3Int end)
        {
            if (!HasRoom(start) || !HasRoom(end))
            {
                return null;
            }

            Queue<Vector3Int> queue = new Queue<Vector3Int>();
            Dictionary<Vector3Int, Vector3Int> cameFrom = new Dictionary<Vector3Int, Vector3Int>();

            queue.Enqueue(start);
            cameFrom[start] = start;

            while (queue.Count > 0)
            {
                Vector3Int current = queue.Dequeue();

                if (current == end)
                {
                    // Reconstruct path
                    List<Vector3Int> path = new List<Vector3Int>();
                    while (current != start)
                    {
                        path.Add(current);
                        current = cameFrom[current];
                    }
                    path.Add(start);
                    path.Reverse();
                    return path;
                }

                foreach (var neighbor in GetAdjacentPositions(current))
                {
                    if (!HasRoom(neighbor) || cameFrom.ContainsKey(neighbor))
                    {
                        continue;
                    }

                    cameFrom[neighbor] = current;
                    queue.Enqueue(neighbor);
                }
            }

            return null; // No path found
        }

        /// <summary>
        /// Save all room states.
        /// </summary>
        public void SaveState()
        {
            foreach (var kvp in rooms)
            {
                kvp.Value.SaveState();
            }

            foreach (var probKvp in specialRooms)
            {
                foreach (var roomKvp in probKvp.Value)
                {
                    roomKvp.Value.SaveState();
                }
            }
        }

        /// <summary>
        /// Load room states.
        /// </summary>
        public void LoadState()
        {
            foreach (var kvp in rooms)
            {
                kvp.Value.LoadState();
            }

            foreach (var probKvp in specialRooms)
            {
                foreach (var roomKvp in probKvp.Value)
                {
                    roomKvp.Value.LoadState();
                }
            }
        }

        /// <summary>
        /// Clear all rooms.
        /// </summary>
        public void Clear()
        {
            rooms.Clear();
            specialRooms.Clear();
            currentRoom = null;
            previousRoom = null;
        }
    }
}
