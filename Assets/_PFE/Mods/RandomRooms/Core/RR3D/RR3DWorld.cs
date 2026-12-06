using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    public sealed class RR3DSliceEnv
    {
        public bool HasSky;
        public string Backwall;
        public string Color;
        public string Music;
    }

    /// <summary>
    /// One band as the host needs it: a full room canvas plus the environment a room template carries.
    ///
    /// <para><b><c>NoMap</c> is not decoration.</b> Every band shares its cell's <c>(x, y)</c>, and the
    /// host's minimap keys cells on <c>x</c>/<c>y</c> alone. Without the flag, band 3's interior is
    /// drawn on top of band 0's street and the map shows whichever band was iterated last. AS3 marks a
    /// cell's interior <c>noMap</c> for exactly this reason.</para>
    /// </summary>
    public sealed class RR3DBandBlueprint
    {
        public int Z;
        public string RoomId;
        public int Width;
        public int Height;
        public bool NoMap;
        public bool HasSky;
        public string Backwall;
        public string Color;
        public string Music;
        public string Label;
        public int ZDoorCount;
        public int PropCount;
        public int EnemyCount;

        /// <summary>
        /// This band as the host's tile-data string — dot-separated tokens, top row first.
        /// See <see cref="RR3DTiles"/> for why the character grid cannot be handed over directly.
        /// </summary>
        public string TileData;

        /// <summary>
        /// Cells the tile mapping would have turned into air. Non-zero means the generator wrote a
        /// character <see cref="RR3DTiles.TokenFor"/> does not know, so the band is emptier than it looks.
        /// </summary>
        public int UnknownTiles;
    }

    public sealed class RR3DWorld
    {
        public string Biome;
        public string Archetype;
        public string ArchetypeDesc;
        public string Size;
        public int Width;
        public int Height;
        public int Depth;
        public int Above;
        public int Below;
        public bool Mirrored;
        public uint Seed;

        public List<string> SliceLabels = new List<string>();
        public List<RR3DSliceEnv> SliceEnv = new List<RR3DSliceEnv>();
        public List<string[]> SliceRows = new List<string[]>();
        public List<RR3DBandBlueprint> Blueprints = new List<RR3DBandBlueprint>();

        public List<RR3DPortal> Portals = new List<RR3DPortal>();
        public List<RR3DNode> Nodes = new List<RR3DNode>();
        public List<RR3DEdge> Edges = new List<RR3DEdge>();
        public RR3DDressing Dressing;
        public RR3DGateResult Gate;
        public List<RR3DEnvelope> Repairs = new List<RR3DEnvelope>();
        public List<RR3DEnvelope> Scars = new List<RR3DEnvelope>();
        public (int X, int Y, int Z)? Spawn;

        public string EntryId;
        public string ObjectiveId;
        public string CacheId;

        /// <summary>
        /// How many of the requested boundary slots got a usable approach carved for them. Zero with a
        /// non-empty <see cref="RR3DOptions.Boundary"/> means the cell cannot reach its neighbours and the
        /// district will be sealed — a condition the provider logs rather than silently ships.
        /// </summary>
        public int PerimeterSlots;

        public int ViolationCount => Gate == null ? -1 : Gate.Fails.Count;
    }

    /// <summary>
    /// The entry point: biome + size + seed → D bands of tiles, the program graph, and the Z doors.
    ///
    /// <para><b>The seed decides everything, in a fixed order.</b> Archetype, depth and the
    /// above/below counts are drawn from a <i>meta</i> stream keyed on <c>(seed, biome, W, H)</c>;
    /// the layout then runs on a second stream keyed on the resolved counts. Splitting them is what
    /// makes the golden fixture possible: the meta stream is a handful of draws that a port can match
    /// exactly, so "same seed, same archetype, same depth" is provable even before a single tile is
    /// compared.</para>
    /// </summary>
    public static class RR3DGenerate
    {
        public const uint DefaultSeed = 4242u;

        public static RR3DWorld Run(string biome, string sizeKey, RR3DOptions opts = null)
        {
            opts ??= RR3DOptions.Default;
            if (!RR3DCatalog.Archetypes.ContainsKey(biome)) biome = "mane";

            (int W, int H) dim = RR3DCatalog.Sizes.TryGetValue(sizeKey ?? "", out (int, int) d)
                ? d
                : RR3DCatalog.Sizes[RR3DCatalog.DefaultSize];
            int W = dim.W, H = dim.H;

            uint seed = opts.Seed ?? DefaultSeed;
            if (seed == 0) seed = DefaultSeed;

            var metaRnd = new RR3DRng(seed ^ RR3DRng.Hash("meta:" + biome + ":" + dim.W + "x" + dim.H));

            string[] archList = RR3DCatalog.Archetypes[biome];
            string archetype = opts.Archetype != null && opts.Archetype != "auto" && Array.IndexOf(archList, opts.Archetype) >= 0
                ? opts.Archetype
                : metaRnd.Pick(archList);

            int depth = opts.Depth ?? metaRnd.Pick(new[] { 2, 3, 3, 4 });
            depth = RR3DRng.Clamp(depth, 1, 5);

            (int above, int below) = RR3DVertical.ResolveCounts(biome, archetype, dim.H, opts, metaRnd);

            var ctx = new RR3DCtx(biome, archetype, dim.W, dim.H, depth, seed)
            {
                Datums = RR3DVertical.ComputeDatums(biome, dim.H, above, below),
                Rnd = new RR3DRng(seed ^ RR3DRng.Hash(
                    biome + ":" + archetype + ":" + dim.W + "x" + dim.H + "x" + depth + ":" + above + ":" + below))
            };
            ctx.Mirror = ctx.Rnd.Next() < 0.5;

            RR3DMassing.Build(ctx);

            List<RR3DGrid> asBuilt = RR3DCarve.Build(ctx);
            RR3DCarve.DecayResult decay = RR3DCarve.ApplyDecay(ctx, asBuilt);

            // District seams go in after the geometry is settled and BEFORE the gate, so the gate judges
            // the band the player will actually get and the repair pass can connect a gallery that came
            // out stranded. Doing it after repair would leave the galleries unverified.
            int perimeterSlots = 0;
            if (opts.Boundary != null && opts.Boundary.Length > 0 && decay.Slices.Count > 0)
            {
                perimeterSlots = RR3DPerimeter.Carve(decay.Slices[0], opts.Boundary, W, H);
            }

            RR3DRepair.RepairResult repair = RR3DRepair.Repair(ctx, decay.Slices);

            // NOT re-carved after repair, and that is a deliberate stopping point rather than an oversight.
            //
            // Re-carving restores all 22 slot approaches (repair lays ladders straight through the ledges,
            // so the post-repair count drops to 14/22), but the restored ledges are then standable islands
            // that nothing connects to, and the gate fails 68. Making them reachable needs a vertical
            // circulation spine on each shared wall — level design, not a carve pass — and it has to be
            // built by the massing with the boundary in view rather than retrofitted afterwards.
            //
            // Measured on mane/Compact/s4 with all 22 slots open: 22 carved, 14/22 approaches standable,
            // gate clean. That is enough for the z doors and for a single cell; a multi-cell district needs
            // the spine. See RR3DPerimeter and the district notes in the memory log.
            RR3DDressing dress = RR3DDresser.Dress(ctx, repair.Slices);

            var world = new RR3DWorld
            {
                Biome = biome,
                Archetype = archetype,
                ArchetypeDesc = RR3DCatalog.ArchetypeDesc.TryGetValue(archetype, out string ad) ? ad : "",
                Size = sizeKey ?? RR3DCatalog.DefaultSize,
                Width = W,
                Height = H,
                Depth = depth,
                Above = above,
                Below = below,
                Mirrored = ctx.Mirror,
                Seed = seed,
                Portals = ctx.Portals,
                Nodes = ctx.Nodes,
                Edges = ctx.Edges,
                Dressing = dress,
                Gate = repair.Gate,
                Repairs = repair.Repairs,
                Scars = decay.Scars,
                Spawn = ctx.Spawn,
                EntryId = ctx.EntryId,
                ObjectiveId = ctx.ObjectiveId,
                CacheId = ctx.CacheId,
                PerimeterSlots = perimeterSlots
            };

            for (int z = 0; z < depth; z++)
            {
                RR3DSliceEnv env = SliceEnvFor(biome, z, depth, ctx.Datums.HasSky);
                world.SliceEnv.Add(env);
                world.SliceLabels.Add(SliceLabelFor(biome, z, depth));
                world.SliceRows.Add(repair.Slices[z].Rows());

                int zDoors = 0, props = 0, enemies = 0;
                for (int i = 0; i < dress.ZDoors.Count; i++) if (dress.ZDoors[i].Z == z) zDoors++;
                for (int i = 0; i < dress.Props.Count; i++) if (dress.Props[i].Z == z) props++;
                for (int i = 0; i < dress.Enemies.Count; i++) if (dress.Enemies[i].Z == z) enemies++;

                world.Blueprints.Add(new RR3DBandBlueprint
                {
                    Z = z,
                    RoomId = "rr3d_" + biome + "_" + archetype + "_s" + seed + "_z" + z,
                    Width = W,
                    Height = H,
                    NoMap = z > 0,
                    HasSky = env.HasSky,
                    Backwall = env.Backwall,
                    Color = env.Color,
                    Music = env.Music,
                    Label = world.SliceLabels[z],
                    ZDoorCount = zDoors,
                    PropCount = props,
                    EnemyCount = enemies,
                    TileData = RR3DTiles.ToTileDataString(repair.Slices[z].Cells, W, H),
                    UnknownTiles = RR3DTiles.CountUnknown(repair.Slices[z].Cells, W, H)
                });
            }

            return world;
        }

        public static string SliceLabelFor(string biome, int z, int D)
        {
            if (D == 1) return "Z0 \u00b7 Single-Slice 2D Cross-Section";
            if (z == 0)
            {
                if (biome == "mane") return "Z0 \u00b7 Street, Facades, Skybridges & Fire Escapes";
                if (biome == "stable") return "Z0 \u00b7 Atrium, Airlock & Main Concourse";
                if (biome == "plant") return "Z0 \u00b7 Yard, Gantry & Main Crane Hall";
                return "Z0 \u00b7 Main Interceptor, Shafts & Culverts";
            }
            if (z == D - 1 && D >= 3)
            {
                if (biome == "mane") return "Z" + z + " \u00b7 Rear Service Alleys & Deep Vaults";
                if (biome == "stable") return "Z" + z + " \u00b7 Overseer Core, Utility & Reactor";
                if (biome == "plant") return "Z" + z + " \u00b7 Sub-Plant Cooling & Transformer Vault";
                return "Z" + z + " \u00b7 Deep Sump & Forgotten Bunker";
            }
            if (biome == "mane") return "Z" + z + " \u00b7 Building Interiors" + (z > 1 ? " (Inner Wing " + z + ")" : "");
            if (biome == "stable") return "Z" + z + " \u00b7 Inhabitant Wings" + (z > 1 ? " (Deep Deck " + z + ")" : "");
            if (biome == "plant") return "Z" + z + " \u00b7 Control Booths & Workshops" + (z > 1 ? " (Bay " + z + ")" : "");
            return "Z" + z + " \u00b7 Pump Stations & Cisterns" + (z > 1 ? " (Gallery " + z + ")" : "");
        }

        /// <summary>
        /// Back-wall texture per band, one row per biome, indexed by band.
        ///
        /// <para><b>Every name here must exist in <c>TileTextureLookup.asset</c>.</b> The port shipped
        /// <c>tStable</c>, which does not — the table has <c>tTiles</c> where Stable was meant — and the
        /// renderer silently falls back to <c>tBackWall</c>. A wrong backwall is not a crash: it is every
        /// Stable interior drawn in Mane concrete.</para>
        /// </summary>
        private static readonly Dictionary<string, string[]> BackWalls =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "mane",   new[] { "sky", "tBackWall", "tConcreteDirt", "tConRough", "tMbase" } },
                { "stable", new[] { "tTiles", "tTiles", "tConRough", "tMbase", "tConcreteDirt" } },
                { "plant",  new[] { "sky", "tConRough", "tConcreteDirt", "tMbase", "tBrick" } },
                { "sewer",  new[] { "tBrick", "tConRough", "tConcreteDirt", "tMbase", "tBackWall" } }
            };

        /// <summary>
        /// Music per biome, from <c>MusicCatalog.asset</c>.
        ///
        /// <para><b>The port used to emit <c>"music_" + biome</c></b> — <c>music_mane</c>, <c>music_stable</c>
        /// — and none of those ids exist. The catalog's ids carry a track number: <c>music_mane_1</c>,
        /// <c>music_stable_2</c>. An unresolvable track is not an error anywhere in the chain, so the whole
        /// district simply played silence. Sewer has a single track; the index is clamped.</para>
        /// </summary>
        private static readonly Dictionary<string, string[]> MusicTracks =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                { "mane",   new[] { "music_mane_1", "music_mane_2" } },
                { "stable", new[] { "music_stable_1", "music_stable_2" } },
                { "plant",  new[] { "music_plant_1", "music_plant_2" } },
                { "sewer",  new[] { "music_sewer_1" } }
            };

        /// <summary>
        /// Backdrop tint keyword per biome.
        ///
        /// <para><b>This is a keyword, not a name.</b> <c>RoomBackdropRenderer.ResolveEnvironmentTint</c>
        /// switches on a fixed vocabulary (<c>green</c>, <c>red</c>, <c>fire</c>, <c>lab</c>, <c>blood</c>,
        /// …) and returns white for anything else. The port emitted <c>"mane_z0"</c>, so every band of every
        /// biome fell through to white and the colour scheme did nothing at all.</para>
        /// </summary>
        private static readonly Dictionary<string, string> BiomeTint =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "mane", string.Empty },  // the street is lit by sky; a tint would fight the sky band
                { "stable", "lab" },
                { "plant", "fire" },
                { "sewer", "green" }
            };

        public static RR3DSliceEnv SliceEnvFor(string biome, int z, int D, bool hasAboveSky)
        {
            bool sky0 = z == 0 && hasAboveSky;

            string bw = sky0
                ? "sky"
                : (BackWalls.TryGetValue(biome, out string[] w) ? w[Math.Min(z, 4)] : "tBackWall");
            if (bw == "sky" && !sky0) bw = "tConRough";

            string music = "music_0";
            if (MusicTracks.TryGetValue(biome, out string[] tracks) && tracks.Length > 0)
            {
                music = tracks[Math.Min(z, tracks.Length - 1)];
            }

            return new RR3DSliceEnv
            {
                HasSky = sky0,
                Backwall = bw,
                Color = BiomeTint.TryGetValue(biome, out string tint) ? tint : string.Empty,
                Music = music
            };
        }
    }
}
