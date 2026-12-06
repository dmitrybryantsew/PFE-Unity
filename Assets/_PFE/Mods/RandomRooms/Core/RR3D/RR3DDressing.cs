using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    public sealed class RR3DProp
    {
        public string Id;
        public int Z;
        public int X;
        public int Y;
        public string RoomId;
        public string Role;
        public int Tier;
    }

    public sealed class RR3DZDoor
    {
        public string Id;
        public int Z;
        public int X;
        public int Y;
        public int ZDelta;
        public int TargetZ;
        public string PortalId;
        public string Label;
    }

    public sealed class RR3DDressing
    {
        public List<RR3DProp> Props = new List<RR3DProp>();
        public List<RR3DProp> Enemies = new List<RR3DProp>();
        public List<RR3DProp> Turrets = new List<RR3DProp>();
        public List<RR3DZDoor> ZDoors = new List<RR3DZDoor>();
        public List<RR3DProp> Lights = new List<RR3DProp>();

        /// <summary>
        /// Wall decorations, drawn behind the play plane. Empty in the first version of this pass, which
        /// meant every band was bare concrete while the flat generator's rooms had posters, pipes and
        /// vents. Ids come from <see cref="RRFurnish.BACKS"/>.
        /// </summary>
        public List<RR3DProp> Backs = new List<RR3DProp>();
    }

    /// <summary>
    /// Content pass: props by room kit, enemies scaled by depth, turrets on restricted rooms, and the
    /// Z doors themselves.
    ///
    /// <para><b>The Z doors are the one output the engine actually consumes.</b> Everything else here
    /// is flavour — a prop the port may or may not resolve to a real PFE object id. A
    /// <see cref="RR3DZDoor"/> is not: it becomes an <c>indoor1..4</c> placement whose
    /// <c>zstep</c> parameter is the only thing that tells <c>ComeInAction</c> which way to go. Two
    /// doors are emitted per portal, one on each band, with opposite deltas — that pair is what makes
    /// the transition symmetric.</para>
    /// </summary>
    public static class RR3DDresser
    {
        /// <summary>
        /// Room kit → object ids, one kit per <see cref="RR3DNode.Kit"/> the massing assigns.
        ///
        /// <para><b>Every id here must exist in the host's own tables</b> — <see cref="RRPopulation.SIZES"/>
        /// for placed objects or <see cref="RRFurnish.OBJECTS"/> for furniture. This pass originally invented
        /// ids that read well (`crate`, `barrel`, `desk`, `bench`, `hvac`, `reactor_core`, …): measured, 25
        /// of the 31 groups carried at least one id the host has never heard of, 33 distinct ids in all,
        /// including the four most common props. A placement whose id resolves to nothing is not a prop that
        /// fails loudly — it is an empty room, and the generator reports success.</para>
        ///
        /// <para><b>Why the ids are not resolved at runtime instead.</b> This file is the pure half of the
        /// mod and is proved offline by a harness that compiles only <c>Core/RR3D/*</c>; referencing
        /// <see cref="RRPopulation"/> from here would drag <c>RRArchitecture</c>, <c>PartitionRegion</c> and
        /// <c>GenerationContext</c> into that harness and end its isolation. The table is therefore kept
        /// honest by a check that reads both sources rather than by a compiler reference — see
        /// <c>.workbuddy-ai/tmp/check_rr3d_kits.py</c>, which fails if any id here is unknown to the
        /// catalogs.</para>
        /// </summary>
        /// <summary>
        /// Wall decorations per biome, from <see cref="RRFurnish.BACKS"/>.
        ///
        /// <para>Same rule as <see cref="Kits"/>: an id the host cannot resolve draws nothing, silently.
        /// These are picked from the catalogue's existing names rather than invented, and the checker
        /// (<c>.workbuddy-ai/tmp/check_rr3d_kits.py</c>) covers this table too.</para>
        /// </summary>
        private static readonly Dictionary<string, string[]> BackKits =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "mane",   new[] { "poster", "clock", "wires1", "plesen", "stlight1" } },
                { "stable", new[] { "monitor", "pult", "poster", "clock", "light2" } },
                { "plant",  new[] { "pipes", "vent", "fuse", "heap1", "zavod1" } },
                { "sewer",  new[] { "plesen", "moss", "pipes", "heap2", "hole" } }
            };

        private static readonly Dictionary<string, string[]> Kits =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "street", new[] { "mcrate2", "trash", "mcrate1", "bigbox2" } },
                { "alley", new[] { "bigbox2", "mcrate1", "mcrate2" } },
                { "balcony", new[] { "mcrate1", "mcrate3" } },
                { "roof", new[] { "generat", "instr1", "mcrate2", "mcrate3" } },
                { "lobby", new[] { "table", "couch", "niche1", "table2" } },
                { "shop", new[] { "longtable", "bookcase", "chest", "mcrate2" } },
                { "stairwell", new[] { "wallcab", "trash" } },
                { "corridor", new[] { "locker", "mcrate1", "mcrate2" } },
                { "office", new[] { "table", "bookcase", "filecab", "term1" } },
                { "living", new[] { "bed", "table", "locker", "medbox" } },
                { "kitchen", new[] { "stove", "fridge", "table" } },
                { "medical", new[] { "bed", "medbox", "filecab", "bigmed" } },
                { "penthouse", new[] { "table4", "safe", "couch", "bookcase" } },
                { "store", new[] { "woodbox", "bigbox", "ammobox", "mcrate1" } },
                { "service", new[] { "elpanel", "generat", "mcrate2", "radbarrel" } },
                { "vault", new[] { "safe", "weapbox", "basechest", "term2" } },
                { "checkpoint", new[] { "term1", "table", "knop1" } },
                { "atrium", new[] { "couch", "niche1", "table2" } },
                { "overseer", new[] { "table4", "term3", "wallsafe", "bookcase" } },
                { "reactor", new[] { "generat", "elpanel", "term3", "radbigbarrel" } },
                { "yard", new[] { "generat", "mcrate2", "mcrate1", "mcrate3" } },
                { "workshop", new[] { "work", "generat", "instr1", "bigbox" } },
                { "control", new[] { "term2", "table2", "elpanel" } },
                { "warehouse", new[] { "bigbox", "woodbox", "mcrate1", "ammobox" } },
                { "canal", new[] { "tap", "mcrate1", "mcrate2" } },
                { "cistern", new[] { "generat", "elpanel", "bigbox" } },
                { "cache", new[] { "weapcase", "ammobox", "medbox" } }
            };

        /// <summary>
        /// Enemy pool per biome. Same rule as <see cref="Kits"/>: an id the host does not know is an empty
        /// room. <c>raider_sniper</c> and <c>radroach</c> were invented; <c>slaver</c> and <c>bloat</c> are
        /// the host's equivalents (both are <see cref="RRPopulation.SIZES"/> members).
        /// </summary>
        private static readonly Dictionary<string, string[]> BiomeEnemies =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "mane", new[] { "raider", "slaver", "hellhound", "merc" } },
                { "stable", new[] { "robot", "protect", "bloat", "turret" } },
                { "plant", new[] { "raider", "gutsy", "slime", "robot" } },
                { "sewer", new[] { "zombie", "rat", "slime", "raider" } }
            };

        public static RR3DDressing Dress(RR3DCtx ctx, List<RR3DGrid> slices)
        {
            int W = ctx.W, H = ctx.H;
            RR3DRng rnd = ctx.Rnd;
            string biome = ctx.Biome;

            var dress = new RR3DDressing();

            for (int pi = 0; pi < ctx.Portals.Count; pi++)
            {
                RR3DPortal p = ctx.Portals[pi];
                dress.ZDoors.Add(new RR3DZDoor
                {
                    Id = p.DoorId, Z = p.ZA, X = p.X, Y = p.Y,
                    ZDelta = p.ZB - p.ZA, TargetZ = p.ZB, PortalId = p.Id, Label = p.Label
                });
                dress.ZDoors.Add(new RR3DZDoor
                {
                    Id = p.DoorId, Z = p.ZB, X = p.X, Y = p.Y,
                    ZDelta = p.ZA - p.ZB, TargetZ = p.ZA, PortalId = p.Id, Label = p.Label
                });
            }

            var used = new HashSet<string>(StringComparer.Ordinal);

            bool IsPortalNear(int z, int x, int y)
            {
                for (int k = 0; k < dress.ZDoors.Count; k++)
                {
                    RR3DZDoor d = dress.ZDoors[k];
                    if (d.Z == z && Math.Abs(d.X - x) <= 2 && Math.Abs(d.Y - y) <= 1) return true;
                }
                return false;
            }

            bool CanStandProp(RR3DGrid g, int x, int y)
            {
                if (x < 2 || x > W - 3 || y < 2 || y > H - 2) return false;
                char ch = g.At(x, y);
                if (g.IsSolid(x, y) || ch == RR3DTile.Ladder || ch == RR3DTile.Water || ch == RR3DTile.Plat) return false;
                char below = g.At(x, y + 1);
                return g.IsSolid(x, y + 1) || below == RR3DTile.Plat;
            }

            for (int i = 0; i < ctx.Nodes.Count; i++)
            {
                RR3DNode r = ctx.Nodes[i];
                if (r.Z < 0 || r.Z >= slices.Count) continue;
                RR3DGrid g = slices[r.Z];
                string[] kit = Kits.TryGetValue(r.Kit ?? "", out string[] k) ? k : Kits["corridor"];

                int yStand = r.YBot - 1;
                int spanW = r.X1 - r.X0;
                int nProps = RR3DRng.Clamp(spanW / 6, 1, 5);

                for (int kk = 0; kk < nProps; kk++)
                {
                    int px = RR3DRng.Clamp(
                        r.X0 + 2 + (int)Math.Floor(((kk + 0.5) / nProps) * Math.Max(1, spanW - 4)) + rnd.Int(-1, 1),
                        r.X0 + 2, Math.Max(r.X0 + 2, r.X1 - 2));
                    string key = r.Z + ":" + px + ":" + yStand;
                    if (used.Contains(key) || IsPortalNear(r.Z, px, yStand) || !CanStandProp(g, px, yStand)) continue;
                    dress.Props.Add(new RR3DProp { Id = rnd.Pick(kit), Z = r.Z, X = px, Y = yStand, RoomId = r.Id, Role = r.Role });
                    used.Add(key);
                }

                if (!r.Exterior && !r.Secret && spanW >= 10)
                {
                    int lx = (r.X0 + r.X1) / 2;
                    int ly = r.YTop + 1;
                    if (!g.IsSolid(lx, ly) && g.IsSolid(lx, ly - 1))
                    {
                        // Not `lamp`: PFE has no lamp object. A light is an *attribute* (`light="1"`) on a
                        // real object — AS3 `Box.as:377` reads `xml.@light`, and the renderer refuses to
                        // infer one from an id containing "light"/"lamp". Across the authored rooms the
                        // most common carrier is `knop2` (a ceiling panel), which is what this emits.
                        dress.Lights.Add(new RR3DProp { Id = "knop2", Z = r.Z, X = lx, Y = ly, RoomId = r.Id });
                    }
                }

                // Wall decoration on the room's back wall. The host draws these behind the play plane, so
                // the only placement rule is "inside the span, on the wall row".
                string[] backs = BackKits.TryGetValue(biome, out string[] bk) ? bk : BackKits["mane"];
                int nBacks = RR3DRng.Clamp(spanW / 10, 1, 3);
                for (int bi = 0; bi < nBacks; bi++)
                {
                    int step = Math.Max(1, (spanW - 4) / Math.Max(1, nBacks));
                    int bx = RR3DRng.Clamp(r.X0 + 2 + bi * step, r.X0 + 1, Math.Max(r.X0 + 1, r.X1 - 1));
                    dress.Backs.Add(new RR3DProp
                    {
                        Id = rnd.Pick(backs), Z = r.Z, X = bx, Y = r.YTop, RoomId = r.Id
                    });
                }

                if (r.Id != ctx.EntryId && !r.Secret && r.Role != "stairwell" && r.Role != "balcony" && spanW >= 11)
                {
                    double pEnemy = 0.35 + r.Z * 0.18 + (r.Privacy == "restricted" ? 0.35 : 0.0);
                    if (rnd.Next() < pEnemy)
                    {
                        int ex = RR3DRng.Clamp((r.X0 + r.X1) / 2 + rnd.Int(-2, 2), r.X0 + 2, Math.Max(r.X0 + 2, r.X1 - 2));
                        string key = r.Z + ":" + ex + ":" + yStand;
                        if (!used.Contains(key) && !IsPortalNear(r.Z, ex, yStand) && CanStandProp(g, ex, yStand))
                        {
                            string[] pool = BiomeEnemies.TryGetValue(biome, out string[] bp) ? bp : BiomeEnemies["mane"];
                            dress.Enemies.Add(new RR3DProp
                            {
                                Id = rnd.Pick(pool), Z = r.Z, X = ex, Y = yStand,
                                RoomId = r.Id, Tier = 1 + r.Z
                            });
                            used.Add(key);
                        }
                    }

                    if ((r.Id == ctx.ObjectiveId || r.Privacy == "restricted") && spanW >= 14)
                    {
                        int tx = RR3DRng.Clamp(r.X1 - 3, r.X0 + 3, Math.Max(r.X0 + 3, r.X1 - 2));
                        string key = r.Z + ":" + tx + ":" + yStand;
                        if (!used.Contains(key) && !IsPortalNear(r.Z, tx, yStand) && CanStandProp(g, tx, yStand))
                        {
                            dress.Turrets.Add(new RR3DProp { Id = "turret", Z = r.Z, X = tx, Y = yStand, RoomId = r.Id });
                            used.Add(key);
                        }
                    }
                }
            }

            return dress;
        }
    }
}
