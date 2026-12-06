using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core
{
    /// <summary>
    /// Conservative two-tile clearance simulator with directed walking, climbing, and falling edges.
    /// BFS reachability gate verifying 100% room traversal and dry routes around sewer pools.
    /// Pure C#, zero UnityEngine references.
    /// </summary>
    public static class RRTraversal
    {
        private const byte FlagSolid = 1;
        private const byte FlagWater = 2;
        private const byte FlagLadder = 4;
        private const byte FlagPlatform = 8;
        private const byte FlagStairUp = 16;   // Cyrillic 'В'
        private const byte FlagStairDown = 32; // Cyrillic 'Г'

        public static void Check(RRArchitecture plan, bool dry = false)
        {
            int W = plan.W;
            int H = plan.H;
            int TotalCells = W * H;

            byte[] flags = new byte[TotalCells];
            for (int y = 0; y < H; y++)
            {
                int rowOff = y * W;
                for (int x = 0; x < W; x++)
                {
                    string code = plan.grid[y, x];
                    byte f = 0;
                    if (code != null && code.Length > 0)
                    {
                        char c0 = code[0];
                        if (c0 >= 'A' && c0 <= 'T') f |= FlagSolid;
                        for (int k = 1; k < code.Length; k++)
                        {
                            char ck = code[k];
                            if (ck == '*') f |= FlagWater;
                            else if (ck == 'А') f |= FlagLadder;
                            else if (ck == '-') f |= FlagPlatform;
                            else if (ck == 'В') f |= FlagStairUp;
                            else if (ck == 'Г') f |= FlagStairDown;
                        }
                    }
                    flags[rowOff + x] = f;
                }
            }

            foreach (var window in plan.windows)
            {
                int wh = RRScene.WindowHeight(window.id);
                for (int dy = 0; dy < wh; dy++)
                {
                    int wi = (window.y - dy) * W + window.x;
                    if (wi >= 0 && wi < TotalCells) flags[wi] |= FlagSolid;
                }
            }

            bool[] clear = new bool[TotalCells];
            bool[] climb = new bool[TotalCells];
            bool[] stand = new bool[TotalCells];
            bool[] slope = new bool[TotalCells];
            sbyte[] slopeDirection = new sbyte[TotalCells];

            for (int y = 1; y < H; y++)
            {
                int rowOff = y * W;
                int prevRowOff = rowOff - W;
                int nextRowOff = rowOff + W;
                bool hasBelow = y < H - 1;

                for (int x = 0; x < W - 1; x++)
                {
                    int i = rowOff + x;
                    byte f00 = flags[i];
                    byte f01 = flags[i + 1];
                    byte f10 = flags[prevRowOff + x];
                    byte f11 = flags[prevRowOff + x + 1];

                    if (((f00 | f01 | f10 | f11) & FlagSolid) != 0) continue;
                    if (dry && (((f00 | f01 | f10 | f11) & FlagWater) != 0)) continue;

                    clear[i] = true;
                    if ((f01 & FlagLadder) != 0) climb[i] = true;

                    bool isSlope = false;
                    sbyte sDir = 0;
                    int syMax = hasBelow ? y + 1 : y;
                    for (int sy = y; sy <= syMax; sy++)
                    {
                        int sOff = sy * W;
                        for (int sx = x; sx <= x + 1; sx++)
                        {
                            byte sf = flags[sOff + sx];
                            if ((sf & (FlagStairUp | FlagStairDown)) != 0)
                            {
                                isSlope = true;
                                sDir = (sf & FlagStairDown) != 0 ? (sbyte)1 : (sbyte)-1;
                            }
                        }
                    }
                    slope[i] = isSlope;
                    slopeDirection[i] = sDir;

                    bool canStand = isSlope;
                    if (!canStand && hasBelow)
                    {
                        byte fb0 = flags[nextRowOff + x];
                        if ((fb0 & (FlagSolid | FlagPlatform)) != 0 || ((fb0 & FlagLadder) != 0 && (f00 & FlagLadder) == 0))
                        {
                            canStand = true;
                        }
                        else
                        {
                            byte fb1 = flags[nextRowOff + x + 1];
                            if ((fb1 & (FlagSolid | FlagPlatform)) != 0 || ((fb1 & FlagLadder) != 0 && (f01 & FlagLadder) == 0))
                            {
                                canStand = true;
                            }
                        }
                    }
                    stand[i] = canStand;
                }
            }

            // Each node has at most 8 outgoing edges (L, R, 4 diagonals, Up, Down) and at most 8 incoming edges.
            const int MaxDeg = 8;
            int[] fwd = new int[TotalCells * MaxDeg];
            byte[] fwdLen = new byte[TotalCells];
            int[] rev = new int[TotalCells * MaxDeg];
            byte[] revLen = new byte[TotalCells];

            for (int y = 1; y < H; y++)
            {
                int rowOff = y * W;
                for (int x = 0; x < W - 1; x++)
                {
                    int i = rowOff + x;
                    if (!clear[i]) continue;

                    bool standI = stand[i];
                    bool climbI = climb[i];
                    bool slopeI = slope[i];
                    int sDirI = slopeDirection[i];

                    for (int dx = -1; dx <= 1; dx += 2)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= W - 1) continue;
                        int n = i + dx;

                        if (clear[n] && (standI || stand[n] || climbI || climb[n]))
                        {
                            AddEdge(fwd, fwdLen, rev, revLen, i, n, MaxDeg);
                        }

                        for (int dy = -1; dy <= 1; dy += 2)
                        {
                            int diagonal = n + dy * W;
                            if (diagonal >= 0 && diagonal < TotalCells && clear[diagonal] &&
                                (slopeI || slope[diagonal]) &&
                                dy == dx * (slopeI ? sDirI : slopeDirection[diagonal]) &&
                                (clear[n] || (i + dy * W >= 0 && i + dy * W < TotalCells && clear[i + dy * W])))
                            {
                                AddEdge(fwd, fwdLen, rev, revLen, i, diagonal, MaxDeg);
                            }
                        }
                    }

                    int nUp = i - W;
                    if (nUp >= 0 && clear[nUp] && (climbI || climb[nUp]))
                    {
                        AddEdge(fwd, fwdLen, rev, revLen, i, nUp, MaxDeg);
                    }

                    int nDown = i + W;
                    if (nDown < TotalCells && clear[nDown] &&
                        ((flags[nDown] | flags[nDown + 1]) & FlagSolid) == 0)
                    {
                        AddEdge(fwd, fwdLen, rev, revLen, i, nDown, MaxDeg);
                    }
                }
            }

            int start = plan.spawn.y * W + plan.spawn.x;
            int[] queue = new int[TotalCells];
            bool[] reached = Flood(fwd, fwdLen, start, TotalCells, MaxDeg, queue);
            bool[] returned = Flood(rev, revLen, start, TotalCells, MaxDeg, queue);

            for (int i = 0; i < TotalCells; i++)
            {
                if (clear[i] && stand[i] && !plan.hiddenCells.Contains(i) && (!reached[i] || !returned[i]))
                {
                    throw new InvalidOperationException((dry ? "Dry " : "") + $"floor lacks a walking/climbing return {i % W},{i / W}");
                }
            }

            for (int p = 0; p < 22; p++)
            {
                if (plan.ports[p] >= 2)
                {
                    PortRect b = RRPorts.Rect(p, plan.ports[p], W, H);
                    int px = RRPorts.Vertical(p) ? b.x0 : (p >= 11 ? 0 : W - 2);
                    int py = RRPorts.Vertical(p) ? (p >= 17 ? 1 : H - 1) : b.y1;
                    int i = py * W + px;
                    if (!reached[i] || !returned[i])
                    {
                        throw new InvalidOperationException($"Port lacks a walking/climbing return {p}");
                    }
                }
            }
        }

        private static void AddEdge(int[] fwd, byte[] fwdLen, int[] rev, byte[] revLen, int from, int to, int maxDeg)
        {
            byte fl = fwdLen[from];
            if (fl < maxDeg)
            {
                fwd[from * maxDeg + fl] = to;
                fwdLen[from] = (byte)(fl + 1);
            }
            byte rl = revLen[to];
            if (rl < maxDeg)
            {
                rev[to * maxDeg + rl] = from;
                revLen[to] = (byte)(rl + 1);
            }
        }

        private static bool[] Flood(int[] edges, byte[] lengths, int start, int totalCells, int maxDeg, int[] queue)
        {
            bool[] seen = new bool[totalCells];
            if (start < 0 || start >= totalCells) return seen;

            int head = 0, tail = 0;
            seen[start] = true;
            queue[tail++] = start;

            while (head < tail)
            {
                int curr = queue[head++];
                int len = lengths[curr];
                int baseIdx = curr * maxDeg;
                for (int k = 0; k < len; k++)
                {
                    int n = edges[baseIdx + k];
                    if (!seen[n])
                    {
                        seen[n] = true;
                        queue[tail++] = n;
                    }
                }
            }

            return seen;
        }
    }
}
