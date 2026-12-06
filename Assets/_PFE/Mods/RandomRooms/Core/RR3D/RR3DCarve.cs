using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// Graph → tiles. This is the pass that turns the program graph into D room canvases.
    ///
    /// <para><b>Ported faithfully from the lab's <c>carveAsBuilt</c> and <c>applyDecayPass</c>.</b> It
    /// is generic over <see cref="RR3DNode"/>, so it does not care that this port's massing was
    /// re-implemented — but it does care about the exact geometry rules, because those are what make
    /// the 3D gate pass: the 1-tile shared partitions, the thin floor slabs, the flush catwalk over a
    /// recessed water trench, and above all <see cref="EnsurePortalLanding"/>, which is the only thing
    /// that guarantees a portal tile is standable on both bands.</para>
    ///
    /// <para><b>The one rule that is load-bearing.</b> A node's <c>YTop</c>/<c>YBot</c> are the ceiling
    /// row and the floor row. The carve fills the interior strictly between them and stamps walls ON
    /// them, so two vertically adjacent nodes share their slab instead of each owning one — that is
    /// what keeps a storey's height predictable and the ladder spanning exactly one storey.</para>
    /// </summary>
    public static class RR3DCarve
    {
        public static List<RR3DGrid> Build(RR3DCtx ctx)
        {
            int W = ctx.W, H = ctx.H, D = ctx.D;
            string biome = ctx.Biome;
            int yGround = ctx.Datums.YGround;
            bool hasSky = ctx.Datums.HasSky;
            char wallAccent = (biome == "mane" || biome == "sewer") ? RR3DTile.Accent : RR3DTile.Wall;

            var slices = new List<RR3DGrid>(D);
            for (int z = 0; z < D; z++)
            {
                RR3DGrid g;
                if (z == 0 && hasSky)
                {
                    g = new RR3DGrid(W, H, RR3DTile.Void);
                    g.FillRect(0, yGround, W - 1, H - 1, RR3DTile.Wall);
                    for (int x = 0; x < W; x++) g.Set(x, H - 1, RR3DTile.Wall);
                }
                else
                {
                    g = new RR3DGrid(W, H, RR3DTile.Wall);
                }
                slices.Add(g);
            }

            if (hasSky) StampFacades(ctx, slices[0], wallAccent);
            CarveNodes(ctx, slices);
            CarveHorizontalDoorways(ctx, slices);
            CarveOverlooks(ctx, slices);
            CarveVerticalCirculation(ctx, slices);
            if (hasSky) ClearStreet(ctx, slices[0]);

            for (int i = 0; i < ctx.Portals.Count; i++) EnsurePortalLanding(slices, ctx, ctx.Portals[i]);
            return slices;
        }

        /* ------------------------------------------------------------ facades */

        private static void StampFacades(RR3DCtx ctx, RR3DGrid g0, char wallAccent)
        {
            int W = ctx.W, H = ctx.H;
            string biome = ctx.Biome;

            for (int bi = 0; bi < ctx.Buildings.Count; bi++)
            {
                RR3DBuilding bd = ctx.Buildings[bi];
                if (bd.YRoof >= ctx.Datums.YGround) continue;

                for (int fi = bd.TopFloorIdx; fi < ctx.Datums.Above; fi++)
                {
                    (int X0, int X1) sp = bd.SpanFor(fi);
                    RR3DFloor fl = ctx.Datums.Floors[fi];
                    g0.FillRect(sp.X0, fl.YCeil, sp.X1, fl.YFloor, biome == "mane" ? RR3DTile.Accent : RR3DTile.Wall);

                    if (biome == "mane" && !fl.IsGround && ctx.D >= 2)
                    {
                        for (int wx = sp.X0 + 4; wx <= sp.X1 - 4; wx += 5)
                        {
                            for (int wy = fl.YCeil + 2; wy <= fl.YFloor - 2; wy++)
                            {
                                g0.Set(wx, wy, RR3DTile.Glass);
                                g0.Set(wx + 1, wy, RR3DTile.Glass);
                            }
                        }
                    }
                }

                // Cutaway ground storefront arcade on Mane Z0: the street sees into the frontage.
                if (biome == "mane")
                {
                    RR3DFloor gf = ctx.Datums.Floors[ctx.Datums.Above - 1];
                    g0.FillRect(bd.X0 + 1, gf.YCeil + 1, bd.X1 - 1, ctx.Datums.YGround - 1, RR3DTile.Empty);
                    g0.CarveDoorway(bd.X0, ctx.Datums.YGround, RR3DTile.Empty);
                    g0.CarveDoorway(bd.X1, ctx.Datums.YGround, RR3DTile.Empty);
                }
            }
        }

        /* -------------------------------------------------------------- nodes */

        private static void CarveNodes(RR3DCtx ctx, List<RR3DGrid> slices)
        {
            int W = ctx.W, H = ctx.H;
            string biome = ctx.Biome;
            char wallAccent = (biome == "mane" || biome == "sewer") ? RR3DTile.Accent : RR3DTile.Wall;

            for (int i = 0; i < ctx.Nodes.Count; i++)
            {
                RR3DNode r = ctx.Nodes[i];
                if (r.Z < 0 || r.Z >= slices.Count) continue;
                RR3DGrid g = slices[r.Z];
                char airCh = r.Exterior ? RR3DTile.Void : RR3DTile.Empty;

                if (r.Secret)
                {
                    g.FillRect(r.X0 + 1, r.YTop + 1, r.X1 - 1, r.YBot - 1, RR3DTile.Empty);
                    for (int fy = r.YBot - 3; fy <= r.YBot - 1; fy++) g.SetInner(r.X1, fy, RR3DTile.Destruct);
                    continue;
                }

                if (r.Exterior && (r.Role == "street" || r.Role == "alley" || r.Role == "plaza" ||
                                   r.Role == "roof" || r.Role == "yard"))
                {
                    g.FillRect(r.X0, r.YTop, r.X1, r.YBot - 1, RR3DTile.Void);
                    for (int rx = r.X0; rx <= r.X1; rx++)
                    {
                        if (!g.IsSolid(rx, r.YBot))
                        {
                            g.Set(rx, r.YBot, r.Role == "roof" ? wallAccent : RR3DTile.Wall);
                        }
                    }
                    continue;
                }

                // Standard interior: 1-tile shared partitions and thin floor/ceiling slabs.
                g.FillRect(r.X0 + 1, r.YTop + 1, r.X1 - 1, r.YBot - 1, airCh);
                for (int sx = r.X0; sx <= r.X1; sx++)
                {
                    g.Set(sx, r.YBot, RR3DTile.Wall);
                    if (r.YTop >= 1) g.Set(sx, r.YTop, RR3DTile.Wall);
                }

                if (r.DoubleHeight)
                {
                    if (r.Role == "crane_hall" || r.Role == "hydro_dome" || r.Role == "atrium")
                    {
                        int midIdx = Math.Max(0, r.FloorIdx - (r.Role == "crane_hall" ? 1 : 0));
                        if (midIdx < ctx.Datums.Floors.Count)
                        {
                            RR3DFloor midFl = ctx.Datums.Floors[midIdx];
                            if (midFl.YFloor > r.YTop + 2 && midFl.YFloor < r.YBot - 2)
                            {
                                for (int gx = r.X0 + 1; gx <= r.X1 - 1; gx++) g.SetInner(gx, midFl.YFloor, RR3DTile.Plat);
                            }
                        }
                    }
                    for (int tx = r.X0 + 2; tx <= r.X1 - 2; tx += 5) g.SetInner(tx, r.YTop + 1, RR3DTile.Beam);
                }

                // Arched masonry chamfers — the sewer's whole visual identity.
                if ((r.Arch || biome == "sewer") && !r.Secret && (r.X1 - r.X0 >= 12) && (r.YBot - r.YTop >= 7))
                {
                    g.SetInner(r.X0 + 1, r.YTop + 1, wallAccent);
                    g.SetInner(r.X0 + 2, r.YTop + 1, wallAccent);
                    g.SetInner(r.X0 + 1, r.YTop + 2, wallAccent);
                    g.SetInner(r.X1 - 1, r.YTop + 1, wallAccent);
                    g.SetInner(r.X1 - 2, r.YTop + 1, wallAccent);
                    g.SetInner(r.X1 - 1, r.YTop + 2, wallAccent);
                }

                // Flush DRY catwalk over a recessed water trench: walkable, and visibly water below.
                if (r.Water && !r.Secret)
                {
                    int waterY = Math.Min(H - 2, r.YBot + 1);
                    for (int wx = r.X0 + 1; wx <= r.X1 - 1; wx++)
                    {
                        g.SetInner(wx, r.YBot, RR3DTile.Plat);
                        if (waterY > r.YBot) g.SetInner(wx, waterY, RR3DTile.Water);
                    }
                    ctx.WaterZones.Add(new RR3DEnvelope { Z = r.Z, X0 = r.X0 + 1, X1 = r.X1 - 1, Y = waterY });
                }
            }
        }

        /* ---------------------------------------------------------- doorways */

        private static void CarveHorizontalDoorways(RR3DCtx ctx, List<RR3DGrid> slices)
        {
            int W = ctx.W, H = ctx.H;

            for (int ei = 0; ei < ctx.Edges.Count; ei++)
            {
                RR3DEdge e = ctx.Edges[ei];
                if (e.Kind != "spine" && e.Kind != "door" && e.Kind != "service_loop" && e.Kind != "skybridge") continue;

                RR3DNode a = ctx.Node(e.From);
                RR3DNode b = ctx.Node(e.To);
                if (a == null || b == null || a.Z != b.Z || a.Secret || b.Secret) continue;

                int yFl = -1;
                if (Math.Abs(a.YBot - b.YBot) <= 1) yFl = a.YBot;
                else if (a.DoubleHeight && b.YBot > a.YTop && b.YBot < a.YBot) yFl = b.YBot;
                else if (b.DoubleHeight && a.YBot > b.YTop && a.YBot < b.YBot) yFl = a.YBot;
                if (yFl < 0) continue;

                RR3DNode leftR = a.X0 < b.X0 ? a : b;
                RR3DNode rightR = a.X0 < b.X0 ? b : a;
                int gap = rightR.X0 - leftR.X1;
                if (gap >= -1 && gap <= 5)
                {
                    RR3DGrid gE = slices[a.Z];
                    char dAir = (a.Exterior || b.Exterior) ? RR3DTile.Void : RR3DTile.Empty;
                    for (int wx = leftR.X1; wx <= rightR.X0; wx++)
                    {
                        gE.CarveDoorway(wx, yFl, dAir);
                        if (!gE.IsSolid(wx, yFl) && gE.At(wx, yFl) != RR3DTile.Plat)
                        {
                            gE.Set(wx, yFl, (a.Water || b.Water) ? RR3DTile.Plat : RR3DTile.Wall);
                        }
                    }
                }
            }
        }

        private static void CarveOverlooks(RR3DCtx ctx, List<RR3DGrid> slices)
        {
            for (int oi = 0; oi < ctx.Overlooks.Count; oi++)
            {
                RR3DEnvelope ov = ctx.Overlooks[oi];
                if (ov.Z < 0 || ov.Z >= slices.Count) continue;
                for (int oy = ov.YTop; oy <= ov.YBot - 3; oy++) slices[ov.Z].SetInner(ov.FromX, oy, RR3DTile.Glass);
            }
        }

        /* -------------------------------------------------------- circulation */

        private static void CarveVerticalCirculation(RR3DCtx ctx, List<RR3DGrid> slices)
        {
            int W = ctx.W, H = ctx.H;

            for (int sti = 0; sti < ctx.Stairs.Count; sti++)
            {
                RR3DStair st = ctx.Stairs[sti];
                if (st.Z < 0 || st.Z >= slices.Count) continue;
                RR3DGrid gS = slices[st.Z];
                gS.PlaceLadder(st.X, st.YTop, st.YBot, st.Exterior ? RR3DTile.Void : RR3DTile.Empty);

                if (st.Exterior && !gS.IsSolid(st.X - 1, st.YTop) && gS.At(st.X - 1, st.YTop) != RR3DTile.Ladder)
                {
                    gS.SetInner(st.X - 1, st.YTop, RR3DTile.Plat);
                }

                for (int fi = 0; fi < ctx.Datums.Floors.Count; fi++)
                {
                    RR3DFloor fl = ctx.Datums.Floors[fi];
                    if (fl.YFloor >= st.YTop && fl.YFloor <= st.YBot)
                    {
                        if (gS.IsSolid(st.X - 1, fl.YFloor)) gS.SetInner(st.X - 1, fl.YFloor, RR3DTile.Plat);
                    }
                }
            }

            for (int fei = 0; fei < ctx.FireEscapes.Count; fei++)
            {
                RR3DFireEscape fe = ctx.FireEscapes[fei];
                if (fe.Z < 0 || fe.Z >= slices.Count) continue;
                RR3DGrid gF = slices[fe.Z];
                RR3DBuilding bdFe = BuildingById(ctx, fe.BuildingId);

                gF.PlaceLadder(fe.X, fe.YTop, fe.YBot, RR3DTile.Void);

                int bLo = Math.Min(fe.X - 1, fe.AttachX);
                int bHi = Math.Max(fe.X, fe.AttachX);

                if (ctx.Biome == "mane" && bdFe != null)
                {
                    for (int ff = bdFe.TopFloorIdx; ff < ctx.Datums.Above - 1; ff++)
                    {
                        int yBal = ctx.Datums.Floors[ff].YFloor;
                        (int X0, int X1) spF = bdFe.SpanFor(ff);
                        int edge = bdFe.FireSide == "right" ? spF.X1 : spF.X0;
                        int loF = Math.Min(fe.X - 1, edge);
                        int hiF = Math.Max(fe.X, edge);
                        for (int bx = loF; bx <= hiF; bx++)
                        {
                            if (gF.At(bx, yBal) != RR3DTile.Ladder) gF.Set(bx, yBal, RR3DTile.Plat);
                            for (int hy = 1; hy <= 3; hy++)
                            {
                                if (gF.IsSolid(bx, yBal - hy)) gF.Set(bx, yBal - hy, RR3DTile.Void);
                            }
                        }
                    }
                }

                int rLo = bLo, rHi = bHi;
                if (bdFe != null)
                {
                    (int X0, int X1) rSp = bdFe.SpanFor(bdFe.TopFloorIdx);
                    int edge = bdFe.FireSide == "right" ? rSp.X1 : rSp.X0;
                    rLo = Math.Min(fe.X - 1, edge);
                    rHi = Math.Max(fe.X, edge);
                }
                for (int rx = rLo; rx <= rHi; rx++)
                {
                    if (gF.At(rx, fe.YTop) != RR3DTile.Ladder) gF.Set(rx, fe.YTop, RR3DTile.Plat);
                    for (int rhy = 1; rhy <= 3; rhy++)
                    {
                        if (gF.IsSolid(rx, fe.YTop - rhy)) gF.Set(rx, fe.YTop - rhy, RR3DTile.Void);
                    }
                }
            }

            for (int sbi = 0; sbi < ctx.Skybridges.Count; sbi++)
            {
                RR3DEnvelope sb = ctx.Skybridges[sbi];
                if (sb.Z < 0 || sb.Z >= slices.Count) continue;
                RR3DGrid gB = slices[sb.Z];
                for (int bx = sb.X0 - 1; bx <= sb.X1 + 1; bx++)
                {
                    if (gB.At(bx, sb.Y) != RR3DTile.Ladder) gB.Set(bx, sb.Y, RR3DTile.Plat);
                    for (int bhy = 1; bhy <= 3; bhy++)
                    {
                        if (gB.IsSolid(bx, sb.Y - bhy)) gB.Set(bx, sb.Y - bhy, RR3DTile.Void);
                    }
                }
                if (sb.X1 - sb.X0 >= 10)
                {
                    int bL = sb.X0 + 3, bR = sb.X1 - 3;
                    if (gB.At(bL, sb.Y + 1) != RR3DTile.Ladder && gB.At(bL + 1, sb.Y + 1) != RR3DTile.Ladder)
                    {
                        gB.Set(bL, sb.Y + 1, RR3DTile.Beam);
                    }
                    if (gB.At(bR, sb.Y + 1) != RR3DTile.Ladder && gB.At(bR + 1, sb.Y + 1) != RR3DTile.Ladder)
                    {
                        gB.Set(bR, sb.Y + 1, RR3DTile.Beam);
                    }
                }
            }
        }

        /// <summary>
        /// Z0's street must be walkable end to end, except where a ladder shaft drops through it.
        /// A ladder tile in the ground row means "there is a hole here, and a ladder in it" — paving
        /// over it would seal the only route to the fire escape.
        /// </summary>
        private static void ClearStreet(RR3DCtx ctx, RR3DGrid g0)
        {
            int W = ctx.W;
            int yGround = ctx.Datums.YGround;

            for (int gx = 1; gx <= W - 2; gx++)
            {
                char curG = g0.At(gx, yGround);
                char nxtG = g0.At(gx + 1, yGround);
                if (curG == RR3DTile.Ladder)
                {
                    // keep shaft ladder
                }
                else if (nxtG == RR3DTile.Ladder)
                {
                    g0.Set(gx, yGround, RR3DTile.Plat);
                }
                else
                {
                    g0.Set(gx, yGround, RR3DTile.Wall);
                }

                if (g0.IsSolid(gx, yGround - 1)) g0.Set(gx, yGround - 1, RR3DTile.Empty);
                if (g0.IsSolid(gx, yGround - 2)) g0.Set(gx, yGround - 2, RR3DTile.Empty);
            }
        }

        /* ----------------------------------------------------- portal landing */

        /// <summary>
        /// Make a portal tile standable on BOTH bands, and give it a floor to stand on.
        ///
        /// <para>This is the single guarantee the whole 3D land rests on. A <c>comein</c> door arrives
        /// the player at the door's own world position on the other band — so if the tile is a wall
        /// there, the player is inside geometry, and if there is no floor under it they fall. Clearing
        /// a 4x3 box and paving the floor row is the cheapest fix that is always correct, and it is
        /// exactly what the lab does before it runs its gate.</para>
        /// </summary>
        public static void EnsurePortalLanding(List<RR3DGrid> slices, RR3DCtx ctx, RR3DPortal p)
        {
            int W = ctx.W, H = ctx.H;
            int[] zs = { p.ZA, p.ZB };

            for (int i = 0; i < zs.Length; i++)
            {
                int z = zs[i];
                if (z < 0 || z >= slices.Count) continue;
                RR3DGrid g = slices[z];
                char air = g.At(p.X, p.Y) == RR3DTile.Void ? RR3DTile.Void : RR3DTile.Empty;

                for (int dy = -2; dy <= 0; dy++)
                {
                    for (int dx = -1; dx <= 2; dx++)
                    {
                        int tx = p.X + dx, ty = p.Y + dy;
                        if (tx >= 1 && tx <= W - 2 && ty >= 1 && ty <= H - 2)
                        {
                            if (g.IsSolid(tx, ty) || g.At(tx, ty) == RR3DTile.Water) g.SetInner(tx, ty, air);
                        }
                    }
                }

                for (int fx = p.X - 1; fx <= p.X + 2; fx++)
                {
                    if (fx >= 1 && fx <= W - 2 && p.YFloor >= 1 && p.YFloor <= H - 1)
                    {
                        char ch = g.At(fx, p.YFloor);
                        // A ladder is NOT plated. `RR3DTile.Ladder` is non-solid, so the old test
                        // (`!IsSolid && ch != Plat`) accepted it and wrote a platform over the rung —
                        // severing the very shaft the portal had been placed on. The portal now avoids
                        // ladders, and this keeps a landing from cutting one that happens to be adjacent.
                        if (!g.IsSolid(fx, p.YFloor) && ch != RR3DTile.Plat && ch != RR3DTile.Ladder)
                        {
                            g.Set(fx, p.YFloor, RR3DTile.Plat);
                        }
                    }
                }
            }
        }

        private static RR3DBuilding BuildingById(RR3DCtx ctx, int id)
        {
            for (int i = 0; i < ctx.Buildings.Count; i++)
            {
                if (ctx.Buildings[i].Id == id) return ctx.Buildings[i];
            }
            return null;
        }

        /* -------------------------------------------------------------- decay */

        public sealed class DecayResult
        {
            public List<RR3DGrid> Slices;
            public List<RR3DEnvelope> Scars = new List<RR3DEnvelope>();
        }

        /// <summary>
        /// Break one route on purpose, then let the gate prove a detour exists.
        ///
        /// <para>This is the pass that makes the compound a 3D problem rather than a stack of floors:
        /// a collapsed stair on Z1 forces the player out to the Z0 fire escape or across a skybridge.
        /// It is also why <see cref="RR3DGate.Check3D"/> must run <i>after</i> decay and why
        /// <see cref="RR3DRepair"/> exists — a scar that severs the only route has to be repaired, not
        /// accepted.</para>
        /// </summary>
        public static DecayResult ApplyDecay(RR3DCtx ctx, List<RR3DGrid> asBuilt)
        {
            int W = ctx.W, H = ctx.H, D = ctx.D;
            string biome = ctx.Biome;
            RR3DRng rnd = ctx.Rnd;

            var slices = new List<RR3DGrid>(asBuilt.Count);
            for (int i = 0; i < asBuilt.Count; i++) slices.Add(asBuilt[i].Clone());
            var result = new DecayResult { Slices = slices };

            if (biome == "mane" && ctx.Datums.Above >= 2)
            {
                if (D >= 2)
                {
                    var tall = new List<RR3DBuilding>();
                    for (int i = 0; i < ctx.Buildings.Count; i++)
                    {
                        if (ctx.Buildings[i].Storeys >= 3) tall.Add(ctx.Buildings[i]);
                    }
                    RR3DBuilding tb = tall.Count > 0 ? rnd.Pick(tall) : null;
                    if (tb != null)
                    {
                        int fi = Math.Min(ctx.Datums.Floors.Count - 1, tb.TopFloorIdx + 1);
                        RR3DFloor mf = ctx.Datums.Floors[fi];
                        for (int dx = -2; dx <= 1; dx++)
                        {
                            slices[1].SetInner(tb.StairLadX + dx, mf.YCeil, RR3DTile.Wall);
                            slices[1].SetInner(tb.StairLadX + dx, mf.YCeil + 1, RR3DTile.Destruct);
                        }
                        result.Scars.Add(new RR3DEnvelope
                        {
                            Kind = "stair_collapse", Z = 1, X0 = tb.StairLadX, Y = mf.YCeil,
                            Note = "Collapsed stairwell in " + tb.Name + " (Z1) — forces Z0 fire-escape or skybridge flank."
                        });
                    }
                }

                RR3DBuilding crB = rnd.Pick(ctx.Buildings);
                if (crB != null)
                {
                    (int X0, int X1) tsp = crB.SpanFor(crB.TopFloorIdx);
                    int cx = (tsp.X0 + tsp.X1) / 2;
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int tx = cx + dx;
                        if (tx >= tsp.X0 + 2 && tx <= tsp.X1 - 2 && slices[0].At(tx, crB.YRoof) != RR3DTile.Ladder)
                        {
                            slices[0].Set(tx, crB.YRoof, RR3DTile.Plat);
                            slices[0].Set(tx, crB.YRoof + 1, RR3DTile.Destruct);
                        }
                    }
                    result.Scars.Add(new RR3DEnvelope
                    {
                        Kind = "shell_crater", Z = 0, X0 = cx, Y = crB.YRoof,
                        Note = "Artillery crater blasted roof slab of " + crB.Name + " (Z0) with exposed rebar crossing."
                    });
                }

                if (ctx.Alleys.Count > 0)
                {
                    RR3DEnvelope al = rnd.Pick(ctx.Alleys);
                    int bx = (al.X0 + al.X1) / 2;
                    slices[0].SetInner(bx, ctx.Datums.YGround - 1, RR3DTile.Plat);
                    result.Scars.Add(new RR3DEnvelope
                    {
                        Kind = "barricade", Z = 0, X0 = bx, Y = ctx.Datums.YGround - 1,
                        Note = "Raider cover barricade in the alley/plaza (Z0)."
                    });
                }
            }
            else if (biome == "stable" && D >= 2 && ctx.Datums.Below >= 3 && ctx.Stairs.Count > 0)
            {
                int midIdx = Math.Min(ctx.Datums.Floors.Count - 1, ctx.Datums.Above + 1);
                RR3DFloor midD = ctx.Datums.Floors[midIdx];
                int sx = ctx.Stairs[0].X;
                for (int dx = -2; dx <= 1; dx++) slices[0].SetInner(sx + dx, midD.YFloor, RR3DTile.Wall);
                result.Scars.Add(new RR3DEnvelope
                {
                    Kind = "shaft_bulkhead", Z = 0, X0 = sx, Y = midD.YFloor,
                    Note = "Blast-sealed lift shaft on Z0 — forces flank through Z1 wings."
                });
            }
            else if (biome == "plant" && ctx.Datums.Above >= 2)
            {
                int yG = ctx.Datums.Floors[0].YFloor;
                RR3DBuilding b0 = ctx.Buildings[0];
                int mx = (b0.X0 + b0.X1) / 2;
                for (int gx = mx - 2; gx <= mx + 2; gx++)
                {
                    if (slices[0].At(gx, yG) == RR3DTile.Plat) slices[0].SetInner(gx, yG, RR3DTile.Empty);
                }
                result.Scars.Add(new RR3DEnvelope
                {
                    Kind = "gantry_collapse", Z = 0, X0 = mx, Y = yG, Note = "Sheared overhead crane gantry (Z0)."
                });
            }
            else if (biome == "sewer" && D >= 2)
            {
                RR3DFloor bFl = ctx.Datums.Floors[ctx.Datums.Floors.Count - 1];
                int bX = W / 2;
                bool okB = true;
                for (int i = 0; i < ctx.Portals.Count; i++)
                {
                    if (ctx.Portals[i].ZA == 0 && Math.Abs(ctx.Portals[i].X - bX) <= 4) okB = false;
                }
                if (okB && ctx.Archetype != "twin_cisterns")
                {
                    for (int sy = bFl.YCeil + 1; sy <= bFl.YFloor - 1; sy++)
                    {
                        slices[0].SetInner(bX, sy, RR3DTile.Accent);
                        slices[0].SetInner(bX + 1, sy, RR3DTile.Destruct);
                    }
                    result.Scars.Add(new RR3DEnvelope
                    {
                        Kind = "tunnel_cavein", Z = 0, X0 = bX, Y = bFl.YFloor - 2,
                        Note = "Brick tunnel cave-in (Z0) — forces dry detour through Z1 pump gallery."
                    });
                }
            }

            for (int i = 0; i < ctx.Portals.Count; i++) EnsurePortalLanding(slices, ctx, ctx.Portals[i]);
            return result;
        }
    }
}
