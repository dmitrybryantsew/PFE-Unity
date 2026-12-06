using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// One band, analysed: which tiles are clear, standable, climbable, wet.
    ///
    /// <para>The 2x2 <c>clear</c> test is the whole kinematic model: a cell is traversable only when
    /// the player's 2x1 body plus the tile above it are all non-solid, which is why a doorway carved
    /// one tile high is not a doorway. <c>stand</c> then asks for something under either half of the
    /// body, or a ladder in it.</para>
    /// </summary>
    public sealed class RR3DSliceAnalysis
    {
        public int W;
        public int H;
        public int N;
        public byte[] Kind;
        public byte[] Clear;
        public byte[] DryClear;
        public byte[] Stand;
        public byte[] Climb;
        public byte[] Water;
    }

    public sealed class RR3DAnalysis3D
    {
        public int W;
        public int H;
        public int D;
        public int N2;
        public int N3;
        public List<RR3DSliceAnalysis> Slices = new List<RR3DSliceAnalysis>();
        public List<int>[] ZAdj;
    }

    public sealed class RR3DSliceGate
    {
        public int Z;
        public int Stand;
        public int Ok;
        public List<int> Fails = new List<int>();
    }

    public sealed class RR3DGateResult
    {
        public RR3DAnalysis3D Res3;
        public int StartIdx;
        public byte[] Fwd;
        public byte[] Rev;
        public byte[] DryFwd;
        public byte[] DryRev;
        public List<int> Fails = new List<int>();
        public int StandCount;
        public int BothCount;
        public List<RR3DSliceGate> PerSlice = new List<RR3DSliceGate>();

        public bool Ok => Fails.Count == 0;
    }

    /// <summary>
    /// The 3D traversal gate: can the player reach every standable tile, and get back?
    ///
    /// <para><b>Why forward AND reverse.</b> A platformer's moves are not symmetric — you can drop
    /// down a ledge you cannot climb back up, and a one-way catwalk is one-way by construction. A
    /// flood fill in one direction would call a band connected that strands the player at its bottom.
    /// The gate therefore requires each standable tile to be in both floods, which is the same
    /// standard <c>RRTraversal</c> applies inside a single 2D room.</para>
    ///
    /// <para><b>Why a separate dry pass.</b> Water is traversable but it is not a *route*: a sewage
    /// trench the player must swim is not an acceptable bypass for a broken catwalk. The dry flood is
    /// what the sewer's "dry detour" claim is checked against.</para>
    /// </summary>
    public static class RR3DGate
    {
        private static int K(byte[] a, int i)
        {
            return i >= 0 && i < a.Length ? a[i] : 0;
        }

        public static RR3DSliceAnalysis AnalyzeSlice(RR3DGrid g)
        {
            int W = g.W, H = g.H, N = W * H;
            var a = new RR3DSliceAnalysis
            {
                W = W, H = H, N = N,
                Kind = new byte[N],
                Clear = new byte[N],
                DryClear = new byte[N],
                Stand = new byte[N],
                Climb = new byte[N],
                Water = new byte[N]
            };

            for (int y = 0; y < H; y++)
            {
                char[] row = g.Cells[y];
                for (int x = 0; x < W; x++) a.Kind[y * W + x] = (byte)RR3DTile.KindOf(row[x]);
            }

            for (int y = 1; y < H; y++)
            {
                for (int x = 0; x < W - 1; x++)
                {
                    int i = y * W + x;
                    if ((a.Kind[i] & 1) == 0 && (a.Kind[i + 1] & 1) == 0 &&
                        (a.Kind[i - W] & 1) == 0 && (a.Kind[i - W + 1] & 1) == 0)
                    {
                        a.Clear[i] = 1;
                        if ((a.Kind[i] & RR3DTile.KindWater) == 0 &&
                            (a.Kind[i + 1] & RR3DTile.KindWater) == 0 &&
                            (a.Kind[i - W] & RR3DTile.KindWater) == 0 &&
                            (a.Kind[i - W + 1] & RR3DTile.KindWater) == 0)
                        {
                            a.DryClear[i] = 1;
                        }
                    }
                }
            }

            for (int y = 1; y < H; y++)
            {
                for (int x = 0; x < W - 1; x++)
                {
                    int j = y * W + x;
                    if ((a.Kind[j] & RR3DTile.KindWater) != 0) a.Water[j] = 1;
                    if (a.Clear[j] == 0) continue;

                    if (K(a.Kind, j + 1) != 0 && (a.Kind[j + 1] & RR3DTile.KindLadder) != 0) a.Climb[j] = 1;

                    if (y < H - 1)
                    {
                        for (int xx = x; xx <= x + 1; xx++)
                        {
                            int below = K(a.Kind, (y + 1) * W + xx);
                            int here = K(a.Kind, y * W + xx);
                            if ((below & RR3DTile.KindSolid) != 0 ||
                                (below & RR3DTile.KindPlat) != 0 ||
                                ((below & RR3DTile.KindLadder) != 0 && (here & RR3DTile.KindLadder) == 0))
                            {
                                a.Stand[j] = 1;
                            }
                        }
                    }
                }
            }

            return a;
        }

        public static RR3DAnalysis3D Analyze3D(List<RR3DGrid> grids, List<RR3DPortal> portals)
        {
            int D = grids.Count;
            var res = new RR3DAnalysis3D { D = D, ZAdj = new List<int>[0] };
            for (int z = 0; z < D; z++) res.Slices.Add(AnalyzeSlice(grids[z]));

            res.W = res.Slices[0].W;
            res.H = res.Slices[0].H;
            res.N2 = res.W * res.H;
            res.N3 = res.N2 * D;
            res.ZAdj = new List<int>[res.N3];

            void LinkZ(int a, int b)
            {
                if (res.ZAdj[a] == null) res.ZAdj[a] = new List<int>();
                if (!res.ZAdj[a].Contains(b)) res.ZAdj[a].Add(b);
            }

            for (int i = 0; i < portals.Count; i++)
            {
                RR3DPortal p = portals[i];
                if (p.ZA < 0 || p.ZA >= D || p.ZB < 0 || p.ZB >= D) continue;
                int idx = p.Y * res.W + p.X;
                if (idx < 0 || idx >= res.N2) continue;
                if (res.Slices[p.ZA].Clear[idx] != 0 && res.Slices[p.ZB].Clear[idx] != 0)
                {
                    int iA = p.ZA * res.N2 + idx;
                    int iB = p.ZB * res.N2 + idx;
                    LinkZ(iA, iB);
                    LinkZ(iB, iA);
                }
            }

            return res;
        }

        private static void FwdNeighbours(RR3DAnalysis3D res, int idx, List<int> output)
        {
            int W = res.W, N2 = res.N2;
            int z = idx / N2;
            int i = idx - z * N2;
            RR3DSliceAnalysis s = res.Slices[z];
            int x = i % W, baseIdx = z * N2;
            output.Clear();

            for (int d = -1; d <= 1; d += 2)
            {
                int nx = x + d;
                if (nx < 0 || nx > W - 2) continue;
                int n = i + d;
                if (n >= 0 && n < N2 && s.Clear[n] != 0 &&
                    (s.Stand[i] != 0 || s.Stand[n] != 0 || s.Climb[i] != 0 || s.Climb[n] != 0))
                {
                    output.Add(baseIdx + n);
                }
            }

            int up = i - W;
            if (up >= 0 && s.Clear[up] != 0 && (s.Climb[i] != 0 || s.Climb[up] != 0)) output.Add(baseIdx + up);

            int dn = i + W;
            if (dn < N2 && s.Clear[dn] != 0 &&
                (K(s.Kind, dn) & RR3DTile.KindSolid) == 0 &&
                (K(s.Kind, dn + 1) & RR3DTile.KindSolid) == 0)
            {
                output.Add(baseIdx + dn);
            }

            List<int> zp = res.ZAdj[idx];
            if (zp != null)
            {
                for (int k = 0; k < zp.Count; k++) output.Add(zp[k]);
            }
        }

        private static void RevNeighbours(RR3DAnalysis3D res, int idx, List<int> output)
        {
            int W = res.W, N2 = res.N2;
            int z = idx / N2;
            int i = idx - z * N2;
            RR3DSliceAnalysis s = res.Slices[z];
            int x = i % W, baseIdx = z * N2;
            output.Clear();

            for (int d = -1; d <= 1; d += 2)
            {
                int nx = x + d;
                if (nx < 0 || nx > W - 2) continue;
                int n = i + d;
                if (n >= 0 && n < N2 && s.Clear[n] != 0 &&
                    (s.Stand[i] != 0 || s.Stand[n] != 0 || s.Climb[i] != 0 || s.Climb[n] != 0))
                {
                    output.Add(baseIdx + n);
                }
            }

            int below = i + W;
            if (below < N2 && s.Clear[i] != 0 && (s.Climb[below] != 0 || s.Climb[i] != 0)) output.Add(baseIdx + below);

            int above = i - W;
            if (above >= 0 && s.Clear[i] != 0 &&
                (K(s.Kind, i) & RR3DTile.KindSolid) == 0 &&
                (K(s.Kind, i + 1) & RR3DTile.KindSolid) == 0)
            {
                output.Add(baseIdx + above);
            }

            List<int> zp = res.ZAdj[idx];
            if (zp != null)
            {
                for (int k = 0; k < zp.Count; k++) output.Add(zp[k]);
            }
        }

        public static byte[] Flood3D(RR3DAnalysis3D res, int startIdx, bool reverse, bool dryOnly)
        {
            var seen = new byte[res.N3];
            if (startIdx < 0 || startIdx >= res.N3) return seen;

            var queue = new List<int> { startIdx };
            var buffer = new List<int>();
            int N2 = res.N2;
            seen[startIdx] = 1;

            for (int head = 0; head < queue.Count; head++)
            {
                int idx = queue[head];
                int z = idx / N2;
                int i = idx - z * N2;
                if (dryOnly && res.Slices[z].DryClear[i] == 0) continue;

                if (reverse) RevNeighbours(res, idx, buffer);
                else FwdNeighbours(res, idx, buffer);

                for (int k = 0; k < buffer.Count; k++)
                {
                    int nIdx = buffer[k];
                    if (seen[nIdx] != 0) continue;
                    if (dryOnly)
                    {
                        int nz = nIdx / N2;
                        int ni = nIdx - nz * N2;
                        if (res.Slices[nz].DryClear[ni] == 0) continue;
                    }
                    seen[nIdx] = 1;
                    queue.Add(nIdx);
                }
            }

            return seen;
        }

        public static RR3DGateResult Check3D(List<RR3DGrid> grids, List<RR3DPortal> portals, (int X, int Y, int Z)? spawn)
        {
            RR3DAnalysis3D res = Analyze3D(grids, portals);
            int W = res.W, H = res.H, D = res.D, N2 = res.N2;
            int startIdx = -1;

            if (spawn.HasValue)
            {
                int sz = spawn.Value.Z;
                int si = spawn.Value.Y * W + spawn.Value.X;
                if (sz >= 0 && sz < D && si >= 0 && si < N2)
                {
                    RR3DSliceAnalysis sl0 = res.Slices[sz];
                    if (sl0.Clear[si] != 0 && sl0.Stand[si] != 0) startIdx = sz * N2 + si;
                }
            }

            if (startIdx < 0)
            {
                for (int z = 0; z < D && startIdx < 0; z++)
                {
                    RR3DSliceAnalysis s = res.Slices[z];
                    for (int y = 1; y < H && startIdx < 0; y++)
                    {
                        for (int x = 0; x < W - 1; x++)
                        {
                            if (s.Clear[y * W + x] != 0 && s.Stand[y * W + x] != 0)
                            {
                                startIdx = z * N2 + y * W + x;
                                break;
                            }
                        }
                    }
                }
            }

            var result = new RR3DGateResult
            {
                Res3 = res,
                StartIdx = startIdx,
                Fwd = Flood3D(res, startIdx, false, false),
                Rev = Flood3D(res, startIdx, true, false),
                DryFwd = Flood3D(res, startIdx, false, true),
                DryRev = Flood3D(res, startIdx, true, true)
            };

            for (int z = 0; z < D; z++)
            {
                RR3DSliceAnalysis sz = res.Slices[z];
                var sliceGate = new RR3DSliceGate { Z = z };
                int baseIdx = z * N2;

                for (int i = 0; i < N2; i++)
                {
                    if (sz.Clear[i] == 0 || sz.Stand[i] == 0) continue;
                    result.StandCount++;
                    sliceGate.Stand++;
                    if (result.Fwd[baseIdx + i] != 0 && result.Rev[baseIdx + i] != 0)
                    {
                        result.BothCount++;
                        sliceGate.Ok++;
                    }
                    else
                    {
                        result.Fails.Add(baseIdx + i);
                        sliceGate.Fails.Add(i);
                    }
                }
                result.PerSlice.Add(sliceGate);
            }

            return result;
        }

        /// <summary>Fails that are not inside a secret room — the set repair is allowed to fix.</summary>
        public static List<int> NonSecretFails(RR3DGateResult gate, List<RR3DNode> nodes)
        {
            int W = gate.Res3.W, N2 = gate.Res3.N2;
            var secrets = new List<RR3DNode>();
            for (int i = 0; i < nodes.Count; i++) if (nodes[i].Secret) secrets.Add(nodes[i]);
            if (secrets.Count == 0) return gate.Fails;

            var kept = new List<int>();
            for (int f = 0; f < gate.Fails.Count; f++)
            {
                int idx = gate.Fails[f];
                int z = idx / N2;
                int i = idx - z * N2;
                int x = i % W;
                int y = i / W;
                bool inSecret = false;
                for (int k = 0; k < secrets.Count; k++)
                {
                    RR3DNode sc = secrets[k];
                    if (sc.Z == z && x >= sc.X0 && x <= sc.X1 && y >= sc.YTop && y <= sc.YBot) { inSecret = true; break; }
                }
                if (!inSecret) kept.Add(idx);
            }
            return kept;
        }
    }

    /// <summary>
    /// Min-cost repair of a decay scar that severed the only route.
    ///
    /// <para><b>Why repair rather than re-roll.</b> Re-rolling the whole compound to avoid one bad scar
    /// throws away every good decision the seed made. The four repair kinds are ordered by cost, so
    /// the cheapest edit that reconnects the first unreachable tile wins: a horizontal carve (2), a
    /// ladder (1), a cross-band hatch (3), and finally filling an isolated pocket (1).</para>
    /// </summary>
    public static class RR3DRepair
    {
        public sealed class RepairResult
        {
            public List<RR3DGrid> Slices;
            public RR3DGateResult Gate;
            public List<RR3DEnvelope> Repairs = new List<RR3DEnvelope>();
        }

        public static RepairResult Repair(RR3DCtx ctx, List<RR3DGrid> decayed)
        {
            int W = ctx.W, H = ctx.H, D = ctx.D;
            var slices = new List<RR3DGrid>(decayed.Count);
            for (int i = 0; i < decayed.Count; i++) slices.Add(decayed[i].Clone());
            var log = new List<RR3DEnvelope>();

            for (int iter = 0; iter < 35; iter++)
            {
                RR3DGateResult gate = RR3DGate.Check3D(slices, ctx.Portals, ctx.Spawn);
                List<int> fails = RR3DGate.NonSecretFails(gate, ctx.Nodes);
                if (fails.Count == 0)
                {
                    return new RepairResult { Slices = slices, Gate = gate, Repairs = log };
                }

                int N2 = gate.Res3.N2;
                int fIdx = fails[0];
                int fz = fIdx / N2;
                int fi = fIdx - fz * N2;
                int fx = fi % W;
                int fy = fi / W;
                RR3DGrid g = slices[fz];
                bool fixedNow = false;

                // 1. Horizontal carve to a reachable cell within 6 tiles.
                for (int dist = 1; dist <= 6 && !fixedNow; dist++)
                {
                    for (int dir = -1; dir <= 1 && !fixedNow; dir += 2)
                    {
                        int nx = fx + dir * dist;
                        if (nx < 1 || nx > W - 2) continue;
                        int nIdx = fz * N2 + fy * W + nx;
                        if (gate.Fwd[nIdx] != 0 && gate.Rev[nIdx] != 0)
                        {
                            int lo = Math.Min(fx, nx), hi = Math.Max(fx, nx);
                            char air = g.At(fx, fy) == RR3DTile.Void ? RR3DTile.Void : RR3DTile.Empty;
                            for (int cx = lo; cx <= hi; cx++)
                            {
                                if (g.IsSolid(cx, fy)) g.SetInner(cx, fy, air);
                                if (g.IsSolid(cx, fy - 1)) g.SetInner(cx, fy - 1, air);
                                if (!g.IsSolid(cx, fy + 1) && g.At(cx, fy + 1) != RR3DTile.Plat) g.SetInner(cx, fy + 1, RR3DTile.Plat);
                            }
                            log.Add(new RR3DEnvelope { Kind = "carve_run", Z = fz, X0 = fx, Y = fy, Note = "recovered " + fails.Count });
                            fixedNow = true;
                        }
                    }
                }

                // 2. Ladder up/down to a reachable row within 20 tiles.
                if (!fixedNow)
                {
                    int bestY = -1, bestDist = 999;
                    for (int ty = 2; ty <= H - 2; ty++)
                    {
                        if (ty == fy) continue;
                        int tIdx = fz * N2 + ty * W + fx;
                        if (gate.Fwd[tIdx] != 0 && gate.Rev[tIdx] != 0)
                        {
                            int dY = Math.Abs(ty - fy);
                            if (dY < bestDist) { bestDist = dY; bestY = ty; }
                        }
                    }
                    if (bestY >= 0 && bestDist <= 20)
                    {
                        int topY = Math.Min(fy, bestY), botY = Math.Max(fy, bestY);
                        int ladCol = RR3DRng.Clamp(fx + 1, 2, W - 2);
                        for (int pchk = 0; pchk < ctx.Portals.Count; pchk++)
                        {
                            RR3DPortal pp = ctx.Portals[pchk];
                            if ((pp.ZA == fz || pp.ZB == fz) && Math.Abs(pp.X - ladCol) <= 1 &&
                                pp.YFloor >= topY && pp.YFloor <= botY)
                            {
                                ladCol = RR3DRng.Clamp(pp.X + 2, 2, W - 2);
                            }
                        }
                        g.PlaceLadder(ladCol, topY, botY, g.At(fx, fy) == RR3DTile.Void ? RR3DTile.Void : RR3DTile.Empty);
                        log.Add(new RR3DEnvelope { Kind = "ladder", Z = fz, X0 = ladCol, Y = topY, Note = "recovered " + fails.Count });
                        fixedNow = true;
                    }
                }

                // 3. Cross-band hatch where the same tile is reachable and dry next door.
                if (!fixedNow && D >= 2)
                {
                    for (int dz = -1; dz <= 1 && !fixedNow; dz += 2)
                    {
                        int tz = fz + dz;
                        if (tz < 0 || tz >= D) continue;
                        int zIdx = tz * N2 + fy * W + fx;
                        if (gate.Fwd[zIdx] != 0 && gate.Rev[zIdx] != 0 &&
                            gate.Res3.Slices[tz].Stand[fy * W + fx] != 0 &&
                            gate.Res3.Slices[tz].DryClear[fy * W + fx] != 0)
                        {
                            RR3DPortal pNew = ctx.AddPortal(fx, fy + 1, fz, tz, "indoor3", null, null, "Repair Hatch");
                            if (pNew != null)
                            {
                                RR3DCarve.EnsurePortalLanding(slices, ctx, pNew);
                                log.Add(new RR3DEnvelope { Kind = "z_portal", Z = fz, X0 = fx, Y = fy, Note = "recovered " + fails.Count });
                                fixedNow = true;
                            }
                        }
                    }
                }

                // 4. An isolated pocket with no route at all: fill it so it stops being a promise.
                if (!fixedNow)
                {
                    g.SetInner(fx, fy, RR3DTile.Wall);
                    log.Add(new RR3DEnvelope { Kind = "fill_pocket", Z = fz, X0 = fx, Y = fy, Note = "recovered " + fails.Count });
                }

                for (int prp = 0; prp < ctx.Portals.Count; prp++) RR3DCarve.EnsurePortalLanding(slices, ctx, ctx.Portals[prp]);
            }

            return new RepairResult
            {
                Slices = slices,
                Gate = RR3DGate.Check3D(slices, ctx.Portals, ctx.Spawn),
                Repairs = log
            };
        }
    }
}
