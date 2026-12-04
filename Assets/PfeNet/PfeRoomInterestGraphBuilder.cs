using System.Collections.Generic;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Map;
using PFE.Systems.Replication;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The room-adjacency graph a peer's interest declaration is expanded from, cached against the
    /// live land's identity and shape.
    ///
    /// <para><b>Extracted from <see cref="PfeReplicationSession"/> verbatim.</b> It was 160 lines of
    /// graph construction sitting between the session's peer bookkeeping and its projectile
    /// reconciliation. The only change is where the map comes from: it used to call
    /// <c>CurrentMap()</c> itself, and now takes the map as an argument, which is what makes the
    /// dirty-check readable without a live session.</para>
    /// </summary>
    internal sealed class PfeRoomInterestGraphBuilder
    {
        private SimRoomInterestGraph _graph;
        private LandMap _map;
        private int _rooms;
        private int _doors;
        private int _builds;
        private int _roomsDeclared;
        private readonly List<ulong> _scratch = new List<ulong>(16);

        /// <summary>How many times the graph has been rebuilt. Read by the play-test panel: a number
        /// that climbs in a quiet land means the cache key is not holding.</summary>
        internal int Builds => _builds;

        /// <summary>The size of the last declaration. Read by the play-test panel.</summary>
        internal int RoomsDeclared => _roomsDeclared;

        /// <summary>Whether a graph has ever been built. The client gates its retry budget on it.</summary>
        internal bool IsBuilt => _graph != null;

        /// <summary>Drop the cache, so the next build starts from the land as it is now.</summary>
        internal void Invalidate()
        {
            _graph = null;
        }

        /// <summary>How many graph steps count as "adjacent". One: a peer needs the room it is in and
        /// the rooms it can step into. Two would pull in every room the player could reach in two
        /// doorways, which is most of a land and defeats the point.</summary>
        internal const int InterestHops = 1;

        /// <summary>
        /// The set of rooms this peer needs, as a graph expansion from the room it stands in.
        ///
        /// <para><b>Why this is not "every room in the land".</b> That is what it used to be, and it
        /// meant the per-peer interest filter never filtered anything: every snapshot carried a delta
        /// for every active room, including all of their units, projectiles, drops and door states.
        /// The cost is not the filter, it is the bandwidth — a 30-unit room is roughly 4.4 KB of
        /// records per snapshot, and a land with three active rooms therefore cost about 13 KB per
        /// snapshot per peer, i.e. 200 KB/s at 15 Hz. Narrowing the declared set to the rooms a peer
        /// can actually see is the single largest bandwidth win available without touching the wire
        /// format.</para>
        ///
        /// <para><b>Why a zero local hash still declares nothing.</b> Zero means "between rooms" — a
        /// state the protocol treats as legal. Declaring the whole land for it would undo the
        /// narrowing exactly when the player is in a doorway; declaring nothing is also wrong,
        /// because the peer would receive no deltas at all. So the caller keeps its previous
        /// declaration until the player lands in a room, which is what
        /// <see cref="PublishLocalRoomTransition"/> and the interest update already do.</para>
        /// </summary>
        internal SimPeerInterest BuildInterest(ulong localHash, LandMap map)
        {
            SimRoomInterestGraph graph = Graph(map);
            _scratch.Clear();

            if (graph == null || localHash == 0UL)
            {
                return new SimPeerInterest(localHash, null);
            }

            int declared = graph.ExpandInto(localHash, InterestHops, _scratch);
            if (declared == 0)
            {
                // The local room is not in the graph: a prob room (registered outside the land map),
                // or a room the land lookup has not produced yet. Falling back to the local room
                // alone keeps the one room the player is actually standing in; declaring nothing
                // would freeze the peer's whole world.
                _scratch.Add(localHash);
                declared = 1;
            }

            _roomsDeclared = declared;
            return new SimPeerInterest(localHash, _scratch);
        }

        /// <summary>
        /// The room-adjacency graph for the live land, cached against the map's identity and shape.
        ///
        /// <para><b>Where the edges come from.</b> Two sources, deliberately. Authored doors are the
        /// real connectivity (<c>DoorInstance.targetRoomPosition</c> names the room the door leads
        /// to), and they are added in BOTH directions because a door is authored on one side of a
        /// pair. Land-grid neighbours are added on top: a room can also be entered through a land
        /// edge or a Z-layer transition, neither of which authors a door, and a peer that arrives
        /// that way must already be receiving the room's deltas or its first frames there are
        /// empty.</para>
        ///
        /// <para><b>Why the cache key is (map, rooms, doors).</b> The same dirty-check the world
        /// applier uses: a room streaming in changes the room count, a door being carved changes the
        /// door count, and a land rebuild changes the map instance. Nothing else can change the
        /// graph, so the steady-state cost is three comparisons.</para>
        /// </summary>
        private SimRoomInterestGraph Graph(LandMap map)
        {
            if (map == null) return null;

            int roomCount = 0;
            int doorCount = 0;
            foreach (RoomInstance room in map.GetAllRooms())
            {
                if (room == null || string.IsNullOrEmpty(room.id)) continue;
                roomCount++;
                doorCount += room.doors != null ? room.doors.Count : 0;
            }

            if (roomCount == 0) return null;

            if (_graph != null
                && ReferenceEquals(map, _map)
                && roomCount == _rooms
                && doorCount == _doors)
            {
                return _graph;
            }

            var rooms = new List<RoomInstance>(roomCount);
            var indexByLandPosition = new Dictionary<Vector3Int, int>(roomCount);
            foreach (RoomInstance room in map.GetAllRooms())
            {
                if (room == null || string.IsNullOrEmpty(room.id)) continue;
                int index = rooms.Count;
                rooms.Add(room);
                // First wins. Two rooms claiming one land position is a broken land, which the world
                // contract reports; this table must stay total regardless.
                if (!indexByLandPosition.ContainsKey(room.landPosition))
                {
                    indexByLandPosition.Add(room.landPosition, index);
                }
            }

            var hashes = new ulong[rooms.Count];
            for (int i = 0; i < rooms.Count; i++)
            {
                hashes[i] = SimSnapshotProjectionRules.RoomKey(rooms[i].id);
            }

            var edgeFrom = new List<int>(doorCount * 2 + rooms.Count * 4);
            var edgeTo = new List<int>(doorCount * 2 + rooms.Count * 4);

            for (int i = 0; i < rooms.Count; i++)
            {
                List<DoorInstance> doors = rooms[i].doors;
                if (doors != null)
                {
                    for (int d = 0; d < doors.Count; d++)
                    {
                        DoorInstance door = doors[d];
                        if (door == null) continue;
                        int target;
                        if (!indexByLandPosition.TryGetValue(door.targetRoomPosition, out target)) continue;
                        AddEdge(edgeFrom, edgeTo, i, target);
                    }
                }

                Vector3Int position = rooms[i].landPosition;
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x + 1, position.y, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x - 1, position.y, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x, position.y + 1, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x, position.y - 1, position.z);
            }

            _graph = SimRoomInterestGraph.Build(
                hashes, edgeFrom.ToArray(), edgeTo.ToArray());
            _map = map;
            _rooms = roomCount;
            _doors = doorCount;
            _builds++;

            return _graph;
        }

        /// <summary>Add both directions of one doorway. A door is authored on one side of a pair, so
        /// a one-way edge would let a peer see into the room it is about to enter but not the room it
        /// just left — which is exactly the frame the transition lands on.</summary>
        private static void AddEdge(List<int> from, List<int> to, int a, int b)
        {
            if (a == b) return;
            from.Add(a);
            to.Add(b);
            from.Add(b);
            to.Add(a);
        }

        private static void AddGridEdge(
            Dictionary<Vector3Int, int> indexByLandPosition,
            List<int> from, List<int> to, int source, int x, int y, int z)
        {
            int target;
            if (!indexByLandPosition.TryGetValue(new Vector3Int(x, y, z), out target)) return;
            AddEdge(from, to, source, target);
        }
    }
}
