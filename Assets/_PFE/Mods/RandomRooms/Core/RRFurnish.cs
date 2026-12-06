using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core
{
    public class FurnishObject
    {
        public string id;
        public int x;
        public int y;
        public string fixture; // "door", "hatch", "window", or null
    }

    public class BackDecoration
    {
        public string id;
        public int x;
        public int y;
    }

    public class CoverageInfo
    {
        public int region;
        public string role;
        public int groups;
        public int target;
    }

    internal class FurnishKitGroup
    {
        public int w;
        public int h;
        public List<(string id, int x, int y)> obj = new();
        public List<(string id, int x, int y)> back = new();
    }

    /// <summary>
    /// Semantic furniture kits and background scenery placement.
    /// Pure C#, zero UnityEngine references.
    /// </summary>
    public class RRFurnish
    {
        public List<FurnishObject> objects = new();
        public List<BackDecoration> backs = new();
        public List<CoverageInfo> coverage = new();
        private readonly RRArchitecture plan;
        private readonly Func<double> rnd;
        private readonly HashSet<(int y, int x)> occupied = new();
        private readonly HashSet<(int f, int x)> backUsed = new();
        private readonly HashSet<(int y, int x)> backCells = new();
        private readonly HashSet<(int y, int x)> fixtureCells = new();

        public static readonly Dictionary<string, int[]> OBJECTS = new()
        {
            { "table", new[] { 2, 1, 0 } }, { "table1", new[] { 2, 1, 0 } }, { "table2", new[] { 2, 1, 0 } }, { "filecab", new[] { 1, 2, 0 } },
            { "bookcase", new[] { 2, 3, 0 } }, { "locker", new[] { 2, 3, 0 } }, { "couch", new[] { 2, 1, 0 } }, { "bed", new[] { 4, 1, 0 } },
            { "mcrate1", new[] { 2, 2, 0 } }, { "box", new[] { 2, 2, 0 } }, { "bigbox", new[] { 3, 2, 0 } }, { "instr1", new[] { 2, 2, 0 } },
            { "bigmed", new[] { 2, 3, 0 } }, { "medbox", new[] { 1, 1, 1 } }, { "wcup", new[] { 1, 1, 1 } }, { "wallcab", new[] { 1, 1, 1 } },
            { "cup", new[] { 2, 2, 0 } }, { "ccup", new[] { 1, 1, 0 } }, { "tap", new[] { 1, 2, 0 } }, { "fridge", new[] { 1, 2, 0 } }, { "trash", new[] { 1, 1, 0 } },
            { "woodbox", new[] { 2, 2, 0 } }, { "mcrate2", new[] { 2, 2, 0 } }, { "tumba1", new[] { 1, 1, 0 } }, { "tumba2", new[] { 1, 1, 0 } }
        };

        // Actual rendered tile footprints (Ceil(px / 40)) verified against RoomBackgroundLookup.asset.
        public static readonly Dictionary<string, int[]> BACKS = new()
        {
            { "stwindow", new[] { 4, 2 } }, { "bwindow", new[] { 4, 2 } }, { "stlight3", new[] { 2, 1 } }, { "stlight4", new[] { 2, 1 } },
            { "light2", new[] { 2, 1 } }, { "light3", new[] { 2, 1 } }, { "light4", new[] { 2, 1 } }, { "wires1", new[] { 1, 2 } }, { "wires2", new[] { 1, 2 } },
            { "pult", new[] { 2, 1 } }, { "monitor", new[] { 2, 1 } }, { "zavod2", new[] { 4, 3 } }, { "pipe3", new[] { 2, 1 } }, { "pipe4", new[] { 1, 2 } },
            { "potek", new[] { 10, 2 } }, { "vent", new[] { 2, 2 } }, { "bvent", new[] { 5, 2 } }, { "depot", new[] { 2, 3 } }, { "storage", new[] { 4, 3 } },
            { "electro", new[] { 3, 4 } }, { "clock", new[] { 2, 2 } }, { "poster", new[] { 2, 2 } }, { "stillage", new[] { 3, 3 } },
            { "fwindow", new[] { 7, 6 } }, { "stabledoor", new[] { 3, 3 } }, { "stlight1", new[] { 1, 1 } }, { "light1", new[] { 1, 1 } },
            { "konstr", new[] { 1, 4 } }, { "vkonstr", new[] { 2, 3 } }, { "hkonstr", new[] { 6, 3 } }, { "railing", new[] { 4, 1 } },
            { "pipe1", new[] { 10, 2 } }, { "pipe2", new[] { 12, 3 } }, { "pipes", new[] { 3, 3 } }, { "stok", new[] { 3, 4 } }, { "stok2", new[] { 2, 3 } },
            { "plesen", new[] { 10, 2 } }, { "moss", new[] { 10, 2 } }, { "zavod1", new[] { 5, 4 } }, { "fuse", new[] { 4, 3 } },
            { "heap1", new[] { 6, 4 } }, { "heap2", new[] { 6, 3 } }, { "heap3", new[] { 3, 2 } }, { "swindow", new[] { 2, 2 } }, { "hole", new[] { 14, 13 } }
        };

        // Extra downward visual bleed in tiles caused by negative Y pixelOffset in RoomBackgroundLookup.asset
        // (konstr: -89 px => 3 tiles, pipe2: -40 px => 1 tile).
        private static int BackDownBleed(string id)
        {
            if (id == "konstr") return 3;
            if (id == "pipe2") return 1;
            return 0;
        }

        private static bool IsCeilingMount(string id)
        {
            return id == "light1" || id == "light2" || id == "light3" || id == "light4" ||
                   id == "stlight1" || id == "stlight3" || id == "stlight4" || id == "hkonstr";
        }

        private static bool IsFloorMount(string id)
        {
            return id == "stabledoor" || id == "zavod1" || id == "zavod2" || id == "storage" ||
                   id == "depot" || id == "stillage" || id == "electro" || id == "fuse" ||
                   id == "heap1" || id == "heap2" || id == "heap3" || id == "railing";
        }

        private static bool NeedsBackingWall(string id)
        {
            return !IsFloorMount(id) && id != "konstr" && id != "vkonstr" && id != "hkonstr";
        }

        public RRFurnish(RRArchitecture p, Func<double> random)
        {
            plan = p;
            rnd = random;
        }

        private FurnishKitGroup Group(int w, int h, (string id, int x, int y)[] obj, (string id, int x, int y)[] back)
        {
            var g = new FurnishKitGroup { w = w, h = h };
            if (obj != null) g.obj.AddRange(obj);
            if (back != null) g.back.AddRange(back);
            return g;
        }

        private FurnishKitGroup Kit(string role, bool compact = false)
        {
            string theme = plan.theme;
            string light = plan.scene.light;

            if (role == "street" || role == "roof")
            {
                return compact ? Group(3, 2, Array.Empty<(string, int, int)>(), new[] { ("heap3", 0, -1) }) :
                    Group(7, 3, Array.Empty<(string, int, int)>(), new[] { ("heap3", 0, -1), ("railing", 3, 0) });
            }

            if (theme == "sewer")
            {
                if (role == "canal" || role == "canal_walk")
                {
                    return Group(3, 3, Array.Empty<(string, int, int)>(), new[] { ("light1", 0, -3), ("pipe4", 2, -2) });
                }
                if (compact)
                {
                    return role == "store" ? Group(2, 3, new[] { ("locker", 0, 0) }, Array.Empty<(string, int, int)>()) :
                        Group(2, 2, new[] { ("instr1", 0, 0) }, new[] { ("vent", 0, -3) });
                }
                if (role == "control")
                {
                    return Group(7, 4, new[] { ("instr1", 0, 0), ("table1", 3, 0) },
                        new[] { ("pult", 3, -2), ("pipe4", 6, -3), ("pipe4", 6, -1), ("light1", 2, -4) });
                }
                if (role == "store")
                {
                    return Group(6, 4, new[] { ("locker", 0, 0), ("mcrate2", 4, 0) },
                        new[] { ("storage", 2, -2), ("light1", 3, -4) });
                }
                return Group(6, 4, new[] { ("table1", 0, 0), ("instr1", 4, 0) },
                    new[] { ("pipe4", 3, -3), ("pipe4", 3, -1), ("vent", 0, -3), ("light1", 5, -4) });
            }

            if (compact)
            {
                if (role == "living")
                {
                    return theme == "stable" && rnd() < 0.7 ?
                        Group(4, 1, new[] { ("bed", 0, 0) }, Array.Empty<(string, int, int)>()) :
                        Group(3, 1, new[] { ("couch", 0, 0), (theme == "stable" ? "tumba2" : "tumba1", 2, 0) }, Array.Empty<(string, int, int)>());
                }
                if (role == "office")
                {
                    return Group(3, 2, new[] { (theme == "stable" ? "table2" : "table", 0, 0), ("filecab", 2, 0) }, new[] { ("clock", 0, -3) });
                }
                if (role == "kitchen")
                {
                    return Group(3, 2, new[] { ("ccup", 0, 0), ("tap", 1, 0), ("fridge", 2, 0) }, new[] { ("vent", 1, -3) });
                }
                if (role == "medical")
                {
                    return Group(2, 3, new[] { ("bigmed", 0, 0) }, Array.Empty<(string, int, int)>());
                }
                if (role == "control")
                {
                    return Group(2, 2, new[] { ("table1", 0, 0) }, new[] { ("monitor", 0, -2), ("pult", 0, -1) });
                }
                if (role == "hall" || role == "corridor")
                {
                    return Group(2, 1, new[] { ("couch", 0, 0) }, Array.Empty<(string, int, int)>());
                }
                string small = role == "service" || role == "workshop" ? "instr1" :
                    (theme == "stable" ? "mcrate1" : (theme == "plant" ? "woodbox" : "mcrate2"));
                return Group(2, 2, new[] { (small, 0, 0) }, Array.Empty<(string, int, int)>());
            }

            if (role == "office")
            {
                if (theme == "stable")
                {
                    return Group(7, 4, new[] { ("table2", 1, 0), ("filecab", 4, 0), ("filecab", 5, 0) },
                        new[] { ("stwindow", 0, -3), ("wires1", 6, -3), ("wires1", 6, -1), ("stlight4", 1, -4) });
                }
                if (rnd() < 0.5)
                {
                    return Group(7, 4, new[] { ("table", 1, 0), ("filecab", 4, 0), ("filecab", 5, 0) },
                        new[] { ("bwindow", 0, -3), ("clock", 5, -3), (light, 2, -4) });
                }
                return Group(7, 4, new[] { ("bookcase", 0, 0), ("table", 3, 0), ("trash", 6, 0) },
                    new[] { ("poster", 3, -3), (light, 4, -4) });
            }

            if (role == "living")
            {
                if (theme == "stable")
                {
                    return rnd() < 0.65 ?
                        Group(7, 4, new[] { ("bed", 0, 0), ("tumba2", 4, 0), ("cup", 5, 0) }, new[] { ("stwindow", 1, -3), ("stlight3", 4, -4) }) :
                        Group(7, 4, new[] { ("couch", 0, 0), ("table2", 3, 0), ("tumba2", 6, 0) }, new[] { ("stwindow", 0, -3), ("stlight3", 4, -4) });
                }
                if (rnd() < 0.55)
                {
                    return Group(8, 3, new[] { ("couch", 0, 0), ("table1", 3, 0), ("cup", 6, 0) },
                        new[] { ("poster", 0, -3), (light, 4, -3) });
                }
                return Group(6, 4, new[] { ("table1", 0, 0), ("ccup", 2, 0), ("tap", 3, 0), ("fridge", 5, 0), ("wcup", 2, -3), ("wcup", 3, -3) },
                    new[] { (light, 0, -4) });
            }

            if (role == "kitchen")
            {
                return Group(7, 4, new[] { (theme == "stable" ? "table2" : "table1", 0, 0), ("ccup", 3, 0), ("tap", 4, 0), ("fridge", 6, 0), ("wcup", 3, -3), ("wcup", 4, -3) },
                    new[] { (light, 0, -4) });
            }

            if (role == "workshop" || role == "control" || role == "service")
            {
                if (theme == "plant" && role == "workshop")
                {
                    return Group(9, 5, new[] { ("instr1", 5, 0), ("box", 7, 0) },
                        new[] { ("zavod1", 0, -3), ("pult", 5, -2), ("light4", 3, -5) });
                }
                if (role == "control")
                {
                    return Group(8, 4, new[] { ("bigbox", 0, 0) },
                        new[] { ("electro", 0, -3), ("pult", 3, -1), ("monitor", 3, -2), ("monitor", 3, -3), ("electro", 5, -3), (light, 3, -4) });
                }
                return Group(7, 4, new[] { ("table1", 0, 0), ("instr1", 4, 0) },
                    new[] { ("vent", 1, -3), ("pipe4", 6, -3), ("pipe4", 6, -1), (light, 2, -4) });
            }

            if (role == "medical")
            {
                return Group(7, 4, new[] { ("table", 0, 0), ("bigmed", 4, 0), ("medbox", 2, -2) },
                    new[] { ("vent", 0, -3), ("pipe4", 6, -3), ("pipe4", 6, -1), (light, 2, -4) });
            }

            if (role == "hall" || role == "corridor")
            {
                return theme == "stable" ?
                    Group(6, 4, new[] { ("couch", 0, 0), ("tumba2", 4, 0) }, new[] { ("stwindow", 0, -3), (light, 3, -4) }) :
                    Group(5, 3, new[] { ("trash", 3, 0) }, new[] { (light, 1, -3) });
            }

            int count = 2 + (int)(rnd() * 2);
            var oList = new List<(string, int, int)>();
            var bList = new List<(string, int, int)>();
            for (int i = 0; i < count; i++)
            {
                oList.Add((theme == "stable" ? "mcrate1" : (theme == "plant" ? "woodbox" : "mcrate2"), i * 3, 0));
                bList.Add((theme == "mane" ? "stillage" : "depot", i * 3, -2));
            }
            bList.Add((light, 1, -4));
            return Group(count * 3, 4, oList.ToArray(), bList.ToArray());
        }

        private bool FitsObject(string id, int x, int y, HashSet<(int, int)> extra = null)
        {
            if (!OBJECTS.TryGetValue(id, out var d)) return false;
            for (int yy = y - d[1] + 1; yy <= y; yy++)
            {
                for (int xx = x; xx < x + d[0]; xx++)
                {
                    if (plan.Solid(xx, yy) || plan.reserved.Contains((yy, xx)) || occupied.Contains((yy, xx)) ||
                        (extra != null && extra.Contains((yy, xx))))
                    {
                        return false;
                    }
                    string code = plan.grid[yy, xx];
                    if (code.Contains("-") || code.Contains("А") || code.Contains("В") || code.Contains("Г")) return false;
                }
            }

            if (d[2] == 0)
            {
                for (int xx = x; xx < x + d[0]; xx++)
                {
                    if (!plan.Support(xx, y)) return false;
                }
            }
            return true;
        }

        private void Mark(string id, int x, int y, HashSet<(int, int)> dst)
        {
            if (!OBJECTS.TryGetValue(id, out var d)) return;
            for (int yy = y - d[1] + 1; yy <= y; yy++)
            {
                for (int xx = x; xx < x + d[0]; xx++)
                {
                    dst.Add((yy, xx));
                }
            }
        }

        private bool HasBackingWall(PartitionRegion r)
        {
            if (r == null) return plan.sceneForm != "rooftops";
            if (r.role == "roof" || r.role == "street") return false;
            if (plan.theme == "mane" && plan.sceneForm == "rooftops") return false;
            return true;
        }

        private bool FitsBack(string id, int x, int y, PartitionRegion r)
        {
            if (!BACKS.TryGetValue(id, out var d)) return false;
            int w = d[0];
            int h = d[1];
            int bleed = BackDownBleed(id);
            int yEnd = y + h - 1 + bleed;

            if (r != null)
            {
                if (x < r.x0 || y < r.top || x + w - 1 > r.x1 || yEnd > r.floor) return false;
            }
            else
            {
                if (x < 1 || y < 1 || x + w - 1 > plan.W - 2 || yEnd > plan.H - 2) return false;
            }

            if (NeedsBackingWall(id) && !HasBackingWall(r)) return false;

            // Ceiling lights and ceiling beams must sit directly under a solid ceiling slab (not in mid-air or over a top shaft).
            if (IsCeilingMount(id))
            {
                for (int xx = x; xx < x + w; xx++)
                {
                    if (!plan.Solid(xx, y - 1)) return false;
                }
            }

            // Floor-standing decorations must stand on continuous floor support (never floating over ladder shafts or holes).
            if (IsFloorMount(id))
            {
                int floorRow = y + h - 1;
                for (int xx = x; xx < x + w; xx++)
                {
                    if (!plan.Support(xx, floorRow)) return false;
                }
            }

            for (int yy = y; yy <= yEnd; yy++)
            {
                for (int xx = x; xx < x + w; xx++)
                {
                    if (plan.Solid(xx, yy) || backCells.Contains((yy, xx)) || fixtureCells.Contains((yy, xx)))
                    {
                        return false;
                    }
                    string code = plan.grid[yy, xx];
                    if (code.Contains("А") || code.Contains("В") || code.Contains("Г")) return false;
                }
            }
            return true;
        }

        private void MarkBack(string id, int x, int y)
        {
            if (!BACKS.TryGetValue(id, out var d)) return;
            int yEnd = y + d[1] - 1 + BackDownBleed(id);
            for (int yy = y; yy <= yEnd; yy++)
            {
                for (int xx = x; xx < x + d[0]; xx++)
                {
                    backCells.Add((yy, xx));
                }
            }
        }

        private bool Facility(string id, int x, int y, PartitionRegion r)
        {
            if (!FitsBack(id, x, y, r)) return false;
            backs.Add(new BackDecoration { id = id, x = x, y = y });
            MarkBack(id, x, y);
            return true;
        }

        private void Facilities()
        {
            foreach (var r in plan.regions)
            {
                // Skip galleries and canal_walk sub-regions (id < 0): they sit inside their parent region,
                // which already receives its facilities pass.
                if (r.id < 0 || r.role == "shaft") continue;

                int h = r.floor - r.top + 1;
                int w = r.x1 - r.x0 + 1;

                if (plan.theme == "sewer")
                {
                    if (r.role == "canal" || r.role == "service")
                    {
                        for (int x = r.x0; x < r.x1; x += 2)
                        {
                            Facility("pipe3", x, r.top + 1, r);
                            if (h >= 8) Facility("pipe3", x, r.top + 2, r);
                        }
                        for (int y = r.top + 3; y < r.floor; y += 2) Facility("pipe4", r.x0 + 1, y, r);
                        for (int x = r.x0; x + 9 <= r.x1; x += 10) Facility(rnd() < 0.5 ? "potek" : "plesen", x, r.floor - 3, r);
                        if (w >= 12 && h >= 9)
                        {
                            for (int x = r.x0 + 1; x + 9 <= r.x1; x += 10) Facility("pipe1", x, r.top + 4, r);
                        }
                        if (r.role == "canal")
                        {
                            foreach (var basin in plan.pools)
                            {
                                if (basin.x0 < r.x0 || basin.x1 > r.x1 || basin.bottom != r.floor) continue;
                                Facility("stok", basin.x0, basin.top - 3, r);
                                if (basin.x1 - basin.x0 > 13) Facility("stok2", basin.x1 - 2, basin.top - 2, r);
                                for (int x = basin.x0; x + 3 <= basin.x1; x += 4) Facility("railing", x, basin.deck - 1, r);
                                for (int x = r.x0; x + 9 <= r.x1; x += 10) Facility("moss", x, basin.top - 1, r);
                            }
                        }
                    }
                    Facility("light1", r.x0 + w / 2, r.top, r);
                }
                else if (plan.theme == "plant")
                {
                    if (r.role == "workshop" || r.role == "warehouse")
                    {
                        if (h >= 9) for (int x = r.x0 + 2; x + 6 <= r.x1; x += 9) Facility("fwindow", x, r.top + 1, r);
                        for (int x = r.x0; x <= r.x1; x += Math.Max(12, w - 1))
                        {
                            // konstr has -89px (-2.225 tile) downward offset, so only place when y+6 <= r.floor.
                            for (int y = r.top; y + 6 <= r.floor; y += 4) Facility("konstr", x, y, r);
                        }
                        for (int x = r.x0; x + 5 <= r.x1; x += 6) Facility("hkonstr", x, r.top, r);
                        for (int x = r.x0 + 2; x + 4 <= r.x1; x += plan.modern ? 6 + (int)(rnd() * 5) : 7)
                        {
                            string id = r.role == "warehouse" ? "storage" : "zavod1";
                            int decH = BACKS[id][1];
                            Facility(id, x, r.floor - decH + 1, r);
                        }
                    }
                    Facility("light4", r.x0 + w / 2 - 1, r.top, r);
                }
                else if (plan.theme == "stable")
                {
                    for (int y = r.top; y + 6 <= r.floor; y += 4) Facility("konstr", r.x0, y, r);
                    if (h >= 5 && w >= 7 && r.role != "control") Facility("stabledoor", r.x1 - 3, r.floor - 2, r);
                    if (r.role == "hall")
                    {
                        for (int x = r.x0 + 2; x + 3 <= r.x1; x += 7) Facility("stwindow", x, r.top + 2, r);
                        for (int x = r.x0 + 2; x + 2 <= r.x1; x += 8) Facility("stabledoor", x, r.floor - 2, r);
                    }
                    Facility("stlight4", r.x0 + w / 2 - 1, r.top, r);
                }
                else
                {
                    if (r.role == "street" || r.role == "roof")
                    {
                        for (int x = r.x0 + 1; x + 3 <= r.x1; x += 7) Facility("railing", x, r.floor, r);
                        if (w >= 8) Facility("heap2", r.x0 + 1, r.floor - 2, r);
                    }
                    else
                    {
                        // swindow is 2x2: require at least 1 row of clearance above the floor (h >= 5) so it never sits on the floor slab.
                        if (h >= 5)
                        {
                            for (int x = r.x0 + 2; x + 1 <= r.x1; x += 5) Facility("swindow", x, r.top + 2, r);
                        }
                        if (w >= 14 && h >= 13) Facility("hole", r.x0, r.top, r);
                        Facility("heap3", r.x1 - 2, r.floor - 1, r);
                        Facility("light3", r.x0 + w / 2 - 1, r.top, r);
                    }
                }
            }
        }

        private bool Place(FurnishKitGroup g, int x, int f, PartitionRegion r)
        {
            var extra = new HashSet<(int, int)>();
            var objList = new List<(string id, int x, int y)>(g.obj);
            var backList = new List<(string id, int x, int y)>(g.back);

            if (plan.modern && rnd() < 0.5)
            {
                for (int i = 0; i < objList.Count; i++)
                {
                    var a = objList[i];
                    objList[i] = (a.id, g.w - OBJECTS[a.id][0] - a.x, a.y);
                }
                for (int i = 0; i < backList.Count; i++)
                {
                    var a = backList[i];
                    backList[i] = (a.id, g.w - BACKS[a.id][0] - a.x, a.y);
                }
            }

            foreach (var a in objList)
            {
                if (!FitsObject(a.id, x + a.x, f + a.y, extra)) return false;
                Mark(a.id, x + a.x, f + a.y, extra);
            }

            for (int ix = x; ix < x + g.w; ix++)
            {
                if (backUsed.Contains((f, ix))) return false;
            }
            for (int ix = x; ix < x + g.w; ix++)
            {
                backUsed.Add((f, ix));
            }

            foreach (var a in objList)
            {
                objects.Add(new FurnishObject { id = a.id, x = x + a.x, y = f + a.y });
                Mark(a.id, x + a.x, f + a.y, occupied);
            }

            foreach (var a in backList)
            {
                int bx = x + a.x;
                // Anchor ceiling lights to the actual room ceiling (r.top) instead of floor - 3..5 so they never float in tall rooms.
                int by = IsCeilingMount(a.id) && r != null ? r.top : (f + a.y);
                if (FitsBack(a.id, bx, by, r))
                {
                    backs.Add(new BackDecoration { id = a.id, x = bx, y = by });
                    MarkBack(a.id, bx, by);
                }
            }

            return true;
        }

        private void CollectFixtureCells()
        {
            fixtureCells.Clear();
            foreach (var d in plan.doors)
            {
                int h = d.id == "stdoor" || d.id == "door3" ? 3 : 2;
                for (int y = d.y - h + 1; y <= d.y; y++) fixtureCells.Add((y, d.x));
            }
            foreach (var h in plan.hatches)
            {
                fixtureCells.Add((h.y, h.x));
                fixtureCells.Add((h.y, h.x + 1));
            }
            foreach (var w in plan.windows)
            {
                fixtureCells.Add((w.y - 1, w.x));
                fixtureCells.Add((w.y, w.x));
            }
            for (int slot = 0; slot < 22; slot++)
            {
                if (plan.ports[slot] >= 2)
                {
                    PortRect b = RRPorts.Rect(slot, plan.ports[slot], plan.W, plan.H);
                    for (int y = b.y0; y <= b.y1; y++)
                    {
                        for (int x = b.x0; x <= b.x1; x++)
                        {
                            fixtureCells.Add((y, x));
                        }
                    }
                }
            }
        }

        public void Build()
        {
            CollectFixtureCells();

            objects.Add(new FurnishObject { id = "player", x = plan.spawn.x, y = plan.spawn.y });

            foreach (var d in plan.doors)
            {
                objects.Add(new FurnishObject { id = d.id, x = d.x, y = d.y, fixture = "door" });
            }
            foreach (var d in plan.hatches)
            {
                objects.Add(new FurnishObject { id = d.id, x = d.x, y = d.y, fixture = "hatch" });
            }
            foreach (var d in plan.windows)
            {
                objects.Add(new FurnishObject { id = d.id, x = d.x, y = d.y, fixture = "window" });
            }

            foreach (var r in plan.regions)
            {
                if (r.role == "shaft") continue;
                int width = r.x1 - r.x0 + 1;
                // One kit per ~15 tiles of frontage, floor 3 for anything past the authored 26-tile
                // threshold (which is where the authored rule stops counting) and a ceiling of 8 so a
                // 200-tile-wide hall does not ask for fourteen kits it cannot place. At the authored
                // widths this reproduces the old 1 / 2 / 3 exactly.
                int groups = width > 26
                    ? Math.Min(8, Math.Max(3, (int)Math.Round(width / 15.0)))
                    : (width > 11 ? 2 : 1);
                if (plan.modern && width > 11) groups = Math.Max(1, groups + (rnd() < 0.4 ? -1 : 0));

                int placedGroups = 0;
                for (int n = 0; n < groups; n++)
                {
                    bool placed = false;
                    for (int trial = 0; trial < 24 && !placed; trial++)
                    {
                        var g = Kit(r.role);
                        if (g.w > width || g.h > r.floor - r.top) continue;
                        int x = r.x0 + (int)(rnd() * (width - g.w + 1));
                        placed = Place(g, x, r.floor, r);
                    }

                    if (!placed && width >= 3)
                    {
                        for (int variant = 0; variant < 2 && !placed; variant++)
                        {
                            var g = Kit(r.role, true);
                            if (g.w > width || g.h > r.floor - r.top) continue;
                            int slots = width - g.w + 1;
                            int start = (int)(rnd() * slots);
                            for (int trial = 0; trial < slots && !placed; trial++)
                            {
                                placed = Place(g, r.x0 + (start + trial) % slots, r.floor, r);
                            }
                        }
                    }

                    if (placed) placedGroups++;
                }

                coverage.Add(new CoverageInfo { region = r.id, role = r.role, groups = placedGroups, target = groups });
            }

            Facilities();
        }
    }
}
