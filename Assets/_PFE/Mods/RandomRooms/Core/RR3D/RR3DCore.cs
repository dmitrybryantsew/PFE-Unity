using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// The tile alphabet of the 3D program-graph generator.
    ///
    /// <para><b>Ported verbatim from <c>tools/graph_dungeon_3d_core.js</c>.</b> Every glyph is an
    /// existing PFE tile char: <c>A..T</c> are the solid wall set (the same one <c>RRSynth</c> uses),
    /// <c>-</c> is a one-way platform, <c>А</c> (Cyrillic A, U+0410) is the ladder the engine climbs,
    /// <c>~</c> is water and a space is open sky. The mapping is not cosmetic — <c>kindOf</c> is what
    /// the traversal gate reads, and it must agree with <c>RRSynth</c>'s <c>WALL_CHARS</c> or a floor
    /// that is solid in one generator and walk-through in the other produces a room the gate calls
    /// connected and the player cannot cross.</para>
    /// </summary>
    public static class RR3DTile
    {
        public const string WALL = "ABCDEFGHIJKLMNOPQRST";

        public const char Empty = '.';
        public const char Wall = 'A';
        public const char Accent = 'B';
        public const char Glass = 'C';
        public const char Beam = 'E';
        public const char Destruct = 'F';
        public const char Plat = '-';
        public const char Ladder = '\u0410';
        public const char Water = '~';
        public const char Void = ' ';

        public const int KindSolid = 1;
        public const int KindPlat = 2;
        public const int KindLadder = 4;
        public const int KindWater = 8;

        public static int KindOf(char ch)
        {
            if (ch == '\0' || ch == Void) return 0;
            if (WALL.IndexOf(ch) >= 0) return KindSolid;
            if (ch == Plat) return KindPlat;
            if (ch == Ladder) return KindLadder;
            if (ch == Water) return KindWater;
            return 0;
        }
    }

    /// <summary>
    /// One horizontal slice of a compound. A band is a full room canvas, exactly like an
    /// <c>RRSynth</c> room, so the host materialises it as an ordinary <c>RoomTemplate</c>.
    /// </summary>
    public sealed class RR3DGrid
    {
        public readonly int W;
        public readonly int H;
        public readonly char[][] Cells;

        public RR3DGrid(int w, int h, char fill = RR3DTile.Empty)
        {
            W = w;
            H = h;
            Cells = new char[h][];
            for (int y = 0; y < h; y++)
            {
                char[] row = new char[w];
                for (int x = 0; x < w; x++) row[x] = fill;
                Cells[y] = row;
            }
        }

        private RR3DGrid(int w, int h, char[][] cells)
        {
            W = w;
            H = h;
            Cells = cells;
        }

        public RR3DGrid Clone()
        {
            var cells = new char[H][];
            for (int y = 0; y < H; y++) cells[y] = (char[])Cells[y].Clone();
            return new RR3DGrid(W, H, cells);
        }

        public string[] Rows()
        {
            var rows = new string[H];
            for (int y = 0; y < H; y++) rows[y] = new string(Cells[y]);
            return rows;
        }

        public char At(int x, int y)
        {
            if (x < 0 || x >= W || y < 0 || y >= H) return RR3DTile.Wall;
            return Cells[y][x];
        }

        public void Set(int x, int y, char ch)
        {
            if (x < 0 || x >= W || y < 0 || y >= H) return;
            Cells[y][x] = ch;
        }

        public void SetInner(int x, int y, char ch)
        {
            if (x < 1 || x > W - 2 || y < 1 || y > H - 2) return;
            Cells[y][x] = ch;
        }

        public bool IsSolid(int x, int y)
        {
            return (RR3DTile.KindOf(At(x, y)) & RR3DTile.KindSolid) != 0;
        }

        public int KindAt(int x, int y)
        {
            return RR3DTile.KindOf(At(x, y));
        }

        public void FillRect(int x0, int y0, int x1, int y1, char ch)
        {
            int ax = Math.Max(0, x0), bx = Math.Min(W - 1, x1);
            int ay = Math.Max(0, y0), by = Math.Min(H - 1, y1);
            for (int y = ay; y <= by; y++)
            {
                char[] row = Cells[y];
                for (int x = ax; x <= bx; x++) row[x] = ch;
            }
        }

        /// <summary>
        /// Cut a climbable shaft. The row above <paramref name="yTop"/> is opened so the ladder's top
        /// is standable — without that the player reaches the last rung and has no tile to step onto.
        /// </summary>
        public void PlaceLadder(int lx, int yTop, int yBot, char airCh = RR3DTile.Empty)
        {
            char air = airCh;
            lx = RR3DRng.Clamp(lx, 2, W - 2);
            int topY = Math.Max(2, yTop);
            int botY = Math.Min(H - 2, yBot);

            for (int y = topY - 1; y <= botY; y++)
            {
                if (y == topY - 1)
                {
                    if (IsSolid(lx - 1, y - 1)) SetInner(lx - 1, y - 1, air);
                    if (IsSolid(lx, y - 1)) SetInner(lx, y - 1, air);
                }
                if (IsSolid(lx - 1, y)) SetInner(lx - 1, y, air);
                if (y == topY - 1)
                {
                    if (IsSolid(lx, y) || At(lx, y) == RR3DTile.Ladder) SetInner(lx, y, air);
                }
                else
                {
                    SetInner(lx, y, RR3DTile.Ladder);
                }
            }
        }

        public void CarveDoorway(int wx, int yFloor, char airCh = RR3DTile.Empty)
        {
            char air = airCh;
            for (int dy = 1; dy <= 3; dy++)
            {
                int y = yFloor - dy;
                if (y >= 1 && y < H - 1 && IsSolid(wx, y)) SetInner(wx, y, air);
            }
        }
    }

    /// <summary>
    /// The generator's PRNG. Bit-identical to the JS <c>xorshift32</c>, which matters: the golden
    /// fixture compares tile rows, so any divergence in the stream shows up as a diff on world 1.
    /// </summary>
    public sealed class RR3DRng
    {
        private uint _s;

        public RR3DRng(uint seed)
        {
            _s = seed;
            if (_s == 0) _s = 0x9e3779b9u;
        }

        public double Next()
        {
            _s ^= _s << 13;
            _s ^= _s >> 17;
            _s ^= _s << 5;
            return _s / 4294967296.0;
        }

        public int Int(int lo, int hi)
        {
            if (hi <= lo) return lo;
            return lo + (int)Math.Floor(Next() * (hi - lo + 1));
        }

        public T Pick<T>(IReadOnlyList<T> arr)
        {
            return arr[(int)Math.Floor(Next() * arr.Count) % arr.Count];
        }

        /// <summary>FNV-1a over UTF-16 code units — the JS <c>hashStr</c>.</summary>
        public static uint Hash(string s)
        {
            uint h = 2166136261u;
            unchecked
            {
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= 16777619u;
                }
            }
            return h;
        }

        public static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        public static double Clamp(double v, double lo, double hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }

    public sealed class RR3DFloor
    {
        public int Idx;
        public int YCeil;
        public int YFloor;
        public bool IsAbove;
        public bool IsBasement;
        public bool IsGround;
        public bool IsTopAbove;

        public int Height => YFloor - YCeil;
    }

    public sealed class RR3DDatums
    {
        public List<RR3DFloor> Floors = new List<RR3DFloor>();
        public int Above;
        public int Below;
        public int Total;
        public bool HasSky;
        public int SkyTop;
        public int YGround;
        public int StoreyH;
    }

    public sealed class RR3DNode
    {
        public string Id;
        public string Role;
        public int Z;
        public int BuildingId = -1;
        public int FloorIdx;
        public int SpanFloors = 1;
        public int X0;
        public int X1;
        public int YTop;
        public int YBot;
        public string Privacy;
        public string Kit;
        public bool Spine;
        public bool Secret;
        public bool Water;
        public bool Exterior;
        public bool DoubleHeight;
        public bool Arch;
        public string Rationale;

        public int Width => X1 - X0 + 1;
        public int Height => YBot - YTop + 1;
        public int Area => Width * Height;
    }

    public sealed class RR3DEdge
    {
        public string From;
        public string To;
        public string Kind;
        public string PortalId;
        public int? X;
        public int? Y;
    }

    public sealed class RR3DPortal
    {
        public string Id;
        public int X;
        public int Y;
        public int YFloor;
        public int ZA;
        public int ZB;
        public string DoorId;
        public string FromRoom;
        public string ToRoom;
        public string Label;
    }

    public sealed class RR3DBuilding
    {
        public int Id;
        public string Name;
        public int X0;
        public int X1;
        public int Storeys;
        public int TopFloorIdx;
        public int YRoof;
        public int YGround;
        public bool IsSurfaceEntry;
        public string FireSide;
        public int StairX;
        public int StairW = 6;
        public int StairLadX;
        public bool IsTallest;
        public bool SetbackTop;
        public bool StrongSetback;

        /// <summary>Per-floor horizontal span, keyed by floor index — the stepped skyline.</summary>
        public readonly Dictionary<int, (int X0, int X1)> FloorSpans = new Dictionary<int, (int, int)>();

        public (int X0, int X1) SpanFor(int floorIdx)
        {
            return FloorSpans.TryGetValue(floorIdx, out (int X0, int X1) sp) ? sp : (X0, X1);
        }
    }

    /// <summary>
    /// Per-band massing metadata — the "envelope". The lab draws these; the port only needs them for
    /// the verifiers and for the band label, so they stay plain fields.
    /// </summary>
    public sealed class RR3DEnvelope
    {
        public int Z;
        public string Kind;
        public int BuildingId = -1;
        public int X0;
        public int X1;
        public int YTop;
        public int YBot;
        public string Side;
        public int FromX;
        public int Y;
        public int LeftBld = -1;
        public int RightBld = -1;
        public bool IsPlaza;
        public bool HasBridgeHall;
        public string Note;
    }

    /// <summary>A climbable shaft: one column, spanning storeys, at a band.</summary>
    public sealed class RR3DStair
    {
        public int BuildingId = -1;
        public int Z;
        public int X;
        public int YTop;
        public int YBot;
        public bool Exterior;
    }

    /// <summary>An exterior fire escape: a shaft hung off a facade, so it also carries its side.</summary>
    public sealed class RR3DFireEscape
    {
        public int BuildingId = -1;
        public int Z;
        public int X;
        public int YTop;
        public int YBot;
        public string Side;
        public int AttachX;
    }

    public sealed class RR3DNodeSpec
    {
        public string Role;
        public int Z;
        public int? BuildingId;
        public int FloorIdx;
        public int? SpanFloors;
        public int X0;
        public int X1;
        public int YTop;
        public int YBot;
        public string Privacy;
        public string Kit;
        public bool Spine;
        public bool? Secret;
        public bool? Water;
        public bool Exterior;
        public bool Arch;
        public string Rationale;
    }

    public sealed class RR3DOptions
    {
        public int? Depth;
        public int? Above;
        public int? Below;
        public string Archetype;
        public uint? Seed;

        /// <summary>
        /// The host door slots this cell must offer its neighbours, or <c>null</c> for none.
        ///
        /// <para>Indices are <see cref="RR3DPorts"/>'s 0..21. Supplying any makes
        /// <see cref="RR3DPerimeter"/> carve the approaches the absolute lattice needs; leaving it null
        /// builds a self-contained cell, which is what a single-cell land wants.</para>
        /// </summary>
        public int[] Boundary;

        public static RR3DOptions Default => new RR3DOptions();
    }

    /// <summary>
    /// The whole generation context: the program graph being built, its vertical datums, and the
    /// per-slice bookkeeping the massing passes fill in.
    /// </summary>
    public sealed class RR3DCtx
    {
        public string Biome;
        public string Archetype;
        public int W;
        public int H;
        public int D;
        public uint Seed;
        public RR3DRng Rnd;
        public RR3DDatums Datums;
        public bool Mirror;

        public readonly List<RR3DNode> Nodes = new List<RR3DNode>();
        public readonly Dictionary<string, RR3DNode> ById = new Dictionary<string, RR3DNode>(StringComparer.Ordinal);
        public readonly List<RR3DEdge> Edges = new List<RR3DEdge>();
        public readonly List<RR3DPortal> Portals = new List<RR3DPortal>();
        public readonly List<RR3DBuilding> Buildings = new List<RR3DBuilding>();
        public readonly List<RR3DEnvelope> Alleys = new List<RR3DEnvelope>();
        public readonly List<RR3DEnvelope> Skybridges = new List<RR3DEnvelope>();
        public readonly List<RR3DStair> Stairs = new List<RR3DStair>();
        public readonly List<RR3DFireEscape> FireEscapes = new List<RR3DFireEscape>();
        public readonly List<RR3DEnvelope> Overlooks = new List<RR3DEnvelope>();
        public readonly List<RR3DEnvelope> WaterZones = new List<RR3DEnvelope>();

        public string EntryId;
        public string ObjectiveId;
        public string CacheId;
        public (int X, int Y, int Z)? Spawn;

        private int _nodeSeq;
        private int _portalSeq;

        public RR3DCtx(string biome, string archetype, int w, int h, int depth, uint seed)
        {
            Biome = biome;
            Archetype = archetype;
            W = w;
            H = h;
            D = depth;
            Seed = seed;
        }

        /// <summary>Mirror a column when the seed flips the layout left/right.</summary>
        public int Mx(int x) => Mirror ? W - 1 - x : x;

        public (int X0, int X1) MSpan(int x0, int x1)
        {
            return Mirror ? (W - 1 - x1, W - 1 - x0) : (x0, x1);
        }

        public RR3DNode AddNode(RR3DNodeSpec spec)
        {
            RR3DRoleMeta meta = RR3DRoleMeta.For(spec.Role);
            string id = Biome + "_z" + spec.Z + "_" + spec.Role + "_" + (_nodeSeq++);
            var nd = new RR3DNode
            {
                Id = id,
                Role = spec.Role,
                Z = spec.Z,
                BuildingId = spec.BuildingId ?? -1,
                FloorIdx = spec.FloorIdx,
                SpanFloors = spec.SpanFloors ?? 1,
                X0 = spec.X0,
                X1 = spec.X1,
                YTop = spec.YTop,
                YBot = spec.YBot,
                Privacy = spec.Privacy ?? meta.Privacy,
                Kit = spec.Kit ?? meta.Kit,
                Spine = spec.Spine,
                Secret = spec.Secret ?? meta.Secret,
                Water = spec.Water ?? meta.Water,
                Exterior = spec.Exterior,
                Arch = spec.Arch,
                Rationale = spec.Rationale ?? (spec.Role + " on Z" + spec.Z + " (level " + spec.FloorIdx + ")")
            };
            nd.DoubleHeight = nd.SpanFloors >= 2;

            Nodes.Add(nd);
            ById[id] = nd;
            return nd;
        }

        public void AddEdge(string fromId, string toId, string kind)
        {
            AddEdge(fromId, toId, kind, null, null, null);
        }

        public void AddEdge(string fromId, string toId, string kind, string portalId, int? x, int? y)
        {
            if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId) || fromId == toId) return;
            for (int i = 0; i < Edges.Count; i++)
            {
                RR3DEdge e = Edges[i];
                if (((e.From == fromId && e.To == toId) || (e.From == toId && e.To == fromId)) && e.Kind == kind)
                {
                    return;
                }
            }
            Edges.Add(new RR3DEdge { From = fromId, To = toId, Kind = kind, PortalId = portalId, X = x, Y = y });
        }

        /// <summary>
        /// Register a Z portal: a door at one tile, present on both bands. Returns the existing portal
        /// when a near-duplicate is asked for, which is what keeps a stair and a corridor from both
        /// claiming the same doorway.
        /// </summary>
        public RR3DPortal AddPortal(int x, int yFloor, int zA, int zB, string doorId, string fromId, string toId, string label = null)
        {
            if (zA < 0 || zB < 0 || zA >= D || zB >= D || Math.Abs(zA - zB) != 1) return null;
            int py = yFloor - 1;
            x = RR3DRng.Clamp(x, 3, W - 4);

            for (int i = 0; i < Portals.Count; i++)
            {
                RR3DPortal p = Portals[i];
                bool samePair = (p.ZA == zA && p.ZB == zB) || (p.ZA == zB && p.ZB == zA);
                if (samePair && Math.Abs(p.Y - py) <= 2 && Math.Abs(p.X - x) <= 3) return p;
            }

            var portal = new RR3DPortal
            {
                Id = "zp_" + (_portalSeq++),
                X = x,
                Y = py,
                YFloor = yFloor,
                ZA = zA,
                ZB = zB,
                DoorId = doorId,
                FromRoom = fromId,
                ToRoom = toId,
                Label = label ?? (doorId + " Z" + zA + "\u2194Z" + zB)
            };
            Portals.Add(portal);
            if (!string.IsNullOrEmpty(fromId) && !string.IsNullOrEmpty(toId))
            {
                AddEdge(fromId, toId, "z_portal", portal.Id, x, py);
            }
            return portal;
        }

        public RR3DNode Node(string id)
        {
            return id != null && ById.TryGetValue(id, out RR3DNode n) ? n : null;
        }
    }

    public struct RR3DRoleMeta
    {
        public string Privacy;
        public string Kit;
        public bool Secret;
        public bool Water;

        private static readonly Dictionary<string, RR3DRoleMeta> Table =
            new Dictionary<string, RR3DRoleMeta>(StringComparer.Ordinal)
            {
                { "street",        new RR3DRoleMeta { Privacy = "public_spine", Kit = "street" } },
                { "alley",         new RR3DRoleMeta { Privacy = "public_spine", Kit = "alley" } },
                { "plaza",         new RR3DRoleMeta { Privacy = "public_spine", Kit = "street" } },
                { "balcony",       new RR3DRoleMeta { Privacy = "public_spine", Kit = "balcony" } },
                { "roof",          new RR3DRoleMeta { Privacy = "public_spine", Kit = "roof" } },
                { "surface_shack", new RR3DRoleMeta { Privacy = "public_spine", Kit = "checkpoint" } },
                { "bridge_hall",   new RR3DRoleMeta { Privacy = "public_spine", Kit = "corridor" } },
                { "lobby",         new RR3DRoleMeta { Privacy = "public_spine", Kit = "lobby" } },
                { "shop",          new RR3DRoleMeta { Privacy = "work_shared",  Kit = "shop" } },
                { "stairwell",     new RR3DRoleMeta { Privacy = "public_spine", Kit = "stairwell" } },
                { "corridor",      new RR3DRoleMeta { Privacy = "public_spine", Kit = "corridor" } },
                { "office",        new RR3DRoleMeta { Privacy = "work_shared",  Kit = "office" } },
                { "living",        new RR3DRoleMeta { Privacy = "private_leaf", Kit = "living" } },
                { "kitchen",       new RR3DRoleMeta { Privacy = "private_leaf", Kit = "kitchen" } },
                { "medical",       new RR3DRoleMeta { Privacy = "private_leaf", Kit = "medical" } },
                { "penthouse",     new RR3DRoleMeta { Privacy = "private_leaf", Kit = "penthouse" } },
                { "store",         new RR3DRoleMeta { Privacy = "private_leaf", Kit = "store" } },
                { "service",       new RR3DRoleMeta { Privacy = "work_shared",  Kit = "service" } },
                { "vault",         new RR3DRoleMeta { Privacy = "restricted",   Kit = "vault" } },
                { "checkpoint",    new RR3DRoleMeta { Privacy = "public_spine", Kit = "checkpoint" } },
                { "atrium",        new RR3DRoleMeta { Privacy = "public_spine", Kit = "atrium" } },
                { "concourse",     new RR3DRoleMeta { Privacy = "public_spine", Kit = "corridor" } },
                { "hydro_dome",    new RR3DRoleMeta { Privacy = "public_spine", Kit = "atrium" } },
                { "overseer",      new RR3DRoleMeta { Privacy = "restricted",   Kit = "overseer" } },
                { "reactor",       new RR3DRoleMeta { Privacy = "restricted",   Kit = "reactor" } },
                { "yard",          new RR3DRoleMeta { Privacy = "public_spine", Kit = "yard" } },
                { "crane_hall",    new RR3DRoleMeta { Privacy = "public_spine", Kit = "workshop" } },
                { "workshop",      new RR3DRoleMeta { Privacy = "work_shared",  Kit = "workshop" } },
                { "control",       new RR3DRoleMeta { Privacy = "restricted",   Kit = "control" } },
                { "warehouse",     new RR3DRoleMeta { Privacy = "work_shared",  Kit = "warehouse" } },
                { "interceptor",   new RR3DRoleMeta { Privacy = "public_spine", Kit = "canal", Water = true } },
                { "culvert",       new RR3DRoleMeta { Privacy = "public_spine", Kit = "corridor" } },
                { "metro",         new RR3DRoleMeta { Privacy = "public_spine", Kit = "lobby" } },
                { "pump",          new RR3DRoleMeta { Privacy = "work_shared",  Kit = "service" } },
                { "cistern",       new RR3DRoleMeta { Privacy = "restricted",   Kit = "cistern", Water = true } },
                { "bunker",        new RR3DRoleMeta { Privacy = "restricted",   Kit = "vault" } },
                { "cache",         new RR3DRoleMeta { Privacy = "private_leaf", Kit = "cache", Secret = true } }
            };

        public static RR3DRoleMeta For(string role)
        {
            if (role != null && Table.TryGetValue(role, out RR3DRoleMeta m)) return m;
            return new RR3DRoleMeta { Privacy = "work_shared", Kit = role };
        }
    }

    /// <summary>Canvas sizes, biomes and the 16 archetypes — the generator's whole catalogue.</summary>
    public static class RR3DCatalog
    {
        public static readonly Dictionary<string, (int W, int H)> Sizes =
            new Dictionary<string, (int, int)>(StringComparer.Ordinal)
            {
                { "Compact",  (96, 48) },
                { "Building", (144, 72) },
                { "Mega",     (180, 84) }
            };

        public const string DefaultSize = "Compact";

        public static readonly string[] Biomes = { "mane", "stable", "plant", "sewer" };
        public static readonly int[] DepthModes = { 1, 2, 3, 4, 5 };

        public static readonly Dictionary<string, string[]> Archetypes =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "mane",   new[] { "twin_plaza", "rowhouses", "setback_tower", "courtyard_bridge" } },
                { "stable", new[] { "central_atrium", "deep_silo", "twin_cores", "hydro_dome" } },
                { "plant",  new[] { "yard_and_hall", "twin_sheds", "refinery_tower", "sunken_foundry" } },
                { "sewer",  new[] { "cascading_culverts", "twin_cisterns", "central_shaft", "subway_junction" } }
            };

        public static readonly Dictionary<string, string> ArchetypeDesc =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "twin_plaza",         "Twin asymmetric towers flanking a wide open street plaza with a high skybridge." },
                { "rowhouses",          "3-4 narrow stepped rowhouses separated by alleys & exterior fire escapes." },
                { "setback_tower",      "Monumental stepped/setback megablock narrowing into a penthouse spire beside an annex." },
                { "courtyard_bridge",   "U-shaped district with an elevated multi-storey bridge-wing spanning over an open street arch." },
                { "central_atrium",     "Double-height central Stable atrium with glazed security booth and mirrored concourse wings." },
                { "deep_silo",          "Off-center vertical blast silo cascading down stepped decks to a deep reactor cavern." },
                { "twin_cores",         "Two separated lift cores framing a solid bedrock pier, bridged at top and deep levels." },
                { "hydro_dome",         "Wide double-height upper hydroponics/hangar dome stepping down into compact deep vaults." },
                { "yard_and_hall",      "Open-sky loading yard and gantry tower feeding a double-height crane assembly hall." },
                { "twin_sheds",         "Two separate industrial halls (Smelter & Assembly) flanking a central open rail yard." },
                { "refinery_tower",     "Tall multi-storey refinery tower with exterior catwalks beside a low warehouse shed." },
                { "sunken_foundry",     "Compact surface entrance shed above a sprawling multi-level subterranean foundry." },
                { "cascading_culverts", "Staggered manhole shafts descending through arched storm culverts to the main interceptor." },
                { "twin_cisterns",      "Two vaulted double-height cistern cathedrals separated by a central brick pump pier." },
                { "central_shaft",      "Giant central vertical storm-drain well with alternating cantilevered branch galleries." },
                { "subway_junction",    "Ruined upper metro station platform descending into brick drainage tunnels & smuggler vaults." }
            };

        public static readonly Dictionary<string, int> RoomWidthCaps =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                { "stairwell", 10 }, { "shaft", 10 }, { "closet", 10 }, { "store", 26 }, { "cache", 10 },
                { "living", 26 }, { "kitchen", 24 }, { "medical", 26 }, { "office", 28 }, { "control", 28 },
                { "shop", 28 }, { "lobby", 32 }, { "atrium", 42 }, { "penthouse", 28 }, { "roof", 140 },
                { "corridor", 56 }, { "service", 56 }, { "workshop", 36 }, { "warehouse", 38 },
                { "reactor", 38 }, { "overseer", 28 }, { "pump", 32 }, { "cistern", 40 }, { "bunker", 34 }, { "vault", 32 },
                { "street", 180 }, { "alley", 32 }, { "plaza", 48 }, { "yard", 64 }, { "crane_hall", 160 },
                { "concourse", 110 }, { "interceptor", 180 }, { "culvert", 64 }, { "metro", 96 },
                { "hydro_dome", 110 }, { "balcony", 24 }, { "surface_shack", 34 }, { "bridge_hall", 48 }
            };

        public const int MaxStandardRoomW = 36;

        public static int CapFor(string role)
        {
            return role != null && RoomWidthCaps.TryGetValue(role, out int cap) ? cap : MaxStandardRoomW;
        }
    }
}
