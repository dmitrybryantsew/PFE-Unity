using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core
{
    public class TacticsEntry
    {
        public int slot;
        public int x;
        public int y;
        public int node;
    }

    public class TacticsReach
    {
        public Dictionary<int, int> distances = new();
        public Dictionary<int, int> parents = new();
        public int start;
    }

    public class TurretTargetInfo
    {
        public double x;
        public double y;
        public string kind;
    }

    public class TurretTacticsInfo
    {
        public string uid;
        public int x;
        public int y;
        public string id;
        public string mount;
        public int turn;
        public double ox;
        public double oy;
        public string zone;
        public double score;
        public TurretTargetInfo target;
    }

    /// <summary>
    /// Conservative tactical movement, line-of-sight raycasting, and covered approach model.
    /// Pure C#, zero UnityEngine references.
    /// </summary>
    public class RRTactics
    {
        public List<TacticsEntry> entries = new();
        public List<int>[] edges;
        public bool[] stand;
        public bool[] clear;
        private readonly RRArchitecture p;
        private readonly bool[] _solid;
        private readonly int _w;
        private readonly int _h;

        private const double MaxTurretEngageRange = 24.0;
        private const double MaxTurretEngageRangeSq = MaxTurretEngageRange * MaxTurretEngageRange;
        private static readonly double[] BodyOffsetsX = { 0.2, 1.0, 1.8 };
        private static readonly double[] BodyOffsetsY = { -0.8, 0.1, 0.8 };

        public RRTactics(RRArchitecture plan)
        {
            p = plan;
            int W = p.W;
            int H = p.H;
            _w = W;
            _h = H;
            int TotalCells = W * H;

            edges = new List<int>[TotalCells];
            stand = new bool[TotalCells];
            clear = new bool[TotalCells];
            _solid = new bool[TotalCells];

            bool[] climb = new bool[TotalCells];
            bool[] slope = new bool[TotalCells];
            sbyte[] direction = new sbyte[TotalCells];
            bool[] hard = new bool[TotalCells];
            byte[] flags = new byte[TotalCells];

            const byte FWaterOrSlopeMod = 1;
            const byte FLadder = 2;
            const byte FPlatform = 4;
            const byte FStairUp = 8;
            const byte FStairDown = 16;

            for (int y = 0; y < H; y++)
            {
                int rowOff = y * W;
                for (int x = 0; x < W; x++)
                {
                    int idx = rowOff + x;
                    string code = p.grid[y, x];
                    bool isSol = false;
                    byte f = 0;
                    if (code != null && code.Length > 0)
                    {
                        char c0 = code[0];
                        if (c0 >= 'A' && c0 <= 'T') isSol = true;
                        for (int k = 1; k < code.Length; k++)
                        {
                            char ck = code[k];
                            if (ck == '*' || ck == ',' || ck == ';') f |= FWaterOrSlopeMod;
                            else if (ck == 'А') f |= FLadder;
                            else if (ck == '-') f |= FPlatform;
                            else if (ck == 'В') f |= FStairUp;
                            else if (ck == 'Г') f |= FStairDown;
                        }
                    }
                    _solid[idx] = isSol;
                    hard[idx] = isSol;
                    flags[idx] = f;
                }
            }

            foreach (var window in p.windows)
            {
                int wh = RRScene.WindowHeight(window.id);
                for (int dy = 0; dy < wh; dy++)
                {
                    int wi = (window.y - dy) * W + window.x;
                    if (wi >= 0 && wi < TotalCells) hard[wi] = true;
                }
            }

            for (int y = 1; y < H; y++)
            {
                int rowOff = y * W;
                int prevRowOff = rowOff - W;
                int nextRowOff = rowOff + W;
                bool hasBelow = y < H - 1;

                for (int x = 0; x < W - 1; x++)
                {
                    int i = rowOff + x;
                    if (hard[i] || hard[i + 1] || hard[prevRowOff + x] || hard[prevRowOff + x + 1]) continue;
                    if (((flags[i] | flags[i + 1] | flags[prevRowOff + x] | flags[prevRowOff + x + 1]) & FWaterOrSlopeMod) != 0)
                    {
                        continue;
                    }

                    clear[i] = true;
                    edges[i] = new List<int>(4);
                    climb[i] = (flags[i + 1] & FLadder) != 0;

                    bool isSlope = false;
                    sbyte sDir = 0;
                    int syMax = hasBelow ? y + 1 : y;
                    for (int sy = y; sy <= syMax; sy++)
                    {
                        int sOff = sy * W;
                        for (int sx = x; sx <= x + 1; sx++)
                        {
                            byte sf = flags[sOff + sx];
                            if ((sf & (FStairUp | FStairDown)) != 0)
                            {
                                isSlope = true;
                                sDir = (sf & FStairDown) != 0 ? (sbyte)1 : (sbyte)-1;
                            }
                        }
                    }
                    slope[i] = isSlope;
                    direction[i] = sDir;

                    bool canStand = isSlope;
                    if (!canStand && hasBelow)
                    {
                        int b0 = nextRowOff + x;
                        if (hard[b0] || (flags[b0] & FPlatform) != 0 || ((flags[b0] & FLadder) != 0 && (flags[i] & FLadder) == 0))
                        {
                            canStand = true;
                        }
                        else
                        {
                            int b1 = b0 + 1;
                            if (hard[b1] || (flags[b1] & FPlatform) != 0 || ((flags[b1] & FLadder) != 0 && (flags[i + 1] & FLadder) == 0))
                            {
                                canStand = true;
                            }
                        }
                    }
                    stand[i] = canStand;
                }
            }

            for (int y = 1; y < H; y++)
            {
                int rowOff = y * W;
                for (int x = 0; x < W - 1; x++)
                {
                    int i = rowOff + x;
                    if (!clear[i]) continue;

                    List<int> edgeList = edges[i];
                    bool standI = stand[i];
                    bool climbI = climb[i];
                    bool slopeI = slope[i];
                    int dirI = direction[i];

                    for (int dx = -1; dx <= 1; dx += 2)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= W - 1) continue;
                        int n = i + dx;
                        if (clear[n] && (standI || stand[n] || climbI || climb[n]))
                        {
                            edgeList.Add(n);
                        }

                        for (int dy = -1; dy <= 1; dy += 2)
                        {
                            int d = n + dy * W;
                            if (d >= 0 && d < TotalCells && clear[d] && (slopeI || slope[d]) &&
                                dy == dx * (slopeI ? dirI : direction[d]) &&
                                (clear[n] || (i + dy * W >= 0 && i + dy * W < TotalCells && clear[i + dy * W])))
                            {
                                edgeList.Add(d);
                            }
                        }
                    }

                    if (i - W >= 0 && clear[i - W] && (climbI || climb[i - W]))
                    {
                        edgeList.Add(i - W);
                    }
                    if (i + W < TotalCells && clear[i + W])
                    {
                        edgeList.Add(i + W);
                    }
                }
            }

            for (int slot = 0; slot < 22; slot++)
            {
                if (p.ports[slot] >= 2)
                {
                    PortRect b = RRPorts.Rect(slot, p.ports[slot], W, H);
                    int px = RRPorts.Vertical(slot) ? b.x0 : (slot >= 11 ? 0 : W - 2);
                    int py = RRPorts.Vertical(slot) ? (slot >= 17 ? 1 : H - 1) : b.y1;
                    entries.Add(new TacticsEntry
                    {
                        slot = slot,
                        x = px,
                        y = py,
                        node = py * W + px
                    });
                }
            }
        }

        public bool Line(double ax, double ay, double bx, double by)
        {
            double dx = bx - ax;
            double dy = by - ay;
            int steps = (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) * 5.0);
            if (steps <= 1) return true;
            double invSteps = 1.0 / steps;
            double stepX = dx * invSteps;
            double stepY = dy * invSteps;
            double cx = ax;
            double cy = ay;
            int w = _w;
            int h = _h;
            bool[] solid = _solid;
            for (int i = 1; i < steps; i++)
            {
                cx += stepX;
                cy += stepY;
                int xx = (int)cx;
                int yy = (int)cy;
                if (xx < 0 || xx >= w || yy < 0 || yy >= h || solid[yy * w + xx]) return false;
            }
            return true;
        }

        public bool Exposed(TurretTacticsInfo t, double x, double y)
        {
            double dx = x - t.ox;
            double dy = y - t.oy;
            double angle = Math.Atan2(dy, dx) * (180.0 / Math.PI);

            if (t.mount == "ceiling" && angle > -150 && angle < -30) return false;
            if (t.id == "armturret" && (t.turn > 0 ? Math.Abs(angle) > 30 : Math.Abs(angle) < 150)) return false;

            return Line(t.ox, t.oy, x, y);
        }

        public bool BodyExposed(TurretTacticsInfo t, int x, int y)
        {
            for (int ix = 0; ix < 3; ix++)
            {
                double px = x + BodyOffsetsX[ix];
                for (int iy = 0; iy < 3; iy++)
                {
                    if (Exposed(t, px, y + BodyOffsetsY[iy])) return true;
                }
            }
            return false;
        }

        public bool ProtectsEntry(TurretTacticsInfo t)
        {
            int W = _w;
            foreach (var e in entries)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int node = (e.y + dy) * W + e.x + dx;
                        if (node >= 0 && node < clear.Length && clear[node] && BodyExposed(t, e.x + dx, e.y + dy))
                        {
                            return false;
                        }
                    }
                }
            }
            return !BodyExposed(t, p.spawn.x, p.spawn.y);
        }

        public HashSet<int> BlockedBy(List<TurretTacticsInfo> turrets)
        {
            int W = _w;
            int H = _h;
            var blocked = new HashSet<int>();
            int r = (int)MaxTurretEngageRange;

            for (int ti = 0; ti < turrets.Count; ti++)
            {
                TurretTacticsInfo t = turrets[ti];
                int x0 = Math.Max(0, t.x - r);
                int x1 = Math.Min(W - 2, t.x + r);
                int y0 = Math.Max(1, t.y - r);
                int y1 = Math.Min(H - 1, t.y + r);

                for (int y = y0; y <= y1; y++)
                {
                    int rowOff = y * W;
                    double dy = (y + 0.1) - t.oy;
                    double dySq = dy * dy;
                    for (int x = x0; x <= x1; x++)
                    {
                        int i = rowOff + x;
                        if (!clear[i] || blocked.Contains(i)) continue;
                        double dx = (x + 1.0) - t.ox;
                        if (dx * dx + dySq > MaxTurretEngageRangeSq) continue;
                        if (BodyExposed(t, x, y))
                        {
                            blocked.Add(i);
                        }
                    }
                }
            }
            return blocked;
        }

        public TacticsReach Flood(int start, HashSet<int> blocked = null)
        {
            var reach = new TacticsReach { start = start };
            var queue = new List<int>();

            if (clear[start] && (blocked == null || !blocked.Contains(start)))
            {
                reach.distances[start] = 0;
                queue.Add(start);
            }

            for (int at = 0; at < queue.Count; at++)
            {
                int curr = queue[at];
                if (edges[curr] == null) continue;

                foreach (int next in edges[curr])
                {
                    if (!reach.distances.ContainsKey(next) && (blocked == null || !blocked.Contains(next)))
                    {
                        reach.distances[next] = reach.distances[curr] + 1;
                        reach.parents[next] = curr;
                        queue.Add(next);
                    }
                }
            }

            return reach;
        }

        public List<int> Path(TacticsReach reach, int to)
        {
            var outPath = new List<int>();
            if (!reach.distances.ContainsKey(to)) return outPath;

            int curr = to;
            while (curr != reach.start)
            {
                outPath.Insert(0, curr);
                curr = reach.parents[curr];
            }
            outPath.Insert(0, reach.start);
            return outPath;
        }

        public void ReservePath(List<int> nodes)
        {
            int W = p.W;
            foreach (int node in nodes)
            {
                p.Reserve(node % W, node / W - 1, node % W + 1, node / W);
            }
        }
    }
}
