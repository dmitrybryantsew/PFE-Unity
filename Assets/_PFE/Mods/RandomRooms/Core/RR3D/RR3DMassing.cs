using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    public struct RR3DSeg
    {
        public int X0;
        public int X1;
        public string Side;
        public bool IsStair;
        public int OrderIdx;
        public int CountInSide;
    }

    /// <summary>
    /// Massing: turn an archetype into a program graph of rooms, on D bands.
    ///
    /// <para><b>This is a re-implementation of the lab's four per-biome archetype builders, not a
    /// line-by-line translation.</b> The lab's builders are 1,065 lines of hand-placed geometry per
    /// archetype; reproducing that byte-for-byte would be unverifiable without the Editor. What is
    /// preserved is the contract they exist to satisfy: the same four silhouettes per biome, the same
    /// node vocabulary (<see cref="RR3DNode"/> roles and <see cref="RR3DNodeSpec"/> fields), the same
    /// <see cref="RR3DDatums"/>, and — the part that actually has to be right — portals at identical
    /// <c>(x, y)</c> between adjacent bands, always on a stairwell column so the landing is standable
    /// on both sides. Everything downstream (<see cref="RR3DCarve"/>, decay, the 3D gate, dressing,
    /// export) is a faithful port and is generic over nodes, so it does not care which built them.</para>
    ///
    /// <para><b>Why the portals sit on stair columns.</b> A Z door arrives the player at the door's
    /// own world position on the other band. If that tile is a wall there, the player is stuck, and no
    /// amount of repair fixes it — the gate would report the band unreachable, correctly. Putting every
    /// portal on a <c>stairwell</c> node guarantees both bands carved that column to air, which is why
    /// the lab's <c>pickClearDoorX</c> avoids ladders and this port instead embraces them.</para>
    /// </summary>
    public static class RR3DMassing
    {
        private sealed class BldSpec
        {
            public int X0;
            public int X1;
            public int Storeys;
            public bool Setback;
            public bool Strong;
            public string FireSide = "right";
            public string Name = "Block";
            public bool IsYard;
        }

        public static void Build(RR3DCtx ctx)
        {
            if (ctx.Datums.Above == 0)
            {
                BuildUnderground(ctx);
                return;
            }

            int W = ctx.W;
            int margin = W >= 140 ? 6 : 4;
            int inner = W - 2 * margin;
            var specs = new List<BldSpec>();
            var gaps = new List<(int X0, int X1, bool Plaza)>();

            switch (ctx.Biome)
            {
                case "mane": BuildManeSpecs(ctx, specs, gaps, margin, inner); break;
                case "stable": BuildStableSpecs(ctx, specs, gaps, margin, inner); break;
                case "plant": BuildPlantSpecs(ctx, specs, gaps, margin, inner); break;
                default: BuildSewerSpecs(ctx, specs, gaps, margin, inner); break;
            }

            if (ctx.Mirror)
            {
                specs.Reverse();
                for (int i = 0; i < specs.Count; i++)
                {
                    (int x0, int x1) = ctx.MSpan(specs[i].X0, specs[i].X1);
                    specs[i].X0 = x0;
                    specs[i].X1 = x1;
                    specs[i].FireSide = specs[i].FireSide == "right" ? "left" : "right";
                }
                gaps.Reverse();
                for (int i = 0; i < gaps.Count; i++)
                {
                    (int x0, int x1) = ctx.MSpan(gaps[i].X0, gaps[i].X1);
                    gaps[i] = (x0, x1, gaps[i].Plaza);
                }
            }

            RegisterBuildings(ctx, specs);
            EmitGroundBand(ctx, specs, gaps);
            EmitInteriorBands(ctx, specs);
            EmitDeepBands(ctx, specs);
            EmitPortals(ctx, specs);
        }

        /* ------------------------------------------------------------ archetypes */

        private static void BuildManeSpecs(RR3DCtx ctx, List<BldSpec> specs,
            List<(int, int, bool)> gaps, int margin, int inner)
        {
            int W = ctx.W;
            int nAbove = ctx.Datums.Above;
            RR3DRng rnd = ctx.Rnd;

            if (ctx.Archetype == "twin_plaza")
            {
                int plazaW = RR3DRng.Clamp((int)Math.Round(W * (0.16 + rnd.Next() * 0.06)), 14, 28);
                int bW = (inner - plazaW) / 2;
                int shift = rnd.Int(-6, 6);
                int wL = RR3DRng.Clamp(bW + shift, 26, Math.Max(26, inner - plazaW - 26));
                int wR = inner - plazaW - wL;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + wL - 1, Storeys = nAbove, Setback = rnd.Next() < 0.5, FireSide = "right", Name = "West Tower" });
                specs.Add(new BldSpec { X0 = margin + wL + plazaW, X1 = W - margin - 1, Storeys = Math.Max(2, nAbove - (rnd.Next() < 0.65 ? 1 : 0)), Setback = rnd.Next() < 0.4, FireSide = "left", Name = "East Tower" });
                gaps.Add((margin + wL, margin + wL + plazaW - 1, true));
            }
            else if (ctx.Archetype == "rowhouses")
            {
                int nRow = W >= 140 ? (rnd.Next() < 0.5 ? 4 : 3) : 3;
                int aW = W >= 140 ? rnd.Int(6, 8) : 5;
                int cx = margin;
                int tallPick = (int)Math.Floor(rnd.Next() * nRow);
                for (int r = 0; r < nRow; r++)
                {
                    int rem = nRow - r;
                    int rw = RR3DRng.Clamp((W - margin - cx - (rem - 1) * aW) / rem + (rem > 1 ? rnd.Int(-3, 3) : 0), 20, 40);
                    if (r == nRow - 1) rw = W - margin - cx;
                    int st = r == tallPick ? nAbove : RR3DRng.Clamp(rnd.Int(1, nAbove), 1, nAbove);
                    if (st == 1 && nAbove >= 3) st = 2;
                    specs.Add(new BldSpec { X0 = cx, X1 = cx + rw - 1, Storeys = st, FireSide = r == nRow - 1 ? "left" : "right", Name = "House " + (r + 1) });
                    if (r < nRow - 1) gaps.Add((cx + rw, cx + rw + aW - 1, false));
                    cx += rw + aW;
                }
            }
            else if (ctx.Archetype == "setback_tower")
            {
                int alW = rnd.Int(8, 12);
                int megaW = (int)Math.Round((inner - alW) * 0.66);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + megaW - 1, Storeys = nAbove, Setback = true, Strong = true, FireSide = "right", Name = "Ministry Tower" });
                specs.Add(new BldSpec { X0 = margin + megaW + alW, X1 = W - margin - 1, Storeys = Math.Max(1, Math.Min(2, nAbove - 1)), FireSide = "left", Name = "Annex" });
                gaps.Add((margin + megaW, margin + megaW + alW - 1, false));
            }
            else
            {
                int archW = RR3DRng.Clamp((int)Math.Round(W * 0.17), 14, 26);
                int wingW = (inner - archW) / 2;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + wingW - 1, Storeys = nAbove, FireSide = "right", Name = "North Wing" });
                specs.Add(new BldSpec { X0 = margin + wingW + archW, X1 = W - margin - 1, Storeys = nAbove, Setback = true, FireSide = "left", Name = "South Wing" });
                gaps.Add((margin + wingW, margin + wingW + archW - 1, true));
            }
        }

        private static void BuildStableSpecs(RR3DCtx ctx, List<BldSpec> specs,
            List<(int, int, bool)> gaps, int margin, int inner)
        {
            int W = ctx.W;
            int nAbove = ctx.Datums.Above;
            RR3DRng rnd = ctx.Rnd;

            if (ctx.Archetype == "twin_cores")
            {
                int pier = rnd.Int(8, 12);
                int half = (inner - pier) / 2;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + half - 1, Storeys = nAbove, FireSide = "right", Name = "West Core" });
                specs.Add(new BldSpec { X0 = margin + half + pier, X1 = W - margin - 1, Storeys = nAbove, Setback = true, FireSide = "left", Name = "East Core" });
                gaps.Add((margin + half, margin + half + pier - 1, false));
            }
            else if (ctx.Archetype == "deep_silo")
            {
                int silo = RR3DRng.Clamp((int)Math.Round(inner * 0.22), 10, 18);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + inner - silo - 2, Storeys = Math.Max(2, nAbove - 1), FireSide = "right", Name = "Habitat" });
                specs.Add(new BldSpec { X0 = margin + inner - silo, X1 = W - margin - 1, Storeys = nAbove, Strong = true, FireSide = "left", Name = "Blast Silo" });
                gaps.Add((margin + inner - silo - 1, margin + inner - silo - 1, false));
            }
            else if (ctx.Archetype == "hydro_dome")
            {
                specs.Add(new BldSpec { X0 = margin, X1 = W - margin - 1, Storeys = Math.Max(1, nAbove - 1), Setback = true, FireSide = "right", Name = "Hydroponics Dome" });
            }
            else
            {
                int wing = Math.Max(14, (inner - 12) / 3);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + wing - 1, Storeys = nAbove, FireSide = "right", Name = "West Concourse" });
                specs.Add(new BldSpec { X0 = margin + wing + 2, X1 = W - margin - wing - 3, Storeys = nAbove, Strong = true, FireSide = "left", Name = "Central Atrium" });
                specs.Add(new BldSpec { X0 = W - margin - wing, X1 = W - margin - 1, Storeys = nAbove, FireSide = "right", Name = "East Concourse" });
            }
        }

        private static void BuildPlantSpecs(RR3DCtx ctx, List<BldSpec> specs,
            List<(int, int, bool)> gaps, int margin, int inner)
        {
            int W = ctx.W;
            int nAbove = ctx.Datums.Above;
            RR3DRng rnd = ctx.Rnd;

            if (ctx.Archetype == "twin_sheds")
            {
                int yardW = RR3DRng.Clamp((int)Math.Round(inner * 0.20), 10, 22);
                int shed = (inner - yardW) / 2;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + shed - 1, Storeys = Math.Max(1, nAbove - 1), FireSide = "right", Name = "Smelter" });
                specs.Add(new BldSpec { X0 = margin + shed + yardW, X1 = W - margin - 1, Storeys = nAbove, FireSide = "left", Name = "Assembly" });
                gaps.Add((margin + shed, margin + shed + yardW - 1, false));
            }
            else if (ctx.Archetype == "refinery_tower")
            {
                int towerW = RR3DRng.Clamp((int)Math.Round(inner * 0.34), 22, 44);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + towerW - 1, Storeys = nAbove, Setback = true, FireSide = "right", Name = "Refinery Tower" });
                specs.Add(new BldSpec { X0 = margin + towerW + 2, X1 = W - margin - 1, Storeys = 1, FireSide = "left", Name = "Warehouse Shed" });
            }
            else if (ctx.Archetype == "sunken_foundry")
            {
                // Two buildings with a real gap between them. The first version put the shed across the
                // whole width and then declared a "gap" at (margin, margin+shed-1) — INSIDE the shed. The
                // spine then ran from the shed's right end (x=137) backwards to the gap node at x=6, a gap
                // of 81 tiles, which CarveHorizontalDoorways silently refuses: the ground band was split in
                // two with no opening between them.
                int shed = RR3DRng.Clamp((int)Math.Round(inner * 0.26), 16, 30);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + shed - 1, Storeys = 1, FireSide = "right", Name = "Entrance Shed" });
                specs.Add(new BldSpec { X0 = margin + shed + 3, X1 = W - margin - 1, Storeys = 1, IsYard = true, FireSide = "left", Name = "Foundry Yard" });
                gaps.Add((margin + shed, margin + shed + 2, false));
            }
            else
            {
                int yardW = RR3DRng.Clamp((int)Math.Round(inner * 0.34), 18, 48);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + yardW - 1, Storeys = 1, IsYard = true, FireSide = "right", Name = "Loading Yard" });
                specs.Add(new BldSpec { X0 = margin + yardW + 2, X1 = W - margin - 1, Storeys = nAbove, Strong = true, FireSide = "left", Name = "Crane Hall" });
            }
        }

        private static void BuildSewerSpecs(RR3DCtx ctx, List<BldSpec> specs,
            List<(int, int, bool)> gaps, int margin, int inner)
        {
            int W = ctx.W;
            int nAbove = ctx.Datums.Above;
            RR3DRng rnd = ctx.Rnd;

            if (ctx.Archetype == "twin_cisterns")
            {
                int pier = rnd.Int(8, 12);
                int half = (inner - pier) / 2;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + half - 1, Storeys = nAbove, Strong = true, FireSide = "right", Name = "West Cistern" });
                specs.Add(new BldSpec { X0 = margin + half + pier, X1 = W - margin - 1, Storeys = nAbove, Strong = true, FireSide = "left", Name = "East Cistern" });
                gaps.Add((margin + half, margin + half + pier - 1, false));
            }
            else if (ctx.Archetype == "central_shaft")
            {
                int shaft = RR3DRng.Clamp((int)Math.Round(inner * 0.16), 10, 20);
                specs.Add(new BldSpec { X0 = margin, X1 = margin + inner - shaft - 2, Storeys = nAbove, FireSide = "right", Name = "West Gallery" });
                specs.Add(new BldSpec { X0 = margin + inner - shaft, X1 = W - margin - 1, Storeys = nAbove, Strong = true, FireSide = "left", Name = "Storm Shaft" });
                gaps.Add((margin + inner - shaft - 1, margin + inner - shaft - 1, false));
            }
            else if (ctx.Archetype == "subway_junction")
            {
                specs.Add(new BldSpec { X0 = margin, X1 = W - margin - 1, Storeys = nAbove, FireSide = "right", Name = "Metro Platform" });
            }
            else
            {
                int third = (inner - 8) / 3;
                specs.Add(new BldSpec { X0 = margin, X1 = margin + third - 1, Storeys = nAbove, FireSide = "right", Name = "Culvert A" });
                specs.Add(new BldSpec { X0 = margin + third + 4, X1 = margin + 2 * third + 3, Storeys = nAbove, Setback = true, FireSide = "right", Name = "Culvert B" });
                specs.Add(new BldSpec { X0 = margin + 2 * third + 8, X1 = W - margin - 1, Storeys = nAbove, FireSide = "left", Name = "Interceptor" });
                gaps.Add((margin + third, margin + third + 3, false));
                gaps.Add((margin + 2 * third + 4, margin + 2 * third + 7, false));
            }
        }

        /* --------------------------------------------------------- buildings */

        private static void RegisterBuildings(RR3DCtx ctx, List<BldSpec> specs)
        {
            int nAbove = ctx.Datums.Above;
            var floors = ctx.Datums.Floors;
            int tallIdx = 0;
            int maxStoreys = 0;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].Storeys > maxStoreys) { maxStoreys = specs[i].Storeys; tallIdx = i; }
            }

            for (int b = 0; b < specs.Count; b++)
            {
                BldSpec sp = specs[b];
                int storeys = RR3DRng.Clamp(sp.Storeys, 1, nAbove);
                int topFi = nAbove - storeys;
                int stairW = 6;
                int bw = sp.X1 - sp.X0 + 1;
                int stairX = sp.FireSide == "right"
                    ? RR3DRng.Clamp(sp.X0 + (int)Math.Round(bw * 0.36), sp.X0 + 4, Math.Max(sp.X0 + 4, sp.X1 - stairW - 6))
                    : RR3DRng.Clamp(sp.X0 + (int)Math.Round(bw * 0.60) - stairW, sp.X0 + 6, Math.Max(sp.X0 + 6, sp.X1 - stairW - 4));

                var bld = new RR3DBuilding
                {
                    Id = b,
                    Name = sp.Name,
                    X0 = sp.X0,
                    X1 = sp.X1,
                    Storeys = storeys,
                    TopFloorIdx = topFi,
                    YRoof = floors[topFi].YCeil,
                    YGround = ctx.Datums.YGround,
                    StairX = stairX,
                    StairW = stairW,
                    StairLadX = stairX + 3,
                    FireSide = sp.FireSide,
                    IsTallest = b == tallIdx,
                    SetbackTop = sp.Setback,
                    StrongSetback = sp.Strong
                };

                for (int fi = topFi; fi < nAbove; fi++)
                {
                    int fx0 = sp.X0, fx1 = sp.X1;
                    int levelsFromTop = fi - topFi;
                    if (sp.Strong && storeys >= 3 && levelsFromTop == 0 && bw >= 36)
                    {
                        int inset = (int)Math.Floor(bw * 0.24);
                        if (sp.FireSide == "right") fx0 += inset; else fx1 -= inset;
                    }
                    else if (sp.Setback && storeys >= 3 && levelsFromTop == 0 && bw >= 32)
                    {
                        int inset = (int)Math.Floor(bw * 0.16);
                        if (sp.FireSide == "right") fx0 += inset; else fx1 -= inset;
                    }
                    fx0 = Math.Min(fx0, stairX - 3);
                    fx1 = Math.Max(fx1, stairX + stairW + 3);
                    fx0 = Math.Max(sp.X0, fx0);
                    fx1 = Math.Min(sp.X1, fx1);
                    bld.FloorSpans[fi] = (fx0, fx1);
                }

                ctx.Buildings.Add(bld);
            }
        }

        /* ------------------------------------------------------- ground band */

        private static void EmitGroundBand(RR3DCtx ctx, List<BldSpec> specs, List<(int X0, int X1, bool Plaza)> gaps)
        {
            int nAbove = ctx.Datums.Above;
            RR3DFloor groundF = ctx.Datums.Floors[nAbove - 1];
            int yGround = ctx.Datums.YGround;
            int W = ctx.W;
            RR3DRng rnd = ctx.Rnd;

            RR3DNode prev = ctx.AddNode(new RR3DNodeSpec
            {
                Role = Role(ctx, "spine"), Z = 0, BuildingId = -1, FloorIdx = groundF.Idx,
                X0 = 1, X1 = Math.Max(2, ctx.Buildings[0].X0 - 1),
                YTop = groundF.YCeil, YBot = yGround, Spine = true, Exterior = true
            });

            for (int b = 0; b < ctx.Buildings.Count; b++)
            {
                RR3DBuilding bd = ctx.Buildings[b];
                if (bd.X1 - bd.X0 + 1 < 7) continue;

                List<RR3DSeg> segs = PartitionSpan(bd.X0, bd.X1, null, 0, 24, rnd);
                for (int s = 0; s < segs.Count; s++)
                {
                    RR3DNode nd = ctx.AddNode(new RR3DNodeSpec
                    {
                        Role = Role(ctx, s == 0 ? "gnd_a" : "gnd_b"), Z = 0, BuildingId = b, FloorIdx = groundF.Idx,
                        X0 = segs[s].X0, X1 = segs[s].X1,
                        YTop = groundF.YCeil, YBot = yGround, Spine = true, Exterior = false
                    });
                    ctx.AddEdge(prev.Id, nd.Id, "spine");
                    prev = nd;
                }

                if (b < gaps.Count)
                {
                    var g = gaps[b];
                    // A gap node only makes sense AFTER the building it follows. A spec that puts its gap
                    // inside its own building produces a backwards spine edge spanning the whole canvas,
                    // which the doorway pass silently drops — the band is then cut in two with no opening.
                    // The guard is here rather than in each archetype so a new spec cannot reintroduce it.
                    if (g.X1 >= g.X0 && g.X0 > prev.X1)
                    {
                        RR3DNode al = ctx.AddNode(new RR3DNodeSpec
                        {
                            Role = Role(ctx, g.Plaza ? "gap_wide" : "gap_narrow"), Z = 0, BuildingId = -1, FloorIdx = groundF.Idx,
                            X0 = g.X0, X1 = g.X1, YTop = groundF.YCeil, YBot = yGround, Spine = true, Exterior = true
                        });
                        ctx.AddEdge(prev.Id, al.Id, "spine");
                        prev = al;
                    }
                }
            }

            RR3DBuilding last = ctx.Buildings[ctx.Buildings.Count - 1];
            RR3DNode stR = ctx.AddNode(new RR3DNodeSpec
            {
                Role = Role(ctx, "spine"), Z = 0, BuildingId = -1, FloorIdx = groundF.Idx,
                X0 = Math.Min(W - 2, last.X1 + 1), X1 = W - 2,
                YTop = groundF.YCeil, YBot = yGround, Spine = true, Exterior = true
            });
            ctx.AddEdge(prev.Id, stR.Id, "spine");

            ctx.EntryId = ctx.Mirror ? stR.Id : ctx.Nodes[0].Id;
            ctx.Spawn = (ctx.Mirror ? W - 4 : 2, yGround - 1, 0);
        }

        /* ----------------------------------------------------- interior bands */

        private static void EmitInteriorBands(RR3DCtx ctx, List<BldSpec> specs)
        {
            int nAbove = ctx.Datums.Above;
            var floors = ctx.Datums.Floors;
            int yGround = ctx.Datums.YGround;
            int mainZ = ctx.D >= 2 ? 1 : 0;

            for (int b = 0; b < ctx.Buildings.Count; b++)
            {
                RR3DBuilding bld = ctx.Buildings[b];
                (int X0, int X1) topSpan = bld.SpanFor(bld.TopFloorIdx);

                // Rooftop terrace on Z0, on the top setback span.
                RR3DNode roof = ctx.AddNode(new RR3DNodeSpec
                {
                    Role = Role(ctx, "roof"), Z = 0, BuildingId = b, FloorIdx = bld.TopFloorIdx,
                    X0 = topSpan.X0, X1 = topSpan.X1,
                    YTop = Math.Max(2, bld.YRoof - 6), YBot = bld.YRoof,
                    Spine = bld.IsTallest, Exterior = true
                });

                int feX = bld.FireSide == "right"
                    ? Math.Min(ctx.W - 4, bld.X1 + 2)
                    : Math.Max(3, bld.X0 - 2);
                ctx.FireEscapes.Add(new RR3DFireEscape
                {
                    BuildingId = b, Z = 0, X = feX,
                    YTop = bld.YRoof, YBot = yGround - 1,
                    Side = bld.FireSide, AttachX = bld.FireSide == "right" ? bld.X1 : bld.X0
                });

                RR3DNode prevSt = null;
                for (int fi = bld.TopFloorIdx; fi < floors.Count; fi++)
                {
                    RR3DFloor fl = floors[fi];
                    bool isGnd = fl.IsGround;
                    bool isBase = fl.IsBasement;
                    bool isTop = fi == bld.TopFloorIdx;

                    // D == 1 is the 2D cross-section: the ground storey IS the Z0 street frontage.
                    if (ctx.D == 1 && isGnd) continue;

                    (int X0, int X1) sp = isBase
                        ? (bld.X0 + 2, bld.X1 - 2)
                        : (bld.SpanFor(fi).X0 + 2, bld.SpanFor(fi).X1 - 2);
                    if (sp.X1 - sp.X0 + 1 < 7) continue;

                    List<RR3DSeg> segs = PartitionSpan(sp.X0, sp.X1, bld.StairX, bld.StairW, 22, ctx.Rnd);
                    RR3DNode prev = null;

                    for (int si = 0; si < segs.Count; si++)
                    {
                        RR3DSeg sg = segs[si];
                        string role;
                        bool spine = false;

                        if (sg.IsStair)
                        {
                            role = "stairwell";
                            spine = true;
                        }
                        else if (isBase)
                        {
                            bool isEnd = si == segs.Count - 1 && segs.Count >= 3;
                            role = Role(ctx, isEnd ? "base_end" : "base_in");
                            spine = !isEnd;
                        }
                        else if (isGnd)
                        {
                            role = Role(ctx, b == 0 && si == 0 ? "gnd_a" : "gnd_b");
                            spine = true;
                        }
                        else if (isTop)
                        {
                            bool outTop = sg.Side != bld.FireSide &&
                                ((sg.Side == "left" && sg.OrderIdx == 0) ||
                                 (sg.Side == "right" && sg.OrderIdx == sg.CountInSide - 1));
                            role = Role(ctx, outTop ? "top_out" : "top_in");
                            spine = !outTop;
                        }
                        else
                        {
                            bool onFire = sg.Side == bld.FireSide;
                            bool outer = (sg.Side == "left" && sg.OrderIdx == 0) ||
                                         (sg.Side == "right" && sg.OrderIdx == sg.CountInSide - 1);
                            if (!onFire && outer)
                            {
                                role = fi == nAbove - 2 && b == 1
                                    ? Role(ctx, "up_special")
                                    : Role(ctx, ctx.Rnd.Next() < 0.65 ? "up_out_a" : "up_out_b");
                                spine = false;
                            }
                            else
                            {
                                role = Role(ctx, fi <= bld.TopFloorIdx + 1 ? "up_in_alt" : "up_in");
                                spine = onFire;
                            }
                        }

                        RR3DNode nd = ctx.AddNode(new RR3DNodeSpec
                        {
                            Role = role, Z = mainZ, BuildingId = b, FloorIdx = fi,
                            X0 = sg.X0, X1 = sg.X1, YTop = fl.YCeil, YBot = fl.YFloor,
                            Spine = spine
                        });

                        if (prev != null) ctx.AddEdge(prev.Id, nd.Id, "spine");
                        else if (prevSt != null) ctx.AddEdge(prevSt.Id, nd.Id, "stair_core");
                        prev = nd;
                    }

                    if (prev != null) prevSt = prev;
                }

                // Roof terrace is reachable from the interior's top storey.
                if (prevSt != null)
                {
                    ctx.AddEdge(roof.Id, prevSt.Id, "stair_core");
                    ctx.Stairs.Add(new RR3DStair
                    {
                        BuildingId = b, Z = mainZ,
                        X = bld.StairLadX, YTop = bld.YRoof,
                        YBot = floors[floors.Count - 1].YFloor - 1
                    });
                }

                if (bld.IsTallest) ctx.ObjectiveId = prevSt?.Id ?? ctx.ObjectiveId;
            }
        }

        /* --------------------------------------------------------- deep bands */

        private static void EmitDeepBands(RR3DCtx ctx, List<BldSpec> specs)
        {
            if (ctx.D <= 2) return;
            var floors = ctx.Datums.Floors;

            // z = 2 .. D-2: inner wings. Narrower, one storey shorter, offices and stores.
            //
            // TWO storeys, not one. A single storey on a 48-84 tile canvas is a thin strip across the top
            // of the slice with the rest solid rock, so the "inner wing" read as a balcony rather than a
            // wing. The pair is joined by the building's own stair column when the inset span still
            // contains it, which is what makes the second storey reachable instead of decorative.
            for (int z = 2; z <= ctx.D - 2; z++)
            {
                for (int b = 0; b < ctx.Buildings.Count; b++)
                {
                    RR3DBuilding bld = ctx.Buildings[b];
                    int inset = 3 + (z - 2) * 2;
                    int x0 = bld.X0 + inset, x1 = bld.X1 - inset;
                    if (x1 - x0 + 1 < 12) continue;

                    int topFi = Math.Min(floors.Count - 1, bld.TopFloorIdx + 1);
                    int lastFi = Math.Min(floors.Count - 1, topFi + 1);
                    int? stairX = bld.StairX >= x0 + 2 && bld.StairX + bld.StairW - 1 <= x1 - 2
                        ? bld.StairX
                        : (int?)null;

                    RR3DNode prevStair = null;
                    for (int fi = topFi; fi <= lastFi; fi++)
                    {
                        RR3DFloor fl = floors[fi];
                        List<RR3DSeg> segs = PartitionSpan(x0, x1, stairX, bld.StairW, 26, ctx.Rnd);
                        RR3DNode prev = null, stairNode = null;
                        for (int s = 0; s < segs.Count; s++)
                        {
                            RR3DSeg sg = segs[s];
                            RR3DNode nd = ctx.AddNode(new RR3DNodeSpec
                            {
                                Role = sg.IsStair ? "stairwell" : Role(ctx, s == 0 ? "deep_a" : "deep_b"),
                                Z = z, BuildingId = b, FloorIdx = fl.Idx,
                                X0 = sg.X0, X1 = sg.X1, YTop = fl.YCeil, YBot = fl.YFloor,
                                Spine = true
                            });
                            if (prev != null) ctx.AddEdge(prev.Id, nd.Id, "spine");
                            else if (prevStair != null) ctx.AddEdge(prevStair.Id, nd.Id, "stair_core");
                            if (sg.IsStair) stairNode = nd;
                            prev = nd;
                        }
                        prevStair = stairNode ?? prev;
                    }
                }
            }

            // z = D-1: the back of house — service spine plus one deep vault per building.
            //
            // The back band sits on the SAME floor row as the inner wing above it, not on the bottom
            // basement. A Z portal arrives the player at a fixed tile, so if the two bands do not
            // share a floor there is no tile that is inside a room on both — and the deepest band
            // becomes an island the gate correctly calls unreachable. Depth here is horizontal (into
            // the block), so sharing the elevation costs nothing and is what the lab's own datums do.
            int zBack = ctx.D - 1;
            for (int b = 0; b < ctx.Buildings.Count; b++)
            {
                RR3DBuilding bld = ctx.Buildings[b];
                int backIdx = Math.Min(floors.Count - 1, bld.TopFloorIdx + 1);
                RR3DFloor backFloor = floors[backIdx];
                int x0 = bld.X0 + 4, x1 = bld.X1 - 4;
                if (x1 - x0 + 1 < 12) continue;

                // The vault must be a SIBLING of the service spine, not a slice of it.
                //
                // This used to be `svc` spanning [x0, x1] with `vault` spanning [x1-vw+1, x1] — nested, so
                // `CarveHorizontalDoorways` saw `gap = rightR.X0 - leftR.X1 = -vw+1` (about -11) and its
                // `gap >= -1` test skipped the pair. The vault existed, had no doorway, and every band it
                // sat on carried a room the player could see on no map and never enter. Shrinking the spine
                // by the vault's width makes the gap exactly 1, which is a normal doorway.
                int vw = Math.Min(12, x1 - x0 - 6);
                bool hasVault = vw >= 8;
                int spineX1 = hasVault ? x1 - vw : x1;

                RR3DNode svc = ctx.AddNode(new RR3DNodeSpec
                {
                    Role = Role(ctx, "back"), Z = zBack, BuildingId = b, FloorIdx = backFloor.Idx,
                    X0 = x0, X1 = spineX1, YTop = backFloor.YCeil, YBot = backFloor.YFloor, Spine = true
                });

                if (hasVault)
                {
                    RR3DNode vault = ctx.AddNode(new RR3DNodeSpec
                    {
                        Role = Role(ctx, "vault"), Z = zBack, BuildingId = b, FloorIdx = backFloor.Idx,
                        X0 = spineX1 + 1, X1 = x1,
                        YTop = backFloor.YCeil, YBot = backFloor.YFloor, Spine = false
                    });
                    ctx.AddEdge(svc.Id, vault.Id, "door");
                    if (b == 0) ctx.CacheId = vault.Id;
                }

                if (b == 0) ctx.ObjectiveId = ctx.CacheId ?? svc.Id;
            }
        }

        /* ------------------------------------------------------------ portals */

        private static void EmitPortals(RR3DCtx ctx, List<BldSpec> specs)
        {
            var floors = ctx.Datums.Floors;

            for (int z = 0; z < ctx.D - 1; z++)
            {
                for (int b = 0; b < ctx.Buildings.Count; b++)
                {
                    RR3DBuilding bld = ctx.Buildings[b];

                    // The portal row must be a floor that BOTH bands actually build a room on at this
                    // column. Picking it from the datums instead is what made the deepest band an
                    // island: the inner wing occupies TopFloorIdx+1 while the back band sat on the
                    // bottom basement, so the door arrived inside rock.
                    //
                    // The column is now chosen from the overlap of the two rooms, avoiding the stair
                    // ladder — see the note below.
                    var sharedRows = new List<(int Row, int Lo, int Hi)>();
                    for (int i = 0; i < ctx.Nodes.Count; i++)
                    {
                        RR3DNode n = ctx.Nodes[i];
                        if (n.Z != z || n.Secret) continue;
                        for (int j = 0; j < ctx.Nodes.Count; j++)
                        {
                            RR3DNode m = ctx.Nodes[j];
                            if (m.Z != z + 1 || m.Secret) continue;
                            if (m.YBot != n.YBot) continue;

                            int lo = Math.Max(n.X0, m.X0) + 2;
                            int hi = Math.Min(n.X1, m.X1) - 2;
                            if (hi < lo) continue;

                            bool merged = false;
                            for (int k = 0; k < sharedRows.Count; k++)
                            {
                                if (sharedRows[k].Row != n.YBot) continue;
                                sharedRows[k] = (n.YBot,
                                    Math.Min(sharedRows[k].Lo, lo),
                                    Math.Max(sharedRows[k].Hi, hi));
                                merged = true;
                                break;
                            }
                            if (!merged) sharedRows.Add((n.YBot, lo, hi));
                        }
                    }
                    if (sharedRows.Count == 0) continue;

                    sharedRows.Sort((p, q) => p.Row.CompareTo(q.Row));
                    // Alternate top/bottom so the descent is not one long column of hatches.
                    var pick = z % 2 == 0 ? sharedRows[0] : sharedRows[sharedRows.Count - 1];

                    // NOT bld.StairLadX. The portal used to sit exactly on the stairwell ladder, and the
                    // landing pass plates the tiles under a portal — which turned the rung into a
                    // platform and severed the shaft it was standing on. The lab's pickClearDoorX avoids
                    // ladders; this now uses it, inside the overlap the two rooms actually share.
                    int x = PickClearDoorX(ctx, z, z + 1, pick.Lo, pick.Hi, (pick.Lo + pick.Hi) / 2);

                    string doorId = (b + z) % 3 == 0 ? "indoor4" : "indoor2";
                    ctx.AddPortal(x, pick.Row, z, z + 1, doorId, null, null);
                }
            }
        }

        /* ------------------------------------------------------- underground */

        /// <summary>
        /// <c>above == 0</c>: there is no sky, so there is no street, no roof and no fire escape —
        /// the whole compound is a basement stack. Mane explicitly delegates here (a Mane land with
        /// Above = 0 is a ruined underground city block), and Stable/Sewer reach it whenever the seed
        /// rolled no surface entry.
        ///
        /// <para><b>Every band is built on the same floor row.</b> A Z portal arrives the player at one
        /// fixed tile, so two bands that sit on different elevations have no shared standable tile and
        /// the gate strands one of them. The underground case is the one that made that concrete:
        /// band z0 on floor 0 and band z1 on floor 1 left z1's whole level unreachable.</para>
        /// </summary>
        private static void BuildUnderground(RR3DCtx ctx)
        {
            var floors = ctx.Datums.Floors;
            int W = ctx.W;

            // The stack is as deep as the datums allow, up to three storeys. One storey on a 48-tile
            // canvas is an 8-tile corridor with ~85% of the slice left as solid rock, which is what the
            // first version built — the audit's "flat corridor" reading was correct.
            int storeys = Math.Max(1, Math.Min(3, floors.Count));

            RR3DNode entry = null;
            int portalX = W / 2;

            for (int z = 0; z < ctx.D; z++)
            {
                RR3DNode prevStair = null;
                for (int si = 0; si < storeys; si++)
                {
                    RR3DFloor fl = floors[si];
                    List<RR3DSeg> segs = PartitionSpan(4, W - 5, W / 2, 6, 26, ctx.Rnd);
                    RR3DNode prev = null, stairNode = null;
                    for (int s = 0; s < segs.Count; s++)
                    {
                        string role = segs[s].IsStair
                            ? "stairwell"
                            : Role(ctx, z == 0 && si == 0 && s == 0
                                ? "ug_entry"
                                : (s == segs.Count - 1 ? "ug_end" : "ug_mid"));

                        RR3DNode nd = ctx.AddNode(new RR3DNodeSpec
                        {
                            Role = role, Z = z, BuildingId = -1, FloorIdx = fl.Idx,
                            X0 = segs[s].X0, X1 = segs[s].X1, YTop = fl.YCeil, YBot = fl.YFloor,
                            Spine = true
                        });
                        if (prev != null) ctx.AddEdge(prev.Id, nd.Id, "spine");
                        else if (prevStair != null) ctx.AddEdge(prevStair.Id, nd.Id, "stair_core");
                        if (segs[s].IsStair) stairNode = nd;
                        prev = nd;

                        if (entry == null)
                        {
                            entry = nd;
                            // The portal must land inside the entry room, NOT on the stair column: the
                            // landing pass plates every non-solid tile it touches, and a plate over a
                            // ladder rung severs the shaft. Entry room is the first segment, left of the
                            // stair, so its middle is safe by construction.
                            portalX = RR3DRng.Clamp((segs[s].X0 + segs[s].X1) / 2, 3, W - 4);
                        }
                    }
                    prevStair = stairNode ?? prev;
                }
            }

            for (int z = 0; z < ctx.D - 1; z++)
            {
                ctx.AddPortal(portalX, floors[0].YFloor, z, z + 1, "indoor3", null, null);
            }

            ctx.EntryId = entry?.Id;
            ctx.Spawn = (4, floors[0].YFloor - 1, 0);
            ctx.ObjectiveId = entry?.Id;
        }

        /* ---------------------------------------------------------- utilities */

        /// <summary>
        /// The room-role vocabulary per biome, keyed by semantic slot.
        ///
        /// <para><b>Why this table exists.</b> The massing's <i>silhouettes</i> were already per-biome
        /// (<c>BuildStableSpecs</c>, <c>BuildPlantSpecs</c>, <c>BuildSewerSpecs</c>), but every role string
        /// was written for Mane: a Stable land built a <c>street</c> of <c>lobby</c> and <c>shop</c> rooms, a
        /// Plant land built <c>alley</c>s, and a Sewer built <c>penthouse</c>s. The catalogue has had the
        /// right vocabulary all along (<c>atrium</c>, <c>hydro_dome</c>, <c>crane_hall</c>,
        /// <c>interceptor</c>, <c>cistern</c>, <c>reactor</c>, <c>control</c>, …) — nothing was choosing it.
        /// Biome identity is carried by role, because the role is what the dresser's kit, the room's music
        /// and the map legend all key on.</para>
        ///
        /// <para>Every value must be a key of <see cref="RR3DCatalog.RoleMeta"/>; an unknown role falls back
        /// to the <c>corridor</c> kit in <see cref="RR3DDresser"/> and loses its privacy, so the ids here are
        /// checked by the offline harness rather than by eye.</para>
        /// </summary>
        private static readonly Dictionary<string, Dictionary<string, string>> RoleKits =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                { "mane", new Dictionary<string, string>(StringComparer.Ordinal) {
                    { "spine", "street" }, { "gnd_a", "lobby" }, { "gnd_b", "shop" },
                    { "gap_wide", "plaza" }, { "gap_narrow", "alley" }, { "roof", "roof" },
                    { "top_out", "penthouse" }, { "top_in", "office" },
                    { "up_out_a", "living" }, { "up_out_b", "kitchen" }, { "up_special", "medical" },
                    { "up_in", "corridor" }, { "up_in_alt", "office" },
                    { "base_end", "store" }, { "base_in", "service" },
                    { "deep_a", "office" }, { "deep_b", "store" }, { "back", "service" },
                    { "vault", "vault" },
                    { "ug_entry", "metro" }, { "ug_mid", "service" }, { "ug_end", "cistern" } } },

                { "stable", new Dictionary<string, string>(StringComparer.Ordinal) {
                    { "spine", "concourse" }, { "gnd_a", "atrium" }, { "gnd_b", "checkpoint" },
                    { "gap_wide", "atrium" }, { "gap_narrow", "concourse" }, { "roof", "roof" },
                    { "top_out", "overseer" }, { "top_in", "office" },
                    { "up_out_a", "living" }, { "up_out_b", "medical" }, { "up_special", "medical" },
                    { "up_in", "corridor" }, { "up_in_alt", "office" },
                    { "base_end", "store" }, { "base_in", "service" },
                    { "deep_a", "office" }, { "deep_b", "store" }, { "back", "service" },
                    { "vault", "vault" },
                    { "ug_entry", "atrium" }, { "ug_mid", "corridor" }, { "ug_end", "reactor" } } },

                { "plant", new Dictionary<string, string>(StringComparer.Ordinal) {
                    { "spine", "yard" }, { "gnd_a", "warehouse" }, { "gnd_b", "workshop" },
                    { "gap_wide", "yard" }, { "gap_narrow", "yard" }, { "roof", "roof" },
                    { "top_out", "crane_hall" }, { "top_in", "control" },
                    { "up_out_a", "workshop" }, { "up_out_b", "control" }, { "up_special", "workshop" },
                    { "up_in", "corridor" }, { "up_in_alt", "control" },
                    { "base_end", "warehouse" }, { "base_in", "service" },
                    { "deep_a", "workshop" }, { "deep_b", "warehouse" }, { "back", "service" },
                    { "vault", "vault" },
                    { "ug_entry", "workshop" }, { "ug_mid", "service" }, { "ug_end", "control" } } },

                { "sewer", new Dictionary<string, string>(StringComparer.Ordinal) {
                    { "spine", "culvert" }, { "gnd_a", "interceptor" }, { "gnd_b", "pump" },
                    { "gap_wide", "cistern" }, { "gap_narrow", "culvert" }, { "roof", "roof" },
                    { "top_out", "bunker" }, { "top_in", "cistern" },
                    { "up_out_a", "pump" }, { "up_out_b", "cistern" }, { "up_special", "pump" },
                    { "up_in", "corridor" }, { "up_in_alt", "cistern" },
                    { "base_end", "cistern" }, { "base_in", "service" },
                    { "deep_a", "pump" }, { "deep_b", "cistern" }, { "back", "service" },
                    { "vault", "vault" },
                    { "ug_entry", "interceptor" }, { "ug_mid", "pump" }, { "ug_end", "cistern" } } }
            };

        /// <summary>The role for a semantic slot in this world's biome, falling back to Mane's vocabulary.</summary>
        public static string Role(RR3DCtx ctx, string slot)
        {
            if (ctx != null && RoleKits.TryGetValue(ctx.Biome ?? string.Empty, out var kit)
                && kit.TryGetValue(slot, out string role))
            {
                return role;
            }
            return RoleKits["mane"].TryGetValue(slot, out string fallback) ? fallback : "corridor";
        }

        public static List<RR3DSeg> PartitionSpan(int x0, int x1, int? stairX, int stairW, int maxRoomW, RR3DRng rnd)
        {
            var segs = new List<RR3DSeg>();

            void SplitRange(int ax, int bx, string side)
            {
                int len = bx - ax + 1;
                if (len < 7) return;
                int count = Math.Max(1, (int)Math.Ceiling(len / (double)maxRoomW));
                if (len >= maxRoomW + 4 && count == 1) count = 2;
                int cur = ax;
                for (int i = 0; i < count; i++)
                {
                    int rem = count - i;
                    int remLen = bx - cur + 1;
                    int w = remLen / rem;
                    if (rem > 1)
                    {
                        int minW = Math.Max(8, remLen - maxRoomW * (rem - 1));
                        int maxW = Math.Min(maxRoomW, remLen - 8 * (rem - 1));
                        w = RR3DRng.Clamp(w + rnd.Int(-2, 2), minW, maxW);
                    }
                    int ex = i == count - 1 ? bx : cur + w - 1;
                    segs.Add(new RR3DSeg { X0 = cur, X1 = ex, Side = side, IsStair = false, OrderIdx = i, CountInSide = count });
                    cur = ex + 1;
                }
            }

            if (stairX.HasValue && stairX.Value >= x0 + 2 && stairX.Value + stairW - 1 <= x1 - 2)
            {
                SplitRange(x0, stairX.Value - 1, "left");
                segs.Add(new RR3DSeg { X0 = stairX.Value, X1 = stairX.Value + stairW - 1, Side = "stair", IsStair = true, OrderIdx = 0, CountInSide = 1 });
                SplitRange(stairX.Value + stairW, x1, "right");
            }
            else
            {
                SplitRange(x0, x1, "mid");
            }

            return segs;
        }

        public static RR3DNode FindCovering(List<RR3DNode> rooms, int x)
        {
            for (int i = 0; i < rooms.Count; i++)
            {
                if (rooms[i].X0 + 1 <= x && rooms[i].X1 - 1 >= x) return rooms[i];
            }
            RR3DNode best = rooms.Count > 0 ? rooms[0] : null;
            double bd = 9999;
            for (int i = 0; i < rooms.Count; i++)
            {
                double cx = (rooms[i].X0 + rooms[i].X1) * 0.5;
                if (Math.Abs(cx - x) < bd) { bd = Math.Abs(cx - x); best = rooms[i]; }
            }
            return best;
        }

        public static bool IsNearAnyLadder(List<RR3DStair> stairs, int z, int x)
        {
            for (int i = 0; i < stairs.Count; i++)
            {
                if (stairs[i].Z == z && Math.Abs(stairs[i].X - x) <= 3) return true;
            }
            return false;
        }

        public static int PickClearDoorX(RR3DCtx ctx, int zA, int zB, int loX, int hiX, int prefX)
        {
            loX = Math.Max(3, loX);
            hiX = Math.Min(ctx.W - 4, hiX);
            if (loX > hiX) return RR3DRng.Clamp(prefX, 3, ctx.W - 4);

            int cand = RR3DRng.Clamp(prefX, loX, hiX);
            if (!IsNearAnyLadder(ctx.Stairs, zA, cand) && !IsNearAnyLadder(ctx.Stairs, zB, cand)) return cand;

            for (int off = 1; off <= hiX - loX; off++)
            {
                for (int d = -1; d <= 1; d += 2)
                {
                    int cx = cand + d * off;
                    if (cx < loX || cx > hiX) continue;
                    if (!IsNearAnyLadder(ctx.Stairs, zA, cx) && !IsNearAnyLadder(ctx.Stairs, zB, cx)) return cx;
                }
            }
            return cand;
        }
    }
}
