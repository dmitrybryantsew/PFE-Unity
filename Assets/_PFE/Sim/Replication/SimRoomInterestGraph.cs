using System;
using System.Collections.Generic;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// The room-adjacency graph <see cref="SimReplicationInterestRules"/> needs, in the only form a
    /// pure layer can hold it: hashes and integer edges. No <c>UnityEngine</c>, no
    /// <c>RoomInstance</c>, no <c>Vector3Int</c> — the view layer resolves doors and land positions
    /// into an edge list and this class answers "which rooms does a peer in room X need?".
    ///
    /// <para><b>Why the graph is a separate object and not a parameter.</b> Interest is recomputed
    /// on a room change, which is rare but unbounded in cost if each computation rebuilt the
    /// adjacency: a land has one room per door pair, so a naive rebuild is O(rooms × doors) every
    /// time the player walks through a doorway. This type is built once per world lifetime (the
    /// caller caches it, exactly as <c>PfeReplicationWorldApplier.RefreshRooms</c> caches its room
    /// table) and every later query is a breadth-first walk over a compressed adjacency list.</para>
    ///
    /// <para><b>Why CSR and not <c>Dictionary&lt;ulong, List&lt;ulong&gt;&gt;</c>.</b> A peer's
    /// interest is computed on the main thread inside a network tick, so it must not allocate. The
    /// edge list is one <c>int[]</c> and one <c>int[]</c> of offsets; the traversal reuses a stamp
    /// array and a queue owned by the instance, so a repeated query costs zero bytes of garbage.
    /// The one allocation — <see cref="ExpandInto"/>'s destination list — belongs to the caller and
    /// is likewise reused.</para>
    ///
    /// <para><b>Determinism.</b> Edges are appended in the caller's room order and each room's
    /// neighbour list keeps the order its doors were authored in, so two processes that generated
    /// the same land produce the same adjacency and therefore the same interest set for the same
    /// room. That matters because the interest set decides which rooms are <i>filtered out</i> of a
    /// snapshot: a machine-dependent order would not change the set, but a machine-dependent
    /// <i>set</i> would desync what each peer is sent.</para>
    /// </summary>
    public sealed class SimRoomInterestGraph
    {
        /// <summary>Hard ceiling on a hop count. A 4-hop expansion of a 60-room land is the whole
        /// map, so a larger request is a caller bug rather than a tuning choice.</summary>
        public const int MaxHops = 4;

        private readonly ulong[] _hashes;
        private readonly Dictionary<ulong, int> _indexByHash;

        /// <summary>CSR offsets: room <c>i</c>'s neighbours are
        /// <c>_edges[_edgeStart[i] .. _edgeStart[i + 1])</c>.</summary>
        private readonly int[] _edgeStart;
        private readonly int[] _edges;

        // Traversal scratch, owned by the instance. `_visited[i] == _stamp` means "seen in THIS
        // query"; bumping the stamp instead of clearing the array is what makes a repeated query
        // free. A wrap after 2^31 queries is harmless: the first query after the wrap re-visits
        // everything, which is the same answer.
        private readonly int[] _visited;
        private readonly int[] _depth;
        private readonly int[] _queue;
        private int _stamp;

        private SimRoomInterestGraph(ulong[] hashes, int[] edgeStart, int[] edges)
        {
            _hashes = hashes;
            _edgeStart = edgeStart;
            _edges = edges;
            _visited = new int[hashes.Length];
            _depth = new int[hashes.Length];
            _queue = new int[hashes.Length];
            _indexByHash = new Dictionary<ulong, int>(hashes.Length);
            for (int i = 0; i < hashes.Length; i++)
            {
                // A duplicated hash is not a graph edge, it is two rooms claiming one identity —
                // which the world contract already treats as a broken world. First wins here so the
                // traversal stays total; the contract is the place that reports the duplicate.
                if (hashes[i] != 0UL && !_indexByHash.ContainsKey(hashes[i])) _indexByHash.Add(hashes[i], i);
            }
        }

        /// <summary>An empty graph. Every query answers "the local room only", which is the honest
        /// answer for a world that has not been generated yet.</summary>
        public static SimRoomInterestGraph Empty { get; } =
            new SimRoomInterestGraph(Array.Empty<ulong>(), new[] { 0 }, Array.Empty<int>());

        /// <summary>Number of rooms in the graph. Zero for <see cref="Empty"/>.</summary>
        public int RoomCount => _hashes.Length;

        /// <summary>Number of directed edges. Each door contributes one; the caller is expected to
        /// add both directions for an undirected doorway.</summary>
        public int EdgeCount => _edges.Length;

        /// <summary>
        /// Build the graph from a room-hash array and an undirected edge list. Edges naming an
        /// unknown endpoint are dropped rather than throwing: a door whose target room is not in the
        /// land (a prob-room doorway, a land whose neighbour failed to generate) is a legitimate
        /// shape and must not take the whole interest computation down with it.
        /// </summary>
        public static SimRoomInterestGraph Build(ulong[] roomHashes, int[] edgeFrom, int[] edgeTo)
        {
            if (roomHashes == null || roomHashes.Length == 0) return Empty;

            int count = roomHashes.Length;
            int edgeCount = edgeFrom != null && edgeTo != null
                ? Math.Min(edgeFrom.Length, edgeTo.Length)
                : 0;

            // Pass 1: degrees. A self edge is skipped here as well as in pass 2 so the offsets and
            // the fill agree — a degree counted but not filled would leave an uninitialised slot
            // pointing at whatever the previous room left there.
            var degrees = new int[count];
            for (int e = 0; e < edgeCount; e++)
            {
                int from = edgeFrom[e];
                int to = edgeTo[e];
                if (from < 0 || from >= count || to < 0 || to >= count || from == to) continue;
                degrees[from]++;
            }

            var edgeStart = new int[count + 1];
            for (int i = 0; i < count; i++) edgeStart[i + 1] = edgeStart[i] + degrees[i];

            // Pass 2: fill. `degrees` is reused as the running write cursor per room, which is why
            // the loop below decrements nothing and the offsets stay intact.
            var edges = new int[edgeStart[count]];
            var cursor = new int[count];
            Array.Copy(edgeStart, cursor, count);

            for (int e = 0; e < edgeCount; e++)
            {
                int from = edgeFrom[e];
                int to = edgeTo[e];
                if (from < 0 || from >= count || to < 0 || to >= count || from == to) continue;
                edges[cursor[from]++] = to;
            }

            return new SimRoomInterestGraph((ulong[])roomHashes.Clone(), edgeStart, edges);
        }

        /// <summary>Index of <paramref name="roomHash"/>, or false when the graph does not know it.</summary>
        public bool TryGetIndex(ulong roomHash, out int index)
        {
            if (roomHash == 0UL)
            {
                index = -1;
                return false;
            }
            return _indexByHash.TryGetValue(roomHash, out index);
        }

        /// <summary>Neighbours of one room, as indices. Returned as a slice of the CSR arrays —
        /// the caller must not retain it across a rebuild.</summary>
        public ArraySegment<int> NeighboursOf(int index)
        {
            if (index < 0 || index >= _hashes.Length) return ArraySegment<int>.Empty;
            return new ArraySegment<int>(_edges, _edgeStart[index], _edgeStart[index + 1] - _edgeStart[index]);
        }

        /// <summary>
        /// Append <paramref name="localHash"/> and every room within <paramref name="hops"/> graph
        /// steps to <paramref name="results"/>. The list is cleared first; its capacity is reused.
        ///
        /// <para>Returns the number of rooms appended. Zero means the local hash is not in the graph
        /// — the caller's cue to fall back to a local-only interest rather than to declare
        /// nothing, because a peer with an empty interest set would receive no deltas at all and
        /// that reads on screen as a frozen world.</para>
        /// </summary>
        public int ExpandInto(ulong localHash, int hops, List<ulong> results)
        {
            if (results == null) throw new ArgumentNullException(nameof(results));
            results.Clear();

            int start;
            if (!TryGetIndex(localHash, out start)) return 0;

            if (hops < 0) hops = 0;
            if (hops > MaxHops) hops = MaxHops;

            _stamp++;
            if (_stamp == int.MaxValue)
            {
                Array.Clear(_visited, 0, _visited.Length);
                _stamp = 1;
            }

            int head = 0;
            int tail = 0;
            _queue[tail++] = start;
            _visited[start] = _stamp;
            _depth[start] = 0;

            while (head < tail)
            {
                int current = _queue[head++];
                results.Add(_hashes[current]);

                int depth = _depth[current];
                if (depth >= hops) continue;

                int begin = _edgeStart[current];
                int end = _edgeStart[current + 1];
                for (int e = begin; e < end; e++)
                {
                    int next = _edges[e];
                    if (_visited[next] == _stamp) continue;
                    _visited[next] = _stamp;
                    _depth[next] = depth + 1;
                    _queue[tail++] = next;
                }
            }

            return results.Count;
        }

        /// <summary>Convenience wrapper allocating its own result array. Prefer
        /// <see cref="ExpandInto"/> on any path that runs per room change.</summary>
        public ulong[] Expand(ulong localHash, int hops)
        {
            var results = new List<ulong>(8);
            int count = ExpandInto(localHash, hops, results);
            return count == 0 ? Array.Empty<ulong>() : results.ToArray();
        }
    }
}
