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
            { "table", new[] { 2, 1, 0 } }, { "table1", new[] { 2, 1, 0 } }, { "table2", new[] { 2, 1, 0 } },
            { "table4", new[] { 2, 1, 0 } }, { "longtable", new[] { 2, 1, 0 } }, { "barst", new[] { 3, 1, 0 } },
            { "filecab", new[] { 1, 2, 0 } }, { "bookcase", new[] { 2, 3, 0 } }, { "locker", new[] { 2, 3, 0 } },
            { "couch", new[] { 2, 1, 0 } }, { "bed", new[] { 4, 1, 0 } },
            { "mcrate1", new[] { 2, 2, 0 } }, { "mcrate2", new[] { 2, 2, 0 } }, { "mcrate3", new[] { 2, 2, 0 } },
            { "mcrate4", new[] { 2, 2, 0 } }, { "mcrate5", new[] { 3, 3, 0 } },
            { "box", new[] { 2, 2, 0 } }, { "bigbox", new[] { 3, 2, 0 } }, { "bigbox2", new[] { 3, 3, 0 } },
            { "woodbox", new[] { 2, 2, 0 } }, { "instr1", new[] { 2, 2, 0 } }, { "generat", new[] { 6, 4, 0 } },
            { "bigmed", new[] { 2, 3, 0 } }, { "medbox", new[] { 1, 1, 1 } }, { "wcup", new[] { 1, 1, 1 } },
            { "wallcab", new[] { 1, 1, 1 } }, { "niche1", new[] { 2, 2, 1 } },
            { "cup", new[] { 2, 2, 0 } }, { "ccup", new[] { 1, 1, 0 } }, { "tap", new[] { 1, 2, 0 } },
            { "fridge", new[] { 1, 2, 0 } }, { "trash", new[] { 1, 1, 0 } },
            { "tumba1", new[] { 1, 1, 0 } }, { "tumba2", new[] { 1, 1, 0 } }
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
            { "heap1", new[] { 6, 4 } }, { "heap2", new[] { 6, 3 } }, { "heap3", new[] { 3, 2 } }, { "swindow", new[] { 2, 2 } }, { "hole", new[] { 14, 13 } },
            // Medical / Labs
            { "oper", new[] { 3, 3 } }, { "lab", new[] { 3, 3 } }, { "kolb", new[] { 2, 3 } }, { "cot", new[] { 3, 3 } },
            { "med", new[] { 2, 2 } }, { "bio", new[] { 2, 2 } }, { "schem", new[] { 3, 3 } },
            // Control / Tech / Power
            { "generator", new[] { 5, 4 } }, { "server", new[] { 2, 4 } }, { "komp", new[] { 2, 4 } }, { "monitor2", new[] { 4, 3 } },
            { "pult2", new[] { 1, 2 } }, { "chert", new[] { 4, 4 } }, { "vpipes", new[] { 8, 2 } }, { "pipes2", new[] { 4, 4 } },
            // Living / Offices / Commercial / Architecture
            { "dresser", new[] { 2, 3 } }, { "books", new[] { 2, 2 } }, { "unitaz", new[] { 1, 2 } }, { "unitazm", new[] { 1, 2 } },
            { "shower", new[] { 2, 3 } }, { "rak", new[] { 1, 2 } }, { "vitrina", new[] { 2, 3 } }, { "bar", new[] { 4, 2 } },
            { "signboard", new[] { 2, 2 } }, { "awningl", new[] { 2, 2 } }, { "awningr", new[] { 2, 2 } }, { "zhaluzi", new[] { 5, 3 } },
            { "banner", new[] { 2, 3 } }, { "bannerl", new[] { 2, 3 } }, { "stbanner", new[] { 3, 10 } },
            { "paint", new[] { 2, 2 } }, { "vase", new[] { 2, 2 } }, { "draw", new[] { 3, 2 } },
            { "karniz1", new[] { 6, 1 } }, { "karniz2", new[] { 4, 1 } }, { "karniz3", new[] { 6, 1 } },
            { "arc", new[] { 6, 4 } }, { "kolonna", new[] { 2, 8 } },
            // Decay / Storytelling / Horror
            { "web1tl", new[] { 3, 3 } }, { "web1tr", new[] { 3, 3 } }, { "web1bl", new[] { 3, 3 } }, { "web1br", new[] { 3, 3 } },
            { "blood1", new[] { 5, 3 } }, { "blood2", new[] { 2, 3 } }, { "remains1", new[] { 13, 9 } }, { "remains2", new[] { 9, 7 } },
            { "skel", new[] { 4, 2 } }, { "chains", new[] { 5, 3 } }, { "musor1", new[] { 8, 1 } }, { "musor2", new[] { 8, 1 } },
            { "hole1", new[] { 13, 11 } }, { "hole2", new[] { 13, 12 } }, { "hole3", new[] { 13, 12 } },
            { "hole4", new[] { 10, 12 } }, { "hole5", new[] { 13, 12 } }, { "chole", new[] { 12, 9 } },
            { "rad", new[] { 2, 2 } }, { "rgraff", new[] { 4, 3 } }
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
                   id == "stlight1" || id == "stlight3" || id == "stlight4" || id == "hkonstr" ||
                   id == "chains" || id == "karniz1" || id == "karniz2" || id == "karniz3" ||
                   id == "arc" || id == "stbanner" || id == "web1tl" || id == "web1tr";
        }

        private static bool IsFloorMount(string id)
        {
            return id == "stabledoor" || id == "zavod1" || id == "zavod2" || id == "storage" ||
                   id == "depot" || id == "stillage" || id == "electro" || id == "fuse" ||
                   id == "heap1" || id == "heap2" || id == "heap3" || id == "railing" ||
                   id == "oper" || id == "lab" || id == "kolb" || id == "cot" ||
                   id == "generator" || id == "server" || id == "komp" || id == "dresser" ||
                   id == "unitaz" || id == "unitazm" || id == "shower" || id == "rak" ||
                   id == "vitrina" || id == "bar" || id == "vase" || id == "kolonna" ||
                   id == "web1bl" || id == "web1br" || id == "blood1" || id == "blood2" ||
                   id == "remains1" || id == "remains2" || id == "skel" ||
                   id == "musor1" || id == "musor2";
        }

        private static bool NeedsLeftWall(string id)
        {
            return id == "web1tl" || id == "web1bl";
        }

        private static bool NeedsRightWall(string id)
        {
            return id == "web1tr" || id == "web1br";
        }

        private static bool NeedsBackingWall(string id)
        {
            return !IsFloorMount(id) && id != "konstr" && id != "vkonstr" && id != "hkonstr";
        }

        private static string MirrorBackId(string id)
        {
            switch (id)
            {
                case "awningl": return "awningr";
                case "awningr": return "awningl";
                case "banner": return "bannerl";
                case "bannerl": return "banner";
                case "web1tl": return "web1tr";
                case "web1tr": return "web1tl";
                case "web1bl": return "web1br";
                case "web1br": return "web1bl";
                default: return id;
            }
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

        private string PickCrate(string theme)
        {
            double r = rnd();
            if (theme == "stable")
            {
                return r < 0.45 ? "mcrate1" : (r < 0.75 ? "mcrate3" : "mcrate4");
            }
            if (theme == "plant")
            {
                return r < 0.35 ? "woodbox" : (r < 0.65 ? "mcrate3" : (r < 0.85 ? "mcrate4" : "box"));
            }
            if (theme == "sewer")
            {
                return r < 0.45 ? "mcrate2" : (r < 0.75 ? "mcrate3" : "box");
            }
            return r < 0.4 ? "mcrate2" : (r < 0.7 ? "woodbox" : "mcrate3");
        }

        private string PickLargeCrate(string theme)
        {
            double r = rnd();
            if (theme == "plant" || theme == "stable")
            {
                return r < 0.4 ? "bigbox" : (r < 0.75 ? "mcrate5" : "bigbox2");
            }
            return r < 0.5 ? "bigbox" : "bigbox2";
        }

        private FurnishKitGroup Kit(string role, bool compact = false)
        {
            string theme = plan.theme;
            string light = plan.scene.light;

            if (role == "street" || role == "roof")
            {
                if (compact)
                {
                    return rnd() < 0.5 ?
                        Group(3, 2, Array.Empty<(string, int, int)>(), new[] { ("heap3", 0, -1) }) :
                        Group(4, 2, Array.Empty<(string, int, int)>(), new[] { ("skel", 0, -1) });
                }
                return rnd() < 0.55 ?
                    Group(7, 3, Array.Empty<(string, int, int)>(), new[] { ("heap3", 0, -1), ("railing", 3, 0) }) :
                    Group(8, 2, Array.Empty<(string, int, int)>(), new[] { (rnd() < 0.5 ? "musor1" : "musor2", 0, 0) });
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
                        Group(2, 2, new[] { ("instr1", 0, 0) }, new[] { (rnd() < 0.5 ? "vent" : "rad", 0, -3) });
                }
                if (role == "control")
                {
                    if (rnd() < 0.5)
                    {
                        return Group(8, 4, new[] { ("instr1", 0, 0), ("longtable", 5, 0) },
                            new[] { ("generator", 0, -3), ("pult2", 6, -2), ("light1", 3, -4) });
                    }
                    return Group(7, 4, new[] { ("instr1", 0, 0), ("table1", 3, 0) },
                        new[] { ("pult", 3, -2), ("pipe4", 6, -3), ("pipe4", 6, -1), ("light1", 2, -4) });
                }
                if (role == "store")
                {
                    return Group(6, 4, new[] { ("locker", 0, 0), (PickCrate(theme), 4, 0) },
                        new[] { ("storage", 2, -2), ("light1", 3, -4) });
                }
                if (rnd() < 0.45)
                {
                    return Group(7, 4, new[] { ("instr1", 0, 0), (PickCrate(theme), 5, 0) },
                        new[] { ("pipes2", 1, -3), ("rad", 5, -3), ("light1", 3, -4) });
                }
                return Group(6, 4, new[] { ("table1", 0, 0), ("instr1", 4, 0) },
                    new[] { ("pipe4", 3, -3), ("pipe4", 3, -1), ("vent", 0, -3), ("light1", 5, -4) });
            }

            if (compact)
            {
                if (role == "living")
                {
                    double r = rnd();
                    if (theme == "stable" && r < 0.5)
                    {
                        return Group(4, 1, new[] { ("bed", 0, 0) }, Array.Empty<(string, int, int)>());
                    }
                    if (r < 0.72)
                    {
                        return Group(3, 3, new[] { ("couch", 0, 0), (theme == "stable" ? "tumba2" : "tumba1", 2, 0) },
                            new[] { ("paint", 0, -2) });
                    }
                    return Group(3, 3, Array.Empty<(string, int, int)>(),
                        new[] { (theme == "stable" ? "unitaz" : "unitazm", 0, -1), ("rak", 2, -1) });
                }
                if (role == "office")
                {
                    return Group(3, 3, new[] { (theme == "stable" ? "table2" : (rnd() < 0.5 ? "table" : "table4"), 0, 0), ("filecab", 2, 0) },
                        new[] { (rnd() < 0.5 ? "clock" : "books", 0, -3) });
                }
                if (role == "kitchen")
                {
                    return Group(3, 2, new[] { ("ccup", 0, 0), ("tap", 1, 0), ("fridge", 2, 0) }, new[] { ("vent", 1, -3) });
                }
                if (role == "medical")
                {
                    return rnd() < 0.5 ?
                        Group(2, 3, new[] { ("bigmed", 0, 0) }, new[] { ("med", 0, -3) }) :
                        Group(3, 3, new[] { ("table4", 0, 0), ("medbox", 2, -2) }, new[] { ("bio", 0, -3) });
                }
                if (role == "control")
                {
                    return rnd() < 0.5 ?
                        Group(3, 4, new[] { ("table1", 0, 0) }, new[] { ("server", 0, -3), ("pult2", 2, -2) }) :
                        Group(2, 2, new[] { ("table1", 0, 0) }, new[] { ("monitor", 0, -2), ("pult", 0, -1) });
                }
                if (role == "hall" || role == "corridor")
                {
                    return rnd() < 0.5 ?
                        Group(2, 1, new[] { ("couch", 0, 0) }, Array.Empty<(string, int, int)>()) :
                        Group(2, 2, Array.Empty<(string, int, int)>(), new[] { ("vase", 0, -1) });
                }
                string small = role == "service" || role == "workshop" ? "instr1" : PickCrate(theme);
                return Group(2, 2, new[] { (small, 0, 0) }, Array.Empty<(string, int, int)>());
            }

            if (role == "office")
            {
                if (theme == "stable")
                {
                    return rnd() < 0.5 ?
                        Group(7, 4, new[] { ("table2", 1, 0), ("filecab", 4, 0), ("filecab", 5, 0) },
                            new[] { ("stwindow", 0, -3), ("wires1", 6, -3), ("wires1", 6, -1), ("stlight4", 1, -4) }) :
                        Group(7, 4, new[] { ("longtable", 0, 0), ("filecab", 3, 0), ("bookcase", 5, 0) },
                            new[] { ("schem", 0, -3), ("books", 3, -3), ("stlight4", 2, -4) });
                }
                double roll = rnd();
                if (roll < 0.34)
                {
                    return Group(7, 4, new[] { ("longtable", 0, 0), ("filecab", 3, 0), ("trash", 6, 0) },
                        new[] { ("chert", 0, -3), ("clock", 5, -3), (light, 2, -4) });
                }
                if (roll < 0.68)
                {
                    return Group(7, 4, new[] { ("table4", 0, 0), ("bookcase", 3, 0), ("filecab", 6, 0) },
                        new[] { (theme == "mane" ? "zhaluzi" : "bwindow", 0, -3), ("paint", 5, -3), (light, 2, -4) });
                }
                return Group(7, 4, new[] { ("bookcase", 0, 0), ("table", 3, 0), ("trash", 6, 0) },
                    new[] { (rnd() < 0.5 ? "poster" : "draw", 3, -3), (light, 4, -4) });
            }

            if (role == "living")
            {
                double roll = rnd();
                // Bathroom nook (~20% of living rooms in Mane & Stable)
                if (roll < 0.2)
                {
                    string toilet = theme == "stable" ? "unitaz" : "unitazm";
                    return Group(6, 4, new[] { ("medbox", 2, -2), ("trash", 5, 0) },
                        new[] { (toilet, 0, -1), ("rak", 2, -1), ("shower", 3, -2), ("vent", 0, -3), (light, 2, -4) });
                }
                if (theme == "stable")
                {
                    if (roll < 0.6)
                    {
                        return Group(7, 4, new[] { ("bed", 0, 0), ("tumba2", 4, 0), ("cup", 5, 0) },
                            new[] { ("stwindow", 0, -3), ("dresser", 5, -2), ("stlight3", 4, -4) });
                    }
                    return Group(7, 4, new[] { ("couch", 0, 0), ("longtable", 3, 0), ("tumba2", 6, 0) },
                        new[] { ("stwindow", 0, -3), ("books", 4, -3), ("stlight3", 4, -4) });
                }
                if (roll < 0.5)
                {
                    return Group(8, 4, new[] { ("bed", 0, 0), ("tumba1", 4, 0), ("cup", 6, 0) },
                        new[] { ("zhaluzi", 0, -3), ("dresser", 6, -2), (light, 3, -4) });
                }
                if (roll < 0.78)
                {
                    return Group(8, 4, new[] { ("couch", 0, 0), ("table4", 3, 0), ("cup", 6, 0) },
                        new[] { (rnd() < 0.5 ? "draw" : "paint", 0, -3), ("vase", 4, -1), (light, 4, -4) });
                }
                return Group(6, 4, new[] { ("table1", 0, 0), ("ccup", 2, 0), ("tap", 3, 0), ("fridge", 5, 0), ("wcup", 2, -3), ("wcup", 3, -3) },
                    new[] { (light, 0, -4) });
            }

            if (role == "kitchen")
            {
                return Group(7, 4, new[] { (theme == "stable" ? "table2" : (rnd() < 0.5 ? "table1" : "longtable"), 0, 0), ("ccup", 3, 0), ("tap", 4, 0), ("fridge", 6, 0), ("wcup", 3, -3), ("wcup", 4, -3) },
                    new[] { (rnd() < 0.5 ? "vent" : "clock", 0, -3), (light, 2, -4) });
            }

            if (role == "workshop" || role == "control" || role == "service")
            {
                if (theme == "plant" && role == "workshop")
                {
                    double roll = rnd();
                    if (roll < 0.35)
                    {
                        return Group(9, 5, new[] { ("generat", 0, 0), ("instr1", 7, 0) },
                            new[] { ("pult2", 6, -2), ("rad", 7, -4), ("light4", 3, -5) });
                    }
                    if (roll < 0.68)
                    {
                        return Group(9, 5, new[] { ("instr1", 5, 0), (PickCrate(theme), 7, 0) },
                            new[] { ("generator", 0, -3), ("pipes2", 5, -4), ("light4", 3, -5) });
                    }
                    return Group(9, 5, new[] { ("instr1", 5, 0), ("box", 7, 0) },
                        new[] { ("zavod1", 0, -3), ("pult", 5, -2), ("light4", 3, -5) });
                }
                if (role == "control")
                {
                    double roll = rnd();
                    if (roll < 0.36)
                    {
                        return Group(8, 4, new[] { ("longtable", 2, 0), ("filecab", 7, 0) },
                            new[] { ("server", 0, -3), ("monitor2", 2, -3), ("komp", 6, -3), (light, 3, -4) });
                    }
                    if (roll < 0.68)
                    {
                        return Group(8, 4, new[] { (PickCrate(theme), 5, 0), ("table1", 0, 0) },
                            new[] { ("chert", 0, -3), ("pult2", 4, -2), ("server", 6, -3), (light, 3, -4) });
                    }
                    return Group(8, 4, new[] { ("bigbox", 0, 0) },
                        new[] { ("electro", 0, -3), ("pult", 3, -1), ("monitor", 3, -2), ("monitor", 3, -3), ("electro", 5, -3), (light, 3, -4) });
                }
                if (rnd() < 0.5)
                {
                    return Group(7, 4, new[] { ("longtable", 0, 0), ("instr1", 4, 0), ("niche1", 0, -2) },
                        new[] { ("pipes2", 2, -3), ("rad", 0, -3), (light, 2, -4) });
                }
                return Group(7, 4, new[] { ("table1", 0, 0), ("instr1", 4, 0) },
                    new[] { ("vent", 1, -3), ("pipe4", 6, -3), ("pipe4", 6, -1), (light, 2, -4) });
            }

            if (role == "medical")
            {
                double roll = rnd();
                if (roll < 0.34)
                {
                    // Operating bay
                    return Group(8, 4, new[] { ("bigmed", 4, 0), ("medbox", 6, -2) },
                        new[] { ("oper", 0, -2), ("med", 3, -3), ("kolb", 6, -2), (light, 3, -4) });
                }
                if (roll < 0.67)
                {
                    // Bio / alchemy lab
                    return Group(8, 4, new[] { ("table4", 3, 0), ("medbox", 5, -2) },
                        new[] { ("lab", 0, -2), ("schem", 3, -3), ("kolb", 6, -2), ("bio", 0, -3), (light, 3, -4) });
                }
                // Recovery ward
                return Group(7, 4, new[] { ("bigmed", 4, 0), ("medbox", 3, -2) },
                    new[] { ("cot", 0, -2), ("med", 4, -3), (light, 2, -4) });
            }

            if (role == "hall" || role == "corridor")
            {
                if (theme == "stable")
                {
                    return rnd() < 0.5 ?
                        Group(6, 4, new[] { ("couch", 0, 0), ("tumba2", 4, 0) }, new[] { ("stwindow", 0, -3), ("banner", 4, -3), (light, 2, -4) }) :
                        Group(6, 4, new[] { ("longtable", 0, 0), ("niche1", 4, -2) }, new[] { ("bannerl", 0, -3), ("vase", 3, -1), (light, 2, -4) });
                }
                if (theme == "mane")
                {
                    return rnd() < 0.5 ?
                        Group(6, 4, new[] { ("couch", 0, 0), ("trash", 5, 0) }, new[] { ("paint", 0, -3), ("vase", 3, -1), (light, 2, -4) }) :
                        Group(6, 4, new[] { ("longtable", 0, 0), ("trash", 4, 0) }, new[] { ("draw", 0, -3), ("banner", 4, -3), (light, 2, -4) });
                }
                return Group(5, 4, new[] { ("trash", 3, 0) }, new[] { ("rad", 0, -3), (light, 1, -4) });
            }

            // Store / warehouse / Mane commercial
            if (theme == "mane")
            {
                double roll = rnd();
                if (roll < 0.34)
                {
                    // Ruined bar / tavern counter
                    return Group(8, 4, new[] { ("barst", 0, 0), ("table4", 5, 0) },
                        new[] { ("bar", 0, -1), ("signboard", 5, -3), (light, 3, -4) });
                }
                if (roll < 0.68)
                {
                    // Ruined storefront with display cases & awnings
                    return Group(8, 4, new[] { (PickCrate(theme), 6, 0) },
                        new[] { ("vitrina", 0, -2), ("vitrina", 2, -2), ("awningl", 0, -3), ("awningr", 2, -3), ("signboard", 5, -3), (light, 3, -4) });
                }
            }

            if (theme == "plant" && rnd() < 0.28)
            {
                return Group(9, 4, new[] { (PickLargeCrate(theme), 0, 0), (PickLargeCrate(theme), 4, 0) },
                    new[] { ("storage", 0, -2), ("storage", 5, -2), (light, 3, -4) });
            }

            int count = 2 + (int)(rnd() * 2);
            var oList = new List<(string, int, int)>();
            var bList = new List<(string, int, int)>();
            for (int i = 0; i < count; i++)
            {
                oList.Add((PickCrate(theme), i * 3, 0));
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

            // Corner cobwebs must anchor against a solid vertical wall on their left/right edge.
            if (NeedsLeftWall(id))
            {
                for (int yy = y; yy < y + h; yy++)
                {
                    if (!plan.Solid(x - 1, yy)) return false;
                }
            }
            if (NeedsRightWall(id))
            {
                for (int yy = y; yy < y + h; yy++)
                {
                    if (!plan.Solid(x + w, yy)) return false;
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

        private void PlaceWallHole(PartitionRegion r, int w, int h)
        {
            var pool = new List<string>();
            if (w >= 14 && h >= 13) pool.Add("hole");
            if (w >= 13 && h >= 12)
            {
                pool.Add("hole2");
                pool.Add("hole3");
                pool.Add("hole5");
            }
            if (w >= 13 && h >= 11) pool.Add("hole1");
            if (w >= 10 && h >= 12) pool.Add("hole4");
            if (w >= 12 && h >= 9) pool.Add("chole");
            if (pool.Count == 0) return;

            string pick = pool[(int)(rnd() * pool.Count)];
            int hw = BACKS[pick][0];
            int hh = BACKS[pick][1];
            int hx = r.x0 + (w > hw ? (int)(rnd() * (w - hw + 1)) : 0);
            int hy = r.top + (h > hh ? (int)(rnd() * Math.Max(1, h - hh)) : 0);
            Facility(pick, hx, hy, r);
        }

        private void PlaceDecayAndWebs(PartitionRegion r, int w, int h)
        {
            bool interior = HasBackingWall(r);
            double webChance = plan.theme == "sewer" ? 0.55 :
                (plan.theme == "mane" ? 0.45 : (plan.theme == "plant" ? 0.35 : 0.18));

            if (interior && w >= 4 && h >= 4)
            {
                if (rnd() < webChance) Facility("web1tl", r.x0, r.top, r);
                if (rnd() < webChance) Facility("web1tr", r.x1 - 2, r.top, r);
                if (rnd() < webChance * 0.55) Facility("web1bl", r.x0, r.floor - 2, r);
                if (rnd() < webChance * 0.55) Facility("web1br", r.x1 - 2, r.floor - 2, r);
            }

            // Floor rubble strips (musor1 / musor2: 8x1 floor-mounted)
            double rubbleChance = (r.role == "street" || r.role == "roof") ? 0.65 :
                (plan.theme == "mane" ? 0.45 : (plan.theme == "sewer" ? 0.4 : (plan.theme == "plant" ? 0.3 : 0.1)));
            if (w >= 9 && rnd() < rubbleChance)
            {
                int mx = r.x0 + (int)(rnd() * Math.Max(1, w - 7));
                Facility(rnd() < 0.5 ? "musor1" : "musor2", mx, r.floor, r);
            }

            // Raider graffiti on interior walls in wasteland/industrial/sewer rooms
            if (interior && plan.theme != "stable" && w >= 6 && h >= 5 && rnd() < 0.22)
            {
                int gx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 5));
                Facility("rgraff", gx, r.top + 1, r);
            }

            // Subtle storytelling horror/decay accents (skeleton, blood stains, rare large remains)
            double storyChance = plan.theme == "stable" ? 0.1 : 0.18;
            if (w >= 6 && h >= 4 && rnd() < storyChance)
            {
                double pick = rnd();
                if (pick < 0.45)
                {
                    int sx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 5));
                    Facility("skel", sx, r.floor - 1, r);
                }
                else if (interior && pick < 0.78)
                {
                    int bx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 6));
                    Facility("blood1", bx, r.floor - 2, r);
                }
                else if (interior)
                {
                    int bx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 3));
                    Facility("blood2", bx, r.floor - 2, r);
                }
            }

            if (plan.theme != "stable" && w >= 12 && h >= 8 && rnd() < 0.16)
            {
                if (w >= 15 && h >= 10 && rnd() < 0.45)
                {
                    int rx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 14));
                    Facility("remains1", rx, r.floor - 8, r);
                }
                else
                {
                    int rx = r.x0 + 1 + (int)(rnd() * Math.Max(1, w - 10));
                    Facility("remains2", rx, r.floor - 6, r);
                }
            }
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
                        if (w >= 7 && h >= 5 && rnd() < 0.45)
                        {
                            Facility("chains", r.x0 + Math.Max(1, (w - 5) / 2), r.top, r);
                        }
                        if (w >= 10 && h >= 6 && rnd() < 0.5)
                        {
                            for (int x = r.x0 + 1; x + 7 <= r.x1; x += 9) Facility("vpipes", x, r.top + 1, r);
                        }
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
                            if (h >= 5 && rnd() < 0.5) Facility("rad", r.x1 - 2, r.top + 2, r);
                        }
                    }
                    Facility("light1", r.x0 + w / 2, r.top, r);
                }
                else if (plan.theme == "plant")
                {
                    if (r.role == "workshop" || r.role == "warehouse")
                    {
                        if (w >= 7 && h >= 6 && rnd() < 0.4)
                        {
                            for (int x = r.x0 + 1; x + 4 <= r.x1; x += 3)
                            {
                                if (Facility("chains", x, r.top, r)) break;
                            }
                        }
                        if (h >= 9) for (int x = r.x0 + 2; x + 6 <= r.x1; x += 9) Facility("fwindow", x, r.top + 1, r);
                        for (int x = r.x0; x <= r.x1; x += Math.Max(12, w - 1))
                        {
                            // konstr has -89px (-2.225 tile) downward offset, so only place when y+6 <= r.floor.
                            for (int y = r.top; y + 6 <= r.floor; y += 4) Facility("konstr", x, y, r);
                        }
                        for (int x = r.x0; x + 5 <= r.x1; x += 6) Facility("hkonstr", x, r.top, r);
                        if (w >= 10 && h >= 6 && rnd() < 0.45)
                        {
                            for (int x = r.x0 + 1; x + 7 <= r.x1; x += 10) Facility("vpipes", x, r.top + 1, r);
                        }
                        for (int x = r.x0 + 2; x + 4 <= r.x1; x += plan.modern ? 6 + (int)(rnd() * 5) : 7)
                        {
                            string id;
                            if (r.role == "warehouse")
                            {
                                id = "storage";
                            }
                            else
                            {
                                double roll = rnd();
                                id = roll < 0.5 ? "zavod1" : (roll < 0.8 ? "zavod2" : "generator");
                            }
                            int decH = BACKS[id][1];
                            Facility(id, x, r.floor - decH + 1, r);
                        }
                        if (h >= 5 && rnd() < 0.4) Facility("rad", r.x0 + 1, r.top + 2, r);
                    }
                    Facility("light4", r.x0 + w / 2 - 1, r.top, r);
                }
                else if (plan.theme == "stable")
                {
                    for (int y = r.top; y + 6 <= r.floor; y += 4) Facility("konstr", r.x0, y, r);
                    if (h >= 5 && w >= 7 && r.role != "control") Facility("stabledoor", r.x1 - 3, r.floor - 2, r);
                    if (h >= 8 && w >= 8 && (r.role == "hall" || r.role == "living") && rnd() < 0.35)
                    {
                        for (int x = r.x0 + 1; x + 1 <= r.x1 - 1; x += 3)
                        {
                            if (Facility("kolonna", x, r.floor - 7, r)) break;
                        }
                    }
                    if (h >= 6 && w >= 8 && (r.role == "hall" || r.role == "living" || r.role == "office") && rnd() < 0.4)
                    {
                        for (int x = r.x0 + 1; x + 5 <= r.x1; x += 2)
                        {
                            if (Facility("arc", x, r.top, r)) break;
                        }
                    }
                    if (r.role == "hall")
                    {
                        if (h >= 11 && w >= 8)
                        {
                            for (int x = r.x0 + 2; x + 2 <= r.x1; x += 9) Facility("stbanner", x, r.top, r);
                        }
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
                        // Ceiling molding / arches / columns in mane interiors
                        if (h >= 8 && w >= 8 && rnd() < 0.45)
                        {
                            for (int x = r.x0 + 1; x + 1 <= r.x1 - 1; x += 3)
                            {
                                if (Facility("kolonna", x, r.floor - 7, r)) break;
                            }
                        }
                        if ((r.role == "hall" || r.role == "living" || r.role == "office" || r.role == "store") && h >= 6 && w >= 7 && rnd() < 0.5)
                        {
                            if (rnd() < 0.45)
                            {
                                for (int x = r.x0 + 1; x + 5 <= r.x1; x += 2)
                                {
                                    if (Facility("arc", x, r.top, r)) break;
                                }
                            }
                            else
                            {
                                string trim = rnd() < 0.34 ? "karniz1" : (rnd() < 0.5 ? "karniz2" : "karniz3");
                                int tw = BACKS[trim][0];
                                for (int x = r.x0 + 1; x + tw - 1 <= r.x1; x += tw + 2) Facility(trim, x, r.top, r);
                            }
                        }

                        // swindow is 2x2: require at least 1 row of clearance above the floor (h >= 5) so it never sits on the floor slab.
                        if (h >= 5)
                        {
                            for (int x = r.x0 + 2; x + 1 <= r.x1; x += 5) Facility("swindow", x, r.top + 2, r);
                        }
                        PlaceWallHole(r, w, h);
                        Facility("heap3", r.x1 - 2, r.floor - 1, r);
                        Facility("light3", r.x0 + w / 2 - 1, r.top, r);
                    }
                }

                PlaceDecayAndWebs(r, w, h);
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
                    string mirroredId = MirrorBackId(a.id);
                    backList[i] = (mirroredId, g.w - BACKS[mirroredId][0] - a.x, a.y);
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
                // Anchor ceiling mounts to the actual room ceiling (r.top) instead of floor - 3..5 so they never float in tall rooms.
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
                int h = RRScene.DoorHeight(d.id);
                for (int y = d.y - h + 1; y <= d.y; y++) fixtureCells.Add((y, d.x));
            }
            foreach (var h in plan.hatches)
            {
                fixtureCells.Add((h.y, h.x));
                fixtureCells.Add((h.y, h.x + 1));
            }
            foreach (var w in plan.windows)
            {
                int wh = RRScene.WindowHeight(w.id);
                for (int y = w.y - wh + 1; y <= w.y; y++) fixtureCells.Add((y, w.x));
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
