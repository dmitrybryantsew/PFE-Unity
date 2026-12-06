using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core
{
    public class EncounterSector
    {
        public int id;
        public double pressure;
        public double limit;
        public int nodes;
    }

    public class PlacedActor
    {
        public double x;
        public double y;
        public string kind;
        public double cost;
    }

    /// <summary>
    /// Closed-door contact sector zoning and encounter density management.
    /// Enforces the >= 4-tile (16 squared distance) major defender spacing rule.
    /// Pure C#, zero UnityEngine references.
    /// </summary>
    public class RREncounters
    {
        public List<EncounterSector> sectors = new();
        public int rejected = 0;
        private readonly int[] _nodeSector;
        private readonly bool[] _isGate;
        private readonly int _w;
        private readonly int _h;
        private readonly RRArchitecture p;
        private readonly RRTactics tactics;
        private readonly List<PlacedActor> placed = new();
        private readonly double limit;

        public RREncounters(RRArchitecture plan, RRTactics model, int danger)
        {
            p = plan;
            tactics = model;
            limit = 2.8 + 2.2 * danger / 100.0;
            _w = p.W;
            _h = p.H;
            int W = _w;
            int totalCells = W * _h;

            _isGate = new bool[totalCells];
            _nodeSector = new int[totalCells];
            for (int i = 0; i < totalCells; i++) _nodeSector[i] = -1;

            foreach (var d in p.doors)
            {
                int doorH = RRScene.DoorHeight(d.id) - 1;
                for (int y = d.y - doorH; y <= d.y; y++)
                {
                    int idx = y * W + d.x;
                    if (idx >= 0 && idx < totalCells) _isGate[idx] = true;
                }
            }

            foreach (var d in p.hatches)
            {
                int idx0 = d.y * W + d.x;
                if (idx0 >= 0 && idx0 < totalCells) _isGate[idx0] = true;
                int idx1 = idx0 + 1;
                if (idx1 >= 0 && idx1 < totalCells) _isGate[idx1] = true;
            }

            bool[] active = new bool[totalCells];
            bool[] clearArr = tactics.clear;
            for (int i = 0; i < clearArr.Length && i < totalCells; i++)
            {
                if (!clearArr[i]) continue;
                bool touchesGate = _isGate[i] ||
                    (i + 1 < totalCells && _isGate[i + 1]) ||
                    (i - W >= 0 && _isGate[i - W]) ||
                    (i - W + 1 >= 0 && i - W + 1 < totalCells && _isGate[i - W + 1]);
                if (!touchesGate)
                {
                    active[i] = true;
                }
            }

            int[] queue = new int[totalCells];
            List<int>[] edgesArr = tactics.edges;
            for (int i = 0; i < totalCells; i++)
            {
                if (!active[i] || _nodeSector[i] >= 0) continue;

                var sector = new EncounterSector
                {
                    id = sectors.Count,
                    pressure = 0,
                    limit = limit,
                    nodes = 0
                };
                sectors.Add(sector);

                int head = 0, tail = 0;
                _nodeSector[i] = sector.id;
                queue[tail++] = i;

                while (head < tail)
                {
                    int curr = queue[head++];
                    sector.nodes++;
                    List<int> neighbors = edgesArr[curr];
                    if (neighbors == null) continue;
                    for (int k = 0; k < neighbors.Count; k++)
                    {
                        int next = neighbors[k];
                        if (next >= 0 && next < totalCells && active[next] && _nodeSector[next] < 0)
                        {
                            _nodeSector[next] = sector.id;
                            queue[tail++] = next;
                        }
                    }
                }

                // On large compound canvases many rooms connected by open ladders/archways merge
                // into one sector with thousands of nodes. Keep the exact authored limit for
                // normal-sized sectors (<= 250 nodes), and scale proportionally above that; local
                // density is still bounded by the 7-tile radius check and per-zone z.limit.
                if (sector.nodes > 250)
                {
                    sector.limit = limit * (sector.nodes / 250.0);
                }
            }
        }

        public int SectorAt(double ax, double ay)
        {
            int W = _w;
            int H = _h;
            int totalCells = _nodeSector.Length;
            int ix = (int)ax;
            int iy = (int)ay;
            int n = iy * W + ix;

            if (n >= 0 && n < totalCells)
            {
                int s = _nodeSector[n];
                if (s >= 0) return s;
            }
            if (n - 1 >= 0 && n - 1 < totalCells && _nodeSector[n - 1] >= 0) return _nodeSector[n - 1];
            if (n + 1 >= 0 && n + 1 < totalCells && _nodeSector[n + 1] >= 0) return _nodeSector[n + 1];
            if (n - W >= 0 && n - W < totalCells && _nodeSector[n - W] >= 0) return _nodeSector[n - W];
            if (n + W >= 0 && n + W < totalCells && _nodeSector[n + W] >= 0) return _nodeSector[n + W];

            // Fallback: search expanding local radius around (ix, iy) before scanning further out.
            int nearest = -1;
            double best = 1e9;
            int maxR = Math.Min(Math.Max(W, H), 16);
            int y0 = Math.Max(0, iy - maxR);
            int y1 = Math.Min(H - 1, iy + maxR);
            int x0 = Math.Max(0, ix - maxR);
            int x1 = Math.Min(W - 1, ix + maxR);

            for (int ny = y0; ny <= y1; ny++)
            {
                int rowOff = ny * W;
                double dy = (ny + 0.2) - ay - 0.5;
                double dySq = dy * dy;
                if (dySq >= best) continue;

                for (int nx = x0; nx <= x1; nx++)
                {
                    int sid = _nodeSector[rowOff + nx];
                    if (sid < 0) continue;

                    double dx = (nx + 1.0) - ax - 0.5;
                    double d = dx * dx + dySq;
                    if (d >= best) continue;

                    bool clear = true;
                    int steps = (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) * 5.0);
                    int denom = Math.Max(1, steps);
                    for (int step = 0; step <= steps; step++)
                    {
                        int xx = (int)(ax + 0.5 + dx * step / denom);
                        int yy = (int)(ay + 0.5 + dy * step / denom);
                        int gi = yy * W + xx;
                        if (p.Solid(xx, yy) || (gi >= 0 && gi < totalCells && _isGate[gi]))
                        {
                            clear = false;
                            break;
                        }
                    }
                    if (clear)
                    {
                        best = d;
                        nearest = sid;
                    }
                }
            }

            return nearest;
        }

        public double Separation(double ax, double ay)
        {
            double nearestSq = 196.0; // 14.0^2
            for (int i = 0; i < placed.Count; i++)
            {
                PlacedActor b = placed[i];
                double dSq = Distance(ax, ay, b.x, b.y);
                if (dSq < nearestSq) nearestSq = dSq;
            }
            return Math.Sqrt(nearestSq);
        }

        private static double Distance(double ax, double ay, double bx, double by)
        {
            double dx = ax - bx;
            double dy = ay - by;
            return dx * dx + dy * dy;
        }

        public bool Allows(double ax, double ay, string kind, double cost)
        {
            if (cost <= 0) return true;
            int sector = SectorAt(ax, ay);
            if (sector < 0)
            {
                rejected++;
                return false;
            }

            if (sectors[sector].pressure + cost > sectors[sector].limit + 0.0001)
            {
                rejected++;
                return false;
            }

            bool isMajor = kind == "enemy" || kind == "security";
            double near = cost;
            int count = placed.Count;
            for (int i = 0; i < count; i++)
            {
                PlacedActor b = placed[i];
                double dx = ax - b.x;
                if (dx > 7.0 || dx < -7.0) continue;
                double dy = ay - b.y;
                if (dy > 7.0 || dy < -7.0) continue;

                double dist = dx * dx + dy * dy;
                // Major defenders must have >= 4 tiles (16 squared distance) between anchors
                if (isMajor && (b.kind == "enemy" || b.kind == "security") && dist < 16.0)
                {
                    rejected++;
                    return false;
                }
                if (dist < 49.0)
                {
                    near += b.cost;
                }
            }

            if (near > limit + 1.0)
            {
                rejected++;
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                PlacedActor b = placed[i];
                double dx = ax - b.x;
                if (dx > 7.0 || dx < -7.0) continue;
                double dy = ay - b.y;
                if (dy > 7.0 || dy < -7.0) continue;
                if (dx * dx + dy * dy < 49.0)
                {
                    near = cost + b.cost;
                    for (int j = 0; j < count; j++)
                    {
                        if (j == i) continue;
                        PlacedActor other = placed[j];
                        double odx = b.x - other.x;
                        if (odx > 7.0 || odx < -7.0) continue;
                        double ody = b.y - other.y;
                        if (ody > 7.0 || ody < -7.0) continue;
                        if (odx * odx + ody * ody < 49.0)
                        {
                            near += other.cost;
                        }
                    }
                    if (near > limit + 1.0)
                    {
                        rejected++;
                        return false;
                    }
                }
            }

            return true;
        }

        public int Record(double ax, double ay, string kind, double cost)
        {
            int id = SectorAt(ax, ay);
            if (cost > 0)
            {
                if (id >= 0) sectors[id].pressure += cost;
                placed.Add(new PlacedActor
                {
                    x = ax,
                    y = ay,
                    kind = kind,
                    cost = cost
                });
            }
            return id;
        }
    }
}
