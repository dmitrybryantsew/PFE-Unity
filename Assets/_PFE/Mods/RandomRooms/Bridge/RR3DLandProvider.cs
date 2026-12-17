using System;
using System.Collections.Generic;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core.RR3D;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Unity
{
    /// <summary>
    /// The banded district land: a grid of cells, each carrying <c>D</c> stacked bands on one
    /// <c>(x, y)</c>.
    ///
    /// <para><b>Why this is a separate provider rather than a fifth <c>LandId</c> on
    /// <see cref="RandomRoomsLandProvider"/>.</b> That provider is built around one room per cell and a
    /// flat grid: its growth rules, its depth-axis orientation, its start/exit cells and its canvas
    /// negotiation all assume <c>z = 0</c>. A banded land changes every one of those at once, so
    /// threading it through would put two incompatible models behind one <c>if</c>. Two providers
    /// registered side by side is the same shape the host already supports — the registry dispatches on
    /// <c>HandlesLand</c>.</para>
    ///
    /// <para><b>One depth for the whole district.</b> <c>RR3DGenerate.Run</c> rolls a depth per world
    /// from its own meta stream, which is right for a one-off lab run and wrong for a district: bands are
    /// addressed by <c>z</c>, so two cells with different depths would leave <c>z = 3</c> absent in one of
    /// them and a <c>zstep</c> door there would be refused. The district therefore draws its depth once,
    /// from its own stream keyed <c>"district:depth:"</c>, and passes it to every cell.</para>
    ///
    /// <para><b>No expansion.</b> A district is a finite, coherent block: growing it one cell at a time
    /// would break the depth invariant above and leave the new cell's boundary slots opening into
    /// nothing. <see cref="TryExpandLand"/> says so rather than returning a plausible empty result.</para>
    /// </summary>
    public sealed class RR3DLandProvider : IProceduralLandProvider
    {
        public const string LandId = "rr_3d";

        public const string SettingDistrictWidth = "district_width";
        public const string SettingDistrictHeight = "district_height";
        public const string SettingCanvas = "district_canvas";
        public const string SettingDepth = "district_depth";

        /// <summary>Floors above the ground datum, or 0 to let the vertical resolver decide.</summary>
        public const string SettingAbove = "district_above";

        /// <summary>Basements below the ground datum, or 0 to let the vertical resolver decide.</summary>
        public const string SettingBelow = "district_below";

        /// <summary>Archetype id, or empty/"auto" for the biome's rolled one.</summary>
        public const string SettingArchetype = "district_archetype";

        public const int DefaultDistrictWidth = 1;
        public const int DefaultDistrictHeight = 1;
        public const int MaxDistrictSide = 3;

        private static readonly ProceduralLandDescriptor[] Descriptors =
        {
            new ProceduralLandDescriptor
            {
                LandId = LandId,
                DisplayName = "Random Rooms - Banded District",
                SupportsSeed = true,
                Biomes = (string[])RR3DCatalog.Biomes.Clone(),
                DefaultBiome = "mane",
                InitialBoundsMin = Vector3Int.zero,
                // Nominal only: BuildInitialLand replaces z with the district's rolled depth, and x/y
                // with the configured grid. A descriptor is a menu entry, not a promise about the build.
                InitialBoundsMax = new Vector3Int(DefaultDistrictWidth, DefaultDistrictHeight, 4),
                Tip = "rnd",
                Stage = 1
            }
        };

        private readonly Dictionary<string, ProceduralLandLaunchRequest> _pending =
            new Dictionary<string, ProceduralLandLaunchRequest>(StringComparer.OrdinalIgnoreCase);

        private readonly IModSettings _settings;

        /// <summary>
        /// The settings the live district was built from: <see cref="_settings"/> with the launch
        /// request's frozen snapshot layered on top. Re-assigned per build in
        /// <see cref="BuildInitialLand"/> — canvas, district size, band depth and the vertical
        /// counts all read through it, so a client replaying the host's request builds the host's
        /// district instead of its own.
        /// </summary>
        private IModSettings _effective;

        public RR3DLandProvider(IModSettings settings = null)
        {
            _settings = settings;
            _effective = settings;
        }

        public uint CurrentSeed { get; private set; }
        public string CurrentBiome { get; private set; } = "mane";
        public string CurrentCanvas { get; private set; } = RR3DCatalog.DefaultSize;
        public int CurrentDepth { get; private set; }
        public int CurrentDistrictWidth { get; private set; } = DefaultDistrictWidth;
        public int CurrentDistrictHeight { get; private set; } = DefaultDistrictHeight;
        public int CurrentBandCount => CurrentDepth;
        public int CurrentRoomCount { get; private set; }
        public int CurrentPerimeterSlots { get; private set; }
        public int CurrentGateFails { get; private set; }
        public Vector3Int StartRoomPosition { get; private set; }

        public bool HandlesLand(string landId) =>
            string.Equals(landId, LandId, StringComparison.OrdinalIgnoreCase);

        public IReadOnlyList<ProceduralLandDescriptor> GetDescriptors() => Descriptors;

        public ProceduralLandDescriptor GetDescriptor(string landId)
        {
            for (int i = 0; i < Descriptors.Length; i++)
            {
                if (string.Equals(Descriptors[i].LandId, landId, StringComparison.OrdinalIgnoreCase))
                {
                    return Descriptors[i];
                }
            }
            return null;
        }

        public void SetPendingLaunchRequest(ProceduralLandLaunchRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.LandId) || !HandlesLand(request.LandId))
            {
                return;
            }
            _pending[request.LandId] = request;
        }

        public ProceduralLandLaunchRequest GetPendingLaunchRequest(string landId)
        {
            if (string.IsNullOrEmpty(landId)) return null;
            return _pending.TryGetValue(landId, out var request) ? request : null;
        }

        /// <summary>
        /// Freeze a launch request into something another machine can replay: a concrete seed, a
        /// concrete biome, and a snapshot of every setting this district's geometry is derived from.
        /// See <see cref="IProceduralLandProvider.FreezeLaunchRequest"/> for why the host resolves the
        /// seed before it announces the land rather than during the build.
        /// </summary>
        public ProceduralLandLaunchRequest FreezeLaunchRequest(ProceduralLandLaunchRequest request)
        {
            request ??= new ProceduralLandLaunchRequest();
            request.LandId = LandId;
            request.Seed = ResolveSeed(request);
            // ResolveBiome normalizes to a known id and falls back to "mane", so this both validates
            // and fills: a frozen request never carries a biome the generator cannot build.
            request.Biome = ResolveBiome(request);

            if (request.Settings == null || request.Settings.Count == 0)
            {
                request.Settings = SnapshotSettings(_settings);
            }

            return request;
        }

        /// <summary>
        /// The seed this request builds with. A named seed is honoured verbatim; the 0 case is mapped
        /// because xorshift32 degenerates at zero.
        /// </summary>
        private static uint ResolveSeed(ProceduralLandLaunchRequest request)
        {
            uint seed = request != null && request.Seed.HasValue
                ? request.Seed.Value
                : (uint)new System.Random().Next(1, int.MaxValue);
            return seed == 0 ? 1337u : seed;
        }

        /// <summary>The live settings with this request's frozen snapshot layered on top.</summary>
        private IModSettings BuildEffectiveSettings(ProceduralLandLaunchRequest request)
        {
            Dictionary<string, string> layer = request != null ? request.Settings : null;
            if (layer == null || layer.Count == 0) return _settings;
            return new OverrideModSettings(_settings, layer);
        }

        /// <summary>
        /// Every setting the build reads, at the value the build would actually use — the same helpers
        /// the build calls, so the snapshot cannot drift from the district it describes.
        /// </summary>
        private static Dictionary<string, string> SnapshotSettings(IModSettings source)
        {
            string archetype = ResolveArchetype(source);
            var invariant = System.Globalization.CultureInfo.InvariantCulture;

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SettingCanvas] = ResolveCanvas(source),
                [SettingDistrictWidth] = ClampSide(source, SettingDistrictWidth, DefaultDistrictWidth).ToString(invariant),
                [SettingDistrictHeight] = ClampSide(source, SettingDistrictHeight, DefaultDistrictHeight).ToString(invariant),
                // Raw, not resolved: "0 = let the seed roll it" is an instruction, and rolling the
                // depth here would make the client build a fixed district the host never built.
                [SettingDepth] = (source != null ? source.GetInt(SettingDepth, 0) : 0).ToString(invariant),
                [SettingAbove] = (source != null ? source.GetInt(SettingAbove, -1) : -1).ToString(invariant),
                [SettingBelow] = (source != null ? source.GetInt(SettingBelow, -1) : -1).ToString(invariant),
                [SettingArchetype] = string.IsNullOrEmpty(archetype) ? "auto" : archetype,
            };
        }

        public ProceduralLandBuildResult BuildInitialLand(ProceduralLandLaunchRequest request)
        {
            // Layer the request's frozen settings over the live ones before anything reads a setting.
            _effective = BuildEffectiveSettings(request);

            CurrentSeed = ResolveSeed(request);
            CurrentBiome = ResolveBiome(request);
            CurrentCanvas = ResolveCanvas(_effective);

            CurrentDistrictWidth = ClampSide(_effective, SettingDistrictWidth, DefaultDistrictWidth);
            CurrentDistrictHeight = ClampSide(_effective, SettingDistrictHeight, DefaultDistrictHeight);
            CurrentDepth = ResolveDepth(_effective);

            var result = new ProceduralLandBuildResult
            {
                Success = true,
                LandId = LandId,
                BoundsMin = Vector3Int.zero,
                BoundsMax = new Vector3Int(CurrentDistrictWidth, CurrentDistrictHeight, CurrentDepth),
                StartRoomPosition = Vector3Int.zero
            };

            CurrentRoomCount = 0;
            CurrentPerimeterSlots = 0;
            CurrentGateFails = 0;

            for (int cy = 0; cy < CurrentDistrictHeight; cy++)
            {
                for (int cx = 0; cx < CurrentDistrictWidth; cx++)
                {
                    // A cell opens a side only when a neighbour exists on it. Opening the district's
                    // outer edges would carve doors into nothing — the exact case
                    // RoomTransitionManager.ReportMissingLayer was written to name.
                    int[] boundary = RR3DPorts.OpenTowards(
                        right: cx + 1 < CurrentDistrictWidth,
                        left: cx > 0,
                        bottom: cy + 1 < CurrentDistrictHeight,
                        top: cy > 0);

                    uint cellSeed = CellSeedFor(CurrentSeed, cx, cy);
                    RR3DWorld world = RR3DGenerate.Run(CurrentBiome, CurrentCanvas, new RR3DOptions
                    {
                        Seed = cellSeed,
                        Depth = CurrentDepth,
                        Boundary = boundary,
                        Above = ResolveCount(_effective, SettingAbove),
                        Below = ResolveCount(_effective, SettingBelow),
                        Archetype = ResolveArchetype(_effective)
                    });

                    CurrentPerimeterSlots += world.PerimeterSlots;
                    if (world.Gate != null) CurrentGateFails += world.Gate.Fails.Count;

                    EmitCell(result, world, cx, cy, boundary);
                }
            }

            if (CurrentDistrictWidth > 1 || CurrentDistrictHeight > 1)
            {
                // Say what the seam can and cannot do, once per build. A district whose gate is not clean
                // still plays, but a cell the player cannot leave is a bug report waiting to happen, and
                // the number is the only way to tell the two apart without a debugger.
                Debug.Log(
                    $"[RandomRooms] Banded district {CurrentDistrictWidth}x{CurrentDistrictHeight}x{CurrentDepth} " +
                    $"(canvas {CurrentCanvas}, biome {CurrentBiome}, seed {CurrentSeed}): " +
                    $"{CurrentPerimeterSlots} boundary slots carved, gate fails {CurrentGateFails}. " +
                    "A multi-cell district is still experimental: the perimeter pass carves each slot's " +
                    "approach but does not yet build the vertical spine that makes every gallery reachable, " +
                    "so a cell can be sealed. Prefer district_width/height = 1 for play.");
            }

            Debug.Log(
                $"[RandomRooms] Built '{LandId}': {CurrentRoomCount} rooms " +
                $"({CurrentDistrictWidth}x{CurrentDistrictHeight} cells x {CurrentDepth} bands) at " +
                $"{RR3DCatalog.Sizes[CurrentCanvas].W}x{RR3DCatalog.Sizes[CurrentCanvas].H} tiles " +
                $"(seed {CurrentSeed}, biome {CurrentBiome}, arch per cell).");

            return result;
        }

        /// <summary>
        /// A district is finite. Refusing here is the honest answer: the alternative is a result that
        /// claims success and a frontier that opens boundary slots into cells nobody built.
        /// </summary>
        public ProceduralLandExpansionResult TryExpandLand(
            string landId,
            Vector3Int playerRoomPos,
            Vector3Int currentBoundsMin,
            Vector3Int currentBoundsMax)
        {
            return new ProceduralLandExpansionResult { Expanded = false };
        }

        // ---- build helpers -----------------------------------------------------------------------

        private void EmitCell(ProceduralLandBuildResult result, RR3DWorld world, int cx, int cy, int[] boundary)
        {
            var open = new bool[RR3DPorts.Count];
            if (boundary != null)
            {
                for (int i = 0; i < boundary.Length; i++)
                {
                    int p = boundary[i];
                    if (p >= 0 && p < open.Length) open[p] = true;
                }
            }

            for (int z = 0; z < world.Depth; z++)
            {
                RR3DBandBlueprint band = world.Blueprints[z];
                var bp = new ProceduralRoomBlueprint
                {
                    Position = new Vector3Int(cx, cy, z),
                    RoomId = band.RoomId,
                    Archetype = ArchetypeFor(world, z),
                    // Danger follows depth, not area: the whole point of a banded district is that going
                    // up is going deeper into it.
                    Danger = Mathf.Clamp(2 + z * 2, 0, 20),
                    DifficultyOffset = 0f,
                    TileDataString = band.TileData,
                    Width = band.Width,
                    Height = band.Height,
                    NoMap = band.NoMap,
                    // Ports only where an approach was carved. RR3DWorld.Run carves the boundary on
                    // Slices[0] and nowhere else, so stamping the lattice on every band asked LinkRooms to
                    // open 22 doors per upper band into solid rock — a door with no gallery behind it, and
                    // a neighbour wall carved where the neighbour has none. Upper-band inter-cell links
                    // need the vertical spine (see the district notes); until then the honest answer is
                    // "this band has no edges".
                    DoorPorts = PortsFor(open, z)
                };

                // Band 0 of the entry cell is where the player arrives; every other band gets none, or the
                // player would be able to spawn on a band they never unlocked.
                if (cx == 0 && cy == 0 && z == 0 && world.Spawn.HasValue)
                {
                    bp.HasPlayerSpawn = true;
                    bp.As3PlayerSpawn = new Vector2Int(world.Spawn.Value.X, world.Spawn.Value.Y);
                    StartRoomPosition = new Vector3Int(cx, cy, z);
                }

                bp.Environment = new ProceduralRoomEnvironment
                {
                    MusicTrack = string.IsNullOrEmpty(band.Music) ? "music_0" : band.Music,
                    ColorScheme = band.Color ?? string.Empty,
                    BackgroundWall = band.Backwall ?? string.Empty,
                    // `band.HasSky` is RR3D's architectural "open air above the street" flag, which
                    // selects `Backwall = "sky"`. It is not AS3 `<options sky="1">` — the Thunder
                    // Head arena that forces flight. Procedural rooms never opt into that mode.
                    HasSky = false,
                    BorderType = 0,
                    VisibilityMultiplier = 1f
                };

                EmitObjects(bp, world, z);

                result.Rooms.Add(bp);
                CurrentRoomCount++;
            }
        }

        /// <summary>
        /// The band's content as host spawns.
        ///
        /// <para><b>The z doors are the only entries the engine depends on.</b> Everything else is flavour
        /// that the host may or may not resolve to a real object id, and a missing one costs a prop. A
        /// missing <c>indoor2</c> costs the whole vertical structure of the land: with no door on a band,
        /// that band is unreachable no matter how good its geometry is.</para>
        ///
        /// <para>The direction rides the <c>zstep</c> attribute, which <c>ParseLegacyParameters</c> keeps
        /// as an attribute because it only special-cases <c>code</c> and <c>uid</c>. That is why it can be
        /// expressed in the legacy parameter string at all.</para>
        /// </summary>
        private static void EmitObjects(ProceduralRoomBlueprint bp, RR3DWorld world, int z)
        {
            RR3DDressing dress = world.Dressing;
            if (dress == null) return;

            for (int i = 0; i < dress.ZDoors.Count; i++)
            {
                RR3DZDoor door = dress.ZDoors[i];
                if (door.Z != z) continue;

                bp.Objects.Add(new ProceduralObjectSpawn
                {
                    // The door's own id, not a constant. The massing already varies it per portal
                    // (`indoor2`/`indoor4` above ground, `indoor3` in the underground stack), and the host
                    // resolves each to a different visual. Hardcoding `indoor2` threw that away, so every
                    // hatch in the district looked like the same door.
                    Id = string.IsNullOrEmpty(door.Id) ? "indoor2" : door.Id,
                    Type = "obj",
                    As3TileCoord = new Vector2Int(door.X, door.Y),
                    Parameters = "allact=\"comein\" zstep=\"" + door.ZDelta.ToString("+0;-0") + "\""
                });
            }

            // Lights were generated and then dropped on the floor. `RoomBackdropRenderer` creates a static
            // light only for an object carrying the `light` attribute (AS3 `Box.as:377`), and it explicitly
            // refuses to infer one from an id containing "light"/"lamp" — so an unemitted lamp is darkness,
            // not a guess the renderer can make.
            for (int i = 0; i < dress.Lights.Count; i++)
            {
                RR3DProp lamp = dress.Lights[i];
                if (lamp.Z != z) continue;
                bp.Objects.Add(new ProceduralObjectSpawn
                {
                    Id = lamp.Id,
                    Type = "obj",
                    As3TileCoord = new Vector2Int(lamp.X, lamp.Y),
                    Parameters = "light=\"1\""
                });
            }

            for (int i = 0; i < dress.Enemies.Count; i++)
            {
                RR3DProp e = dress.Enemies[i];
                if (e.Z != z) continue;
                bp.Objects.Add(Spawn(e));
            }

            for (int i = 0; i < dress.Turrets.Count; i++)
            {
                RR3DProp t = dress.Turrets[i];
                if (t.Z != z) continue;
                bp.Objects.Add(Spawn(t));
            }

            for (int i = 0; i < dress.Props.Count; i++)
            {
                RR3DProp p = dress.Props[i];
                if (p.Z != z) continue;
                bp.Objects.Add(Spawn(p));
            }

            // Wall decorations were never emitted, so every band was bare concrete while the flat
            // generator's rooms had posters, pipes and vents. `RRFurnish.BACKS` owns the ids.
            for (int i = 0; i < dress.Backs.Count; i++)
            {
                RR3DProp back = dress.Backs[i];
                if (back.Z != z) continue;
                bp.BackgroundDecorations.Add(new ProceduralBackDecoration
                {
                    Id = back.Id,
                    As3TileCoord = new Vector2Int(back.X, back.Y)
                });
            }
        }

        private static ProceduralObjectSpawn Spawn(RR3DProp prop)
        {
            return new ProceduralObjectSpawn
            {
                Id = prop.Id,
                Type = RandomRoomsBlueprintBuilder.GetSpawnType(prop.Id),
                As3TileCoord = new Vector2Int(prop.X, prop.Y),
                Parameters = string.Empty
            };
        }

        /// <summary>
        /// Door quality per slot: <c>2</c> for an open slot, <c>0</c> for a closed one.
        ///
        /// <para><c>ProceduralLandBuilder.LinkRooms</c> takes <c>min(qualityA, qualityB)</c> and skips the
        /// pair below <c>2</c>, so 2 is the smallest value that actually opens a door. Writing 3 would ask
        /// <c>DoorCarver</c> for the wider opening, which a district wall does not need.</para>
        /// </summary>
        private static int[] PortsFor(bool[] open, int z)
        {
            var ports = new int[RR3DPorts.Count];
            // Band 0 is the only band RR3DPerimeter carved, so it is the only band whose edge tiles are
            // walkable. Quality 0 tells LinkRooms to skip the pair entirely.
            if (z != 0 || open == null) return ports;
            for (int i = 0; i < ports.Length; i++)
            {
                ports[i] = open[i] ? 2 : 0;
            }
            return ports;
        }

        private static string ArchetypeFor(RR3DWorld world, int z)
        {
            // The host archetype drives which populator rules apply, not which geometry was built — the
            // geometry is already in TileData. Band 0 is the street and the rest are interiors, so the
            // band index is the honest answer rather than the generator's archetype name, which is per
            // cell and would make every band of one cell look alike.
            if (z == 0) return "pass";
            return "hall";
        }

        private static string ResolveCanvas(IModSettings source)
        {
            string raw = source != null ? source.GetString(SettingCanvas, RR3DCatalog.DefaultSize) : null;
            return !string.IsNullOrEmpty(raw) && RR3DCatalog.Sizes.ContainsKey(raw)
                ? raw
                : RR3DCatalog.DefaultSize;
        }

        private static int ClampSide(IModSettings source, string key, int fallback)
        {
            int value = source != null ? source.GetInt(key, fallback) : fallback;
            return Mathf.Clamp(value, 1, MaxDistrictSide);
        }

        /// <summary>
        /// An optional floor count, or <c>null</c> to let <see cref="RR3DVertical.ResolveCounts"/> roll one.
        ///
        /// <para><b>Null is not zero.</b> <c>Above = 0</c> is a meaningful instruction — "build the
        /// underground stack" — so a setting that is absent (or negative) has to become <c>null</c>, not 0,
        /// or every land would silently lose its surface.</para>
        /// </summary>
        private static int? ResolveCount(IModSettings source, string key)
        {
            if (source == null) return null;
            int value = source.GetInt(key, -1);
            return value >= 0 ? value : (int?)null;
        }

        /// <summary>
        /// The archetype override, or <c>null</c> to let the meta stream pick one. Validated against the
        /// biome's own list by <see cref="RR3DGenerate.Run"/>, which ignores an unknown name rather than
        /// failing — so passing a stale id here costs a flavour, not a build.
        /// </summary>
        private static string ResolveArchetype(IModSettings source)
        {
            string raw = source != null ? source.GetString(SettingArchetype, string.Empty) : string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim().ToLowerInvariant();
            return raw == "auto" ? null : raw;
        }

        private string ResolveBiome(ProceduralLandLaunchRequest request)        {
            if (request != null && !string.IsNullOrEmpty(request.Biome))
            {
                string wanted = request.Biome.ToLowerInvariant();
                for (int i = 0; i < RR3DCatalog.Biomes.Length; i++)
                {
                    if (RR3DCatalog.Biomes[i] == wanted) return wanted;
                }
            }
            return "mane";
        }

        /// <summary>
        /// The district's depth, drawn once and shared by every cell.
        ///
        /// <para><b>A separate stream, on purpose.</b> <c>RR3DGenerate.Run</c> already rolls a depth, but
        /// from a per-world meta stream whose position depends on whether an archetype was overridden — so
        /// two cells of one district would disagree. Keying this on <c>"district:depth:"</c> makes the
        /// depth a property of the district rather than of whichever cell happened to be built first, and
        /// leaves <c>Run</c>'s own draw untouched for the lab's benefit.</para>
        /// </summary>
        private int ResolveDepth(IModSettings source)
        {
            int forced = source != null ? source.GetInt(SettingDepth, 0) : 0;
            if (forced >= 1 && forced <= 5) return forced;

            var rng = new RR3DRng(CurrentSeed ^ RR3DRng.Hash("district:depth:" + CurrentBiome + ":" + CurrentCanvas));
            return RR3DRng.Clamp(rng.Pick(new[] { 2, 3, 3, 4 }), 1, 5);
        }

        /// <summary>
        /// Each cell gets its own world, so each needs its own seed — derived, not random, or the same
        /// district would differ between two loads of one save.
        ///
        /// <para><b>Public because it is a contract, not an implementation detail.</b> "Every cell of a
        /// district is a different place" is the whole point of a district over a single big room, and it
        /// rests entirely on this hash: the coordinate must reach the seed, and two cells must not collide.
        /// A 1×1 district cannot show the difference — it has one cell — so the only way to pin the rule
        /// is to test the derivation directly. See <c>Phase8DistrictTests.CellSeedFor_*</c>.</para>
        /// </summary>
        public static uint CellSeedFor(uint districtSeed, int cx, int cy)
        {
            uint h = districtSeed ^ RR3DRng.Hash("cell:" + cx + "," + cy);
            return h == 0 ? 1337u : h;
        }
    }
}
