using System;
using System.Collections.Generic;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Unity
{
    /// <summary>
    /// Procedural land provider for 'random_rooms' (5x5, dynamically growing), 'rr_showroom'
    /// (4x3 archetype showcase), 'rr_block' (one large building-sized room) and 'rr_profile' (one
    /// room built for perf measurement). Pure-ModAPI implementation: returns room blueprints and
    /// never touches host map/runtime internals — the host's ProceduralLandBuilder materialises them.
    /// </summary>
    public sealed class RandomRoomsLandProvider : IProceduralLandProvider
    {
        public const string LandId = "random_rooms";
        public const string ShowroomLandId = "rr_showroom";

        /// <summary>
        /// A single canvas the size of a building, not a screen: the whole land is ONE room, so the
        /// player walks a continuous interior of ~150 in-game-sized rooms instead of a grid of
        /// separate 48x25 cells joined by doors. See <see cref="RRCompoundPlan"/> for how the canvas
        /// is cut into suites so room count grows while room size stays authored.
        /// </summary>
        public const string BlockLandId = "rr_block";

        /// <summary>
        /// A measurement land: ONE room at a fixed canvas, always populated with the real content
        /// (enemies included), always the same seed unless one is given. It exists so a perf capture
        /// has a reproducible subject — see <c>prof reset</c> / <c>prof dump</c> in the console.
        /// Deliberately separate from <see cref="BlockLandId"/>: the block is a play land whose canvas
        /// the player tunes, and a capture whose subject changes between runs measures nothing.
        /// </summary>
        public const string ProfileLandId = "rr_profile";

        public const string SettingBlockWidth = "block_width";
        public const string SettingBlockHeight = "block_height";
        public const int DefaultBlockWidth = 200;
        public const int DefaultBlockHeight = 100;

        public const string SettingProfileWidth = "profile_width";
        public const string SettingProfileHeight = "profile_height";
        public const int DefaultProfileWidth = 200;
        public const int DefaultProfileHeight = 100;

        /// <summary>
        /// The seed the profile land builds when the launch request carries none. Fixed, because two
        /// captures taken at different seeds are not comparable: room contents (and therefore the unit
        /// and prop counts that the per-tick cost is proportional to) are seed-derived.
        /// </summary>
        public const uint DefaultProfileSeed = 1337u;

        /// <summary>
        /// Whether a multi-room land's arrival room is built peaceful (no enemies, no hazards).
        /// Default ON, which is RandomRooms v13's own rule: <c>RRContentPlan</c> sets
        /// <c>peaceful = mood == "arrival"</c> and skips every danger pass when it is set. Turn it
        /// OFF to have enemies in the first room as well — useful when the thing being tested is
        /// combat rather than arrival.
        /// </summary>
        public const string SettingPeacefulArrival = "peaceful_arrival";

        public const string SettingLandWidth = "land_width";
        public const string SettingLandHeight = "land_height";
        public const string SettingEndlessGrowth = "endless_growth";
        public const string SettingRoomSizeMode = "room_size_mode";
        public const string SettingRoomWidth = "room_width";
        public const string SettingRoomHeight = "room_height";

        /// <summary>Legacy single-value canvas key ("80x40"), superseded by the two numeric keys.</summary>
        public const string SettingRoomSizeLegacy = "room_size";

        public const int MinLandDimension = 2;
        public const int MaxLandDimension = 10;
        public const int DefaultLandWidth = 5;
        public const int DefaultLandHeight = 5;

        public const string RoomSizeModeRandom = "random";
        public const string RoomSizeModeFixed = "fixed";

        /// <summary>
        /// Room canvas bounds, in tiles. 48x25 is the authored AS3 grid and the floor: the 22 door
        /// slots sit on a fixed tile lattice (9 tiles apart across the top/bottom, 4 down each side)
        /// and the host carves them against the room's own walls, so a canvas may only grow past
        /// 48x25, never shrink below it.
        /// <para>The ceiling is a performance boundary, not a structural one. Measured per room
        /// (offline, 25-room land): 80x48 = 36 ms, 120x60 = 83 ms, 160x80 = 151 ms, 240x120 = 479 ms,
        /// 320x160 = 1.1 s, 500x250 = 5.7 s. All of them fill 100% of rooms except 500x250, which
        /// refuses about 1 in 25 (absorbed by the per-room seed retry). The cost is quadratic in the
        /// linear dimension, so a 10x10 land at 500x250 is roughly 10 minutes of generation and
        /// ~125k tile cells per room — usable for a perf experiment, not for play.</para>
        /// </summary>
        public const int MinRoomWidth = 48;
        public const int MaxRoomWidth = 500;
        public const int MinRoomHeight = 25;
        public const int MaxRoomHeight = 250;
        public const int DefaultRoomWidth = 64;
        public const int DefaultRoomHeight = 32;

        /// <summary>
        /// Above this many interior tiles a room is slow enough (seconds each) that the land build
        /// visibly stalls; the provider logs the expected cost so a long freeze is not mistaken for
        /// a hang. Chosen at the 240x120 measurement (479 ms/room).
        /// </summary>
        private const int HeavyCanvasTiles = 240 * 120;

        /// <summary>How many extra seeds a room gets before the land gives up on its canvas.</summary>
        private const int RoomSeedRetries = 3;

        private static readonly ProceduralLandDescriptor[] Descriptors =
        {
            new ProceduralLandDescriptor
            {
                LandId = LandId,
                DisplayName = "Random Rooms",
                SupportsSeed = true,
                Biomes = (string[])RRSynth.BIOMES.Clone(),
                DefaultBiome = "plant",
                InitialBoundsMin = Vector3Int.zero,
                InitialBoundsMax = new Vector3Int(5, 5, 1),
                Tip = "rnd",
                Stage = 1
            },
            new ProceduralLandDescriptor
            {
                LandId = ShowroomLandId,
                DisplayName = "Random Rooms Showroom",
                SupportsSeed = true,
                Biomes = (string[])RRSynth.BIOMES.Clone(),
                DefaultBiome = "plant",
                InitialBoundsMin = Vector3Int.zero,
                InitialBoundsMax = new Vector3Int(4, 3, 1),
                Tip = "rnd",
                Stage = 1
            },
            new ProceduralLandDescriptor
            {
                LandId = BlockLandId,
                DisplayName = "Random Rooms Block",
                SupportsSeed = true,
                Biomes = (string[])RRSynth.BIOMES.Clone(),
                DefaultBiome = "plant",
                InitialBoundsMin = Vector3Int.zero,
                InitialBoundsMax = new Vector3Int(1, 1, 1),
                Tip = "rnd",
                Stage = 1
            },
            new ProceduralLandDescriptor
            {
                LandId = ProfileLandId,
                DisplayName = "Random Rooms Profile",
                SupportsSeed = true,
                Biomes = (string[])RRSynth.BIOMES.Clone(),
                DefaultBiome = "plant",
                InitialBoundsMin = Vector3Int.zero,
                InitialBoundsMax = new Vector3Int(1, 1, 1),
                Tip = "rnd",
                Stage = 1
            }
        };

        private static readonly string[] ShowroomArchetypes =
        {
            "beg0", "beg1", "roof", "vert",
            "surf", "pass", "hall", "arena",
            "shop", "vault", "end", "end1"
        };

        private readonly Dictionary<string, ProceduralLandLaunchRequest> _pendingRequests =
            new Dictionary<string, ProceduralLandLaunchRequest>(StringComparer.OrdinalIgnoreCase);

        private readonly IModSettings _settings;

        /// <summary>
        /// The settings the live land is built and grown from: <see cref="_settings"/> with the
        /// launch request's frozen snapshot layered on top. Re-assigned per build in
        /// <see cref="BuildInitialLand"/>, read by every geometry decision — the grid, the canvas,
        /// the growth rule and the peaceful-arrival rule all go through it, so a client replaying the
        /// host's request cannot drift from the host's build.
        /// </summary>
        private IModSettings _effective;

        private uint _currentSeed;
        private string _currentBiome = "plant";
        private double _currentLandDifficulty;
        private RRMapPlan _currentPlanner;
        private int _currentSerial;
        private int _currentRoomWidth = RRSynth.GRID_W;
        private int _currentRoomHeight = RRSynth.GRID_H;

        /// <summary>
        /// Which way this land's depth runs across its rows. Set once per build from the biome — see
        /// <see cref="RROrientation"/> for why a biome owns this and what the two families are.
        /// </summary>
        private RRVerticalAxis _currentAxis = RRVerticalAxis.Down;

        private Vector3Int _startLandPos;
        private Vector3Int _exitLandPos;

        public RandomRoomsLandProvider(IModSettings settings = null)
        {
            _settings = settings;
            _effective = settings;
        }

        public uint CurrentSeed => _currentSeed;
        public string CurrentBiome => _currentBiome;

        /// <summary>Which way the live land's depth runs across its rows.</summary>
        public RRVerticalAxis CurrentAxis => _currentAxis;

        /// <summary>
        /// The cell the player arrives in. Placed by depth, not by corner, so a Mane land arrives at
        /// the bottom of the grid exactly as the authored <c>random_mane</c> does
        /// (<c>entryCoordinates {x:0, y:4}</c>).
        /// </summary>
        public Vector3Int StartRoomPosition => _startLandPos;

        /// <summary>
        /// The cell that carries the way out — the far end of the depth axis, i.e. the last row the
        /// initial land was built with. It deliberately does <b>not</b> follow growth: growth triggers
        /// one row before the frontier, so the exit always stays reachable one row behind it, and
        /// moving it would mean renaming and rebuilding a room the player may already have seen.
        /// </summary>
        public Vector3Int ExitRoomPosition => _exitLandPos;

        /// <summary>The canvas the live land's rooms are built at, in tiles.</summary>
        public int CurrentRoomWidth => _currentRoomWidth;

        /// <summary>The canvas the live land's rooms are built at, in tiles.</summary>
        public int CurrentRoomHeight => _currentRoomHeight;

        public bool HandlesLand(string landId)
        {
            return string.Equals(landId, LandId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(landId, ShowroomLandId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(landId, BlockLandId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(landId, ProfileLandId, StringComparison.OrdinalIgnoreCase);
        }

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
            _pendingRequests[request.LandId] = request;
        }

        public ProceduralLandLaunchRequest GetPendingLaunchRequest(string landId)
        {
            if (string.IsNullOrEmpty(landId)) return null;
            return _pendingRequests.TryGetValue(landId, out var request) ? request : null;
        }

        /// <summary>
        /// Freeze a launch request into something another machine can replay: a concrete seed, a
        /// concrete biome, and a snapshot of every setting this land's geometry is derived from.
        ///
        /// <para><b>Why the seed is resolved here and not in the build.</b> The host announces the
        /// request before it builds it (<c>MapBridge.PerformLandTransition</c> raises
        /// <c>OnHostLandTransitionStarted</c> first), so "roll the seed during the build" would
        /// announce one seed and build another. Freezing writes the number back into the request the
        /// build will read, which is what makes the announcement true rather than merely early.</para>
        /// </summary>
        public ProceduralLandLaunchRequest FreezeLaunchRequest(ProceduralLandLaunchRequest request)
        {
            string landId = request != null && HandlesLand(request.LandId) ? request.LandId : LandId;
            ProceduralLandDescriptor descriptor = GetDescriptor(landId);
            if (descriptor != null) landId = descriptor.LandId;

            request ??= new ProceduralLandLaunchRequest();
            request.LandId = landId;
            request.Seed = ResolveSeed(request, landId);

            if (string.IsNullOrEmpty(request.Biome) || !RRScene.Valid(request.Biome.ToLowerInvariant()))
            {
                request.Biome = ResolveDefaultBiome(descriptor);
            }

            if (request.Settings == null || request.Settings.Count == 0)
            {
                // Snapshot the EFFECTIVE values (clamped, with the legacy canvas already folded in),
                // not the raw strings: the receiver clamps again, and clamping a clamped number is
                // the identity, while a raw "999" would land on a different edge than the host's.
                request.Settings = SnapshotSettings(_settings);
            }

            return request;
        }

        /// <summary>The default biome a land of this id builds when none is chosen.</summary>
        private static string ResolveDefaultBiome(ProceduralLandDescriptor descriptor)
        {
            if (descriptor != null && !string.IsNullOrEmpty(descriptor.DefaultBiome)) return descriptor.DefaultBiome;
            if (descriptor?.Biomes != null && descriptor.Biomes.Length > 0) return descriptor.Biomes[0];
            return "plant";
        }

        /// <summary>
        /// The seed this request builds with. A request that names one is honoured verbatim; the
        /// profile land falls back to its fixed measurement seed; everything else rolls.
        /// </summary>
        private static uint ResolveSeed(ProceduralLandLaunchRequest request, string landId)
        {
            uint seed = request != null && request.Seed.HasValue
                ? request.Seed.Value
                : (uint)new System.Random().Next(1, int.MaxValue);

            // The profile land is a measurement subject: an unseeded run would build different
            // contents each time and no two captures could be compared.
            if (string.Equals(landId, ProfileLandId, StringComparison.OrdinalIgnoreCase) &&
                (request == null || !request.Seed.HasValue))
            {
                seed = DefaultProfileSeed;
            }

            // xorshift32 degenerates at 0; the AS3 original mapped a zero seed to 1337.
            return seed == 0 ? 1337u : seed;
        }

        /// <summary>
        /// The biome this request builds with: the requested one when the generator knows it, else
        /// the land's default. Extracted so a frozen request and a build can never disagree.
        /// </summary>
        private string ResolveBiome(ProceduralLandLaunchRequest request, string landId)
        {
            if (request != null && !string.IsNullOrEmpty(request.Biome) && RRScene.Valid(request.Biome.ToLowerInvariant()))
            {
                return request.Biome.ToLowerInvariant();
            }
            return ResolveDefaultBiome(GetDescriptor(landId));
        }

        /// <summary>The live settings with this request's frozen snapshot layered on top.</summary>
        private IModSettings BuildEffectiveSettings(ProceduralLandLaunchRequest request)
        {
            Dictionary<string, string> layer = request != null ? request.Settings : null;
            if (layer == null || layer.Count == 0) return _settings;
            return new OverrideModSettings(_settings, layer);
        }

        /// <summary>
        /// Every setting the build reads, at the value the build would actually use. A key missing
        /// here is a key a client is free to disagree about — which is the bug this snapshot exists
        /// to close, so the list is deliberately the full set rather than the ones that "matter".
        /// </summary>
        private Dictionary<string, string> SnapshotSettings(IModSettings source)
        {
            ResolveCanvasMax(source, out int maxWidth, out int maxHeight);

            string mode = SettingString(source, SettingRoomSizeMode, RoomSizeModeRandom);
            mode = string.Equals(mode, RoomSizeModeFixed, StringComparison.OrdinalIgnoreCase)
                ? RoomSizeModeFixed
                : RoomSizeModeRandom;

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SettingLandWidth] = ClampSetting(source, SettingLandWidth, DefaultLandWidth,
                    MinLandDimension, MaxLandDimension).ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingLandHeight] = ClampSetting(source, SettingLandHeight, DefaultLandHeight,
                    MinLandDimension, MaxLandDimension).ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingEndlessGrowth] = SettingBool(source, SettingEndlessGrowth, true).ToString(),
                [SettingPeacefulArrival] = SettingBool(source, SettingPeacefulArrival, false).ToString(),
                [SettingRoomSizeMode] = mode,
                // The canvas the seed will roll within, with any legacy "WxH" already folded in.
                [SettingRoomWidth] = maxWidth.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingRoomHeight] = maxHeight.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingBlockWidth] = ClampSetting(source, SettingBlockWidth, DefaultBlockWidth,
                    MinRoomWidth, MaxRoomWidth).ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingBlockHeight] = ClampSetting(source, SettingBlockHeight, DefaultBlockHeight,
                    MinRoomHeight, MaxRoomHeight).ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingProfileWidth] = ClampSetting(source, SettingProfileWidth, DefaultProfileWidth,
                    MinRoomWidth, MaxRoomWidth).ToString(System.Globalization.CultureInfo.InvariantCulture),
                [SettingProfileHeight] = ClampSetting(source, SettingProfileHeight, DefaultProfileHeight,
                    MinRoomHeight, MaxRoomHeight).ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
        }

        public ProceduralLandBuildResult BuildInitialLand(ProceduralLandLaunchRequest request)
        {
            string landId = request != null && HandlesLand(request.LandId) ? request.LandId : LandId;
            ProceduralLandDescriptor descriptor = GetDescriptor(landId);
            if (descriptor != null) landId = descriptor.LandId;

            // Layer the request's frozen settings over the live ones BEFORE anything reads a setting:
            // the grid, the canvas, the growth rule and the arrival rule are all derived from them.
            _effective = BuildEffectiveSettings(request);

            _currentSeed = ResolveSeed(request, landId);
            _currentBiome = ResolveBiome(request, landId);
            _currentLandDifficulty = request != null && request.LandDifficulty > 0f ? request.LandDifficulty : 0.0;
            _currentPlanner = new RRMapPlan(_currentSeed);
            _currentSerial = 0;
            _currentRoomWidth = RRSynth.GRID_W;
            _currentRoomHeight = RRSynth.GRID_H;
            _currentAxis = RROrientation.ForBiome(_currentBiome);

            Vector3Int minBounds = descriptor.InitialBoundsMin;
            Vector3Int maxBounds = descriptor.InitialBoundsMax;

            // The endless dungeon's starting grid comes from the mod settings (Mods tab);
            // the showroom stays a fixed exhibit.
            if (string.Equals(landId, BlockLandId, StringComparison.OrdinalIgnoreCase))
            {
                // One room, sized like a building. The block land exists precisely so the compound
                // planner gets a canvas it can tile into suites, so the canvas is not rolled from the
                // random range — it is a fixed setting, default 200x100.
                _currentRoomWidth = ClampSetting(_effective, SettingBlockWidth, DefaultBlockWidth,
                    MinRoomWidth, MaxRoomWidth);
                _currentRoomHeight = ClampSetting(_effective, SettingBlockHeight, DefaultBlockHeight,
                    MinRoomHeight, MaxRoomHeight);

                // 48x25 would make the "block" indistinguishable from one authored room, and the
                // compound path is not used below 2.4x the authored area, so the promise of the land
                // ("more rooms than a regular random room") would silently break. Say so once.
                if (!RRCompoundPlan.IsUseful(_currentRoomWidth, _currentRoomHeight))
                {
                    Debug.LogWarning(
                        $"[RandomRooms] Block canvas {_currentRoomWidth}x{_currentRoomHeight} is too " +
                        $"small for a suite plan (needs >= 72x40); rooms will be ordinary " +
                        $"{RRSynth.GRID_W}x{RRSynth.GRID_H}-style partitions.");
                }

                LogHeavyCanvas(1, _currentRoomWidth, _currentRoomHeight);
            }
            else if (string.Equals(landId, ProfileLandId, StringComparison.OrdinalIgnoreCase))
            {
                // One room, one canvas, chosen for measurement rather than play. Defaults to the
                // canvas that is actually slow (200x100: ~1.5 s to generate, ~100 units and ~560
                // objects in one room), so "is it still slow?" has a stable answer.
                _currentRoomWidth = ClampSetting(_effective, SettingProfileWidth, DefaultProfileWidth,
                    MinRoomWidth, MaxRoomWidth);
                _currentRoomHeight = ClampSetting(_effective, SettingProfileHeight, DefaultProfileHeight,
                    MinRoomHeight, MaxRoomHeight);

                LogHeavyCanvas(1, _currentRoomWidth, _currentRoomHeight);
            }
            else if (string.Equals(landId, LandId, StringComparison.OrdinalIgnoreCase))
            {
                int width = Mathf.Clamp(
                    _effective != null ? _effective.GetInt(SettingLandWidth, DefaultLandWidth) : DefaultLandWidth,
                    MinLandDimension, MaxLandDimension);
                int height = Mathf.Clamp(
                    _effective != null ? _effective.GetInt(SettingLandHeight, DefaultLandHeight) : DefaultLandHeight,
                    MinLandDimension, MaxLandDimension);
                maxBounds = new Vector3Int(minBounds.x + width, minBounds.y + height, 1);

                ResolveRoomSize(out _currentRoomWidth, out _currentRoomHeight);
                LogHeavyCanvas(width * height, _currentRoomWidth, _currentRoomHeight);
            }

            var result = new ProceduralLandBuildResult
            {
                Success = true,
                LandId = landId,
                BoundsMin = minBounds,
                BoundsMax = maxBounds,
                // The arrival cell is a property of the land's orientation, not the origin: depth 0 is
                // the top row for a Down land and the bottom row for an Up one.
                StartRoomPosition = LandPosition(0, 0, minBounds, maxBounds)
            };

            try
            {
                BuildRooms(result, minBounds, maxBounds, landId);
            }
            catch (InvalidOperationException ex)
            {
                // Last resort: this seed's geometry cannot be partitioned at the chosen canvas even
                // after per-room seed retries. Rebuild the WHOLE land at the authored floor rather
                // than shrinking one room — every room must share one canvas or the host's door
                // slots carve at mismatched world rows.
                Debug.LogWarning(
                    $"[RandomRooms] Canvas {_currentRoomWidth}x{_currentRoomHeight} refused for land " +
                    $"'{landId}' ({ex.Message}); rebuilding at {RRSynth.GRID_W}x{RRSynth.GRID_H}.");
                _currentRoomWidth = RRSynth.GRID_W;
                _currentRoomHeight = RRSynth.GRID_H;
                _currentSerial = 0;
                result.Rooms.Clear();
                BuildRooms(result, minBounds, maxBounds, landId);
            }

            // One line that answers "why is the land black?" without a debugger: a land with zero
            // blueprints builds zero rooms, which renders as an empty black world.
            Debug.Log($"[RandomRooms] Built '{landId}': {result.Rooms.Count} rooms at " +
                      $"{_currentRoomWidth}x{_currentRoomHeight} tiles (seed {_currentSeed}, biome {_currentBiome}).");

            return result;
        }

        /// <summary>
        /// Warn before a build that will visibly stall. The fitted curve below is the pre-compound
        /// cost; the suite planner measures ~1.0 s for a whole 200x100 canvas, which is well under
        /// this threshold, so the warning still means "seconds per room", not "seconds per land".
        /// </summary>
        private static void LogHeavyCanvas(int roomCount, int roomWidth, int roomHeight)
        {
            int roomTiles = roomWidth * roomHeight;
            if (roomTiles < HeavyCanvasTiles) return;

            // Measured curve, fitted: cost is ~area^1.46 (36 ms at 80x48, 5.7 s at 500x250).
            double perRoomMs = 36.0 * Math.Pow(roomTiles / (80.0 * 48.0), 1.46);
            long totalTiles = (long)roomTiles * roomCount;
            Debug.LogWarning(
                $"[RandomRooms] Heavy canvas {roomWidth}x{roomHeight} " +
                $"({roomTiles:N0} tiles/room): {roomCount} rooms at ~{perRoomMs / 1000.0:0.0} s each, " +
                $"so roughly {perRoomMs * roomCount / 1000.0:0} s of generation. TileData is a " +
                $"class, so {totalTiles:N0} tiles is ~{totalTiles * 80 / (1024.0 * 1024.0):0} MB " +
                "of live objects — keep the land small (2x2-3x3) at this size. This is a " +
                "deliberate stress setting; lower Room width/height for normal play.");
        }

        /// <summary>
        /// Fill the land's grid, walking <b>depth</b> space and placing each cell on a land row.
        ///
        /// <para>Depth 0 is the arrival cell and depth grows away from it, so the archetypes that are
        /// tied to the shape of the land — <c>beg0</c> at the start, <c>end</c> at the far end — are
        /// picked by depth and then mapped, rather than being pinned to the <c>(0,0)</c> and
        /// <c>(max-1,max-1)</c> corners. On a Down land the mapping is the identity, so this is the
        /// same grid as before; on an Up land it is the vertical mirror the authored Mane land
        /// describes: begin at the bottom, exit at the top.</para>
        /// </summary>
        private void BuildRooms(
            ProceduralLandBuildResult result,
            Vector3Int minBounds,
            Vector3Int maxBounds,
            string landId)
        {
            bool arrivalIsSafe = ArrivalRoomIsSafe(landId, minBounds, maxBounds);
            bool isShowroom = string.Equals(landId, ShowroomLandId, StringComparison.OrdinalIgnoreCase);
            bool canGrow = string.Equals(landId, LandId, StringComparison.OrdinalIgnoreCase) &&
                           SettingBool(_effective, SettingEndlessGrowth, true);
            int width = maxBounds.x - minBounds.x;
            int height = maxBounds.y - minBounds.y;

            _startLandPos = LandPosition(0, 0, minBounds, maxBounds);
            _exitLandPos = LandPosition(width - 1, height - 1, minBounds, maxBounds);

            for (int depthX = 0; depthX < width; depthX++)
            {
                for (int depthY = 0; depthY < height; depthY++)
                {
                    Vector3Int pos = LandPosition(depthX, depthY, minBounds, maxBounds);
                    string archetype;
                    string name;

                    if (depthX == 0 && depthY == 0)
                    {
                        archetype = "beg0";
                        name = "rr_begin";
                    }
                    else if (depthX == width - 1 && depthY == height - 1)
                    {
                        archetype = "end";
                        name = isShowroom ? "rr_show_end" : "rr_exit";
                    }
                    else if (isShowroom)
                    {
                        int index = (depthY * width + depthX) % ShowroomArchetypes.Length;
                        archetype = ShowroomArchetypes[index];
                        name = $"rr_show_{archetype}_{pos.x}_{pos.y}";
                    }
                    else
                    {
                        archetype = "pass";
                        name = $"rr_room_{pos.x}_{pos.y}";
                    }

                    bool maskRight = !canGrow && depthX == width - 1;
                    bool maskDeeper = !canGrow && depthY == height - 1;
                    bool safe = arrivalIsSafe && depthX == 0 && depthY == 0;
                    SynthesizedRoom synthRoom = Synthesize(
                        name, archetype, new Vector2Int(depthX, depthY), pos,
                        peaceful: isShowroom, safe: safe,
                        maskRight: maskRight, maskDeeper: maskDeeper);
                    result.Rooms.Add(RandomRoomsBlueprintBuilder.ToBlueprint(synthRoom, pos));
                }
            }
        }

        /// <summary>
        /// Depth coordinates → the land cell they occupy. The only place the two spaces meet for a
        /// build; <see cref="RROrientation.ToLandRow"/> holds the anchor rule that keeps the mapping
        /// stable while the land grows.
        /// </summary>
        private Vector3Int LandPosition(int depthX, int depthY, Vector3Int boundsMin, Vector3Int boundsMax)
        {
            return new Vector3Int(
                boundsMin.x + depthX,
                RROrientation.ToLandRow(_currentAxis, depthY, boundsMin.y, boundsMax.y),
                0);
        }

        /// <summary>
        /// Is this land's arrival cell an arrival room that should be built peaceful? The cell is
        /// depth 0, which is the top row of a Down land and the bottom row of an Up one — see
        /// <see cref="BuildRooms"/>.
        ///
        /// <para><b>Why a one-room land is never safe.</b> The flag exists for the room you arrive in,
        /// and RandomRooms v13 honours it: <c>RRContentPlan</c> sets <c>peaceful = mood == "arrival"</c>
        /// and then skips <i>every</i> danger pass, so an arrival room holds no enemies, no turrets and
        /// no hazards. In a multi-room land that is exactly right — you walk in and the fight starts one
        /// door later. In a land that is a single cell it is not: the arrival room <i>is</i> the whole
        /// land, so the flag silently emptied the entire map. Measured on the 200x100 block: 0 enemies
        /// with the flag, 97 (62 units + 35 turrets) without it, same seed and canvas.</para>
        ///
        /// <para>The profile land is excluded for the same reason from the other direction: it exists to
        /// measure a <i>populated</i> room, so it must never be the empty one.</para>
        ///
        /// <para><b>Default OFF, because the oracle has no peaceful arrival.</b> AS3 builds the room you
        /// arrive in exactly like any other: <c>Land.newLoc</c> constructs a <c>Location</c>
        /// (<c>Land.as:945-978</c>), <c>setLocDif</c> fills its <c>kolEn</c> counts
        /// (<c>Land.as:980-1136</c>) and <c>setObjects</c> spawns them (<c>Location.as:1031-1033</c>) —
        /// there is no "entry room" branch anywhere in that path. A peaceful first room is therefore
        /// RandomRooms' own convenience, not something the game does, and on a biome-themed land it is
        /// plainly wrong: a Mane land whose first room is empty does not look like Mane. The setting is
        /// kept, and turning it on restores the RandomRooms v13 behaviour for anyone who wants a
        /// foothold.</para>
        /// </summary>
        private bool ArrivalRoomIsSafe(string landId, Vector3Int minBounds, Vector3Int maxBounds)
        {
            long roomCount = (long)(maxBounds.x - minBounds.x) * (maxBounds.y - minBounds.y);
            if (roomCount <= 1) return false;

            if (string.Equals(landId, ProfileLandId, StringComparison.OrdinalIgnoreCase)) return false;

            // Default OFF = the oracle's behaviour (no entry-room branch). See SettingPeacefulArrival.
            return SettingBool(_effective, SettingPeacefulArrival, false);
        }

        public ProceduralLandExpansionResult TryExpandLand(
            string landId,
            Vector3Int playerRoomPos,
            Vector3Int currentBoundsMin,
            Vector3Int currentBoundsMax)
        {
            // Only the endless dungeon grows; the showroom is a fixed exhibit.
            if (!string.Equals(landId, LandId, StringComparison.OrdinalIgnoreCase) || _currentPlanner == null)
            {
                return new ProceduralLandExpansionResult
                {
                    Expanded = false,
                    NewBoundsMin = currentBoundsMin,
                    NewBoundsMax = currentBoundsMax
                };
            }

            if (!SettingBool(_effective, SettingEndlessGrowth, true))
            {
                return new ProceduralLandExpansionResult
                {
                    Expanded = false,
                    NewBoundsMin = currentBoundsMin,
                    NewBoundsMax = currentBoundsMax
                };
            }

            int minX = currentBoundsMin.x;
            int minY = currentBoundsMin.y;
            int maxX = currentBoundsMax.x;
            int maxY = currentBoundsMax.y;
            int width = maxX - minX;
            int height = maxY - minY;

            bool right = playerRoomPos.x >= maxX - 2;

            // Depth always grows away from the arrival row, so "one row short of the frontier" is the
            // top of a Down land and the bottom of an Up one. Getting this wrong is not cosmetic: it
            // would grow a Mane land downward, away from the roof the authored land exits onto.
            bool deeper = _currentAxis == RRVerticalAxis.Up
                ? playerRoomPos.y <= minY + 1
                : playerRoomPos.y >= maxY - 2;

            if (!right && !deeper)
            {
                return new ProceduralLandExpansionResult
                {
                    Expanded = false,
                    NewBoundsMin = currentBoundsMin,
                    NewBoundsMax = currentBoundsMax
                };
            }

            int nw = width + (right ? 1 : 0);
            int nh = height + (deeper ? 1 : 0);

            // Only the end opposite the arrival row moves, which is what keeps
            // RROrientation.ToLandRow returning the same row for every depth that already exists.
            Vector3Int newMin = currentBoundsMin;
            Vector3Int newMax = currentBoundsMax;
            if (right) newMax.x = minX + nw;
            if (deeper)
            {
                if (_currentAxis == RRVerticalAxis.Up) newMin.y = maxY - nh;
                else newMax.y = minY + nh;
            }

            var expansion = new ProceduralLandExpansionResult
            {
                Expanded = true,
                NewBoundsMin = newMin,
                NewBoundsMax = newMax
            };

            for (int depthX = 0; depthX < nw; depthX++)
            {
                for (int depthY = 0; depthY < nh; depthY++)
                {
                    if (depthX < width && depthY < height) continue;

                    Vector3Int pos = LandPosition(depthX, depthY, newMin, newMax);
                    try
                    {
                        SynthesizedRoom synthRoom = Synthesize(
                            $"rr_growth_{pos.x}_{pos.y}", "pass", new Vector2Int(depthX, depthY), pos,
                            peaceful: false, safe: false, maskRight: false, maskDeeper: false);
                        expansion.NewRooms.Add(RandomRoomsBlueprintBuilder.ToBlueprint(synthRoom, pos));
                    }
                    catch (InvalidOperationException ex)
                    {
                        Debug.LogWarning($"[RandomRooms] Growth room at {pos} failed ({ex.Message}); skipping cell.");
                    }
                }
            }

            if (expansion.NewRooms.Count == 0)
            {
                expansion.Expanded = false;
                expansion.NewBoundsMin = currentBoundsMin;
                expansion.NewBoundsMax = currentBoundsMax;
            }

            return expansion;
        }

        /// <summary>
        /// Decide this land's room canvas. "fixed" uses the typed width/height exactly; "random"
        /// rolls each dimension independently between the floor and the typed value, from the land
        /// seed, so the same seed always produces the same canvas on both machines. Every room in
        /// the land then uses it — one canvas per land is what keeps neighbouring door slots aligned.
        /// </summary>
        private void ResolveRoomSize(out int width, out int height)
        {
            ResolveCanvasMax(_effective, out int maxWidth, out int maxHeight);

            string mode = SettingString(_effective, SettingRoomSizeMode, RoomSizeModeRandom);
            if (string.Equals(mode, RoomSizeModeFixed, StringComparison.OrdinalIgnoreCase))
            {
                width = maxWidth;
                height = maxHeight;
                return;
            }

            width = RollDimension(maxWidth, MinRoomWidth, 41);
            height = RollDimension(maxHeight, MinRoomHeight, 43);
        }

        /// <summary>
        /// The upper bound of the canvas roll, with the pre-numeric "WxH" key folded in. Shared by
        /// the build and by <see cref="SnapshotSettings"/> so the number sent is the number rolled.
        /// </summary>
        private void ResolveCanvasMax(IModSettings source, out int maxWidth, out int maxHeight)
        {
            maxWidth = ClampSetting(source, SettingRoomWidth, DefaultRoomWidth, MinRoomWidth, MaxRoomWidth);
            maxHeight = ClampSetting(source, SettingRoomHeight, DefaultRoomHeight, MinRoomHeight, MaxRoomHeight);

            // A config written before the two numeric keys existed carries one "WxH" value.
            if (source != null && !HasSetting(source, SettingRoomWidth) && !HasSetting(source, SettingRoomHeight))
            {
                ParseLegacyCanvas(source.GetString(SettingRoomSizeLegacy, null), ref maxWidth, ref maxHeight);
            }
        }

        /// <summary>Roll one canvas dimension in [floor..max] from the land seed.</summary>
        private int RollDimension(int max, int floor, int salt)
        {
            if (max <= floor) return floor;
            uint span = (uint)(max - floor + 1);
            return floor + (int)(_currentPlanner.Value(0, 0, salt) % span);
        }

        private static int ClampSetting(IModSettings settings, string key, int fallback, int min, int max)
        {
            int value = settings != null ? settings.GetInt(key, fallback) : fallback;
            if (value < min) value = min;
            if (value > max) value = max;
            return value;
        }

        private static bool SettingBool(IModSettings settings, string key, bool fallback)
        {
            return settings != null ? settings.GetBool(key, fallback) : fallback;
        }

        private static string SettingString(IModSettings settings, string key, string fallback)
        {
            return settings != null ? settings.GetString(key, fallback) : fallback;
        }

        /// <summary>True when the stored config actually carries a value for this key.</summary>
        private static bool HasSetting(IModSettings settings, string key)
        {
            string raw = settings != null ? settings.GetString(key, null) : null;
            return !string.IsNullOrEmpty(raw);
        }

        /// <summary>Read a legacy "WxH" canvas value into the two dimensions, clamped.</summary>
        private static void ParseLegacyCanvas(string raw, ref int width, ref int height)
        {
            if (string.IsNullOrEmpty(raw)) return;

            string[] parts = raw.Split(new[] { 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return;

            if (int.TryParse(parts[0], out int parsedWidth)) width = Mathf.Clamp(parsedWidth, MinRoomWidth, MaxRoomWidth);
            if (int.TryParse(parts[1], out int parsedHeight)) height = Mathf.Clamp(parsedHeight, MinRoomHeight, MaxRoomHeight);
        }

        private float DepthDifficultyOffset(int depthY)
        {
            if (depthY <= 0) return 0f;
            if (_currentBiome == "plant") return depthY * 0.5f;
            if (_currentBiome == "sewer") return depthY * 2.5f;
            return depthY;
        }

        /// <summary>
        /// Generate one room.
        /// </summary>
        /// <param name="depth">
        /// Where the room sits in the plan's depth space — the coordinate every seeded decision uses.
        /// It is <b>not</b> the room's land cell: the plan is anchored at the arrival row and always
        /// grows in +depth, which is what keeps a seed's plan identical on either axis.
        /// </param>
        /// <param name="pos">The land cell the finished blueprint is placed at.</param>
        private SynthesizedRoom Synthesize(
            string name,
            string archetype,
            Vector2Int depth,
            Vector3Int pos,
            bool peaceful,
            bool safe,
            bool maskRight,
            bool maskDeeper)
        {
            int[] ports = _currentPlanner.Ports(depth.x, depth.y);

            // Seal unlinked outer edges on fixed lands (rr_block, rr_profile, rr_showroom, or
            // random_rooms with endless growth off) so RRArchitecture.ConnectBoundary never carves
            // open doorways into the empty void.
            if (maskRight)
            {
                for (int p = 0; p < 6; p++) ports[p] = 0;
            }
            if (maskDeeper)
            {
                for (int p = 6; p < 11; p++) ports[p] = 0;
            }

            // The plan declares its vertical sockets in depth space: slots 6-10 always face deeper.
            // On an Up land "deeper" is the top wall, so the two bands swap. Without this the room
            // would carve a door in the wall that touches nothing and the climb would be walled off.
            if (_currentAxis == RRVerticalAxis.Up)
            {
                RROrientation.FlipVerticalPorts(ports);
            }

            uint baseSeed = _currentPlanner.Value(depth.x, depth.y, 99);
            int serial = _currentSerial++;
            float diffOffset = DepthDifficultyOffset(depth.y);
            var synth = new RRSynth();

            // The partition/ladder fit search refuses a small fraction of rooms at the larger
            // canvases ("Partition demand search exhausted: storeys"). A refusal is seed-specific
            // geometry, so re-rolling the room's own seed almost always fits at the SAME canvas —
            // which is what matters, because shrinking one room would break the land's door lattice.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    SynthesizedRoom synthRoom = synth.Generate(
                        serial,
                        biome: _currentBiome,
                        rtype: archetype,
                        boundary: ports,
                        depth: depth.x + depth.y,
                        peaceful: peaceful,
                        safe: safe,
                        context: new GenerationContext
                        {
                            seed = baseSeed + (uint)attempt * 7919u,
                            partition = "rules",
                            contentVersion = "13",
                            landDifficulty = _currentLandDifficulty > 0 ? _currentLandDifficulty : (double?)null
                        },
                        width: _currentRoomWidth,
                        height: _currentRoomHeight);

                    synthRoom.name = name;
                    synthRoom.archetype = archetype;
                    synthRoom.difficultyOffset = diffOffset;
                    return synthRoom;
                }
                catch (InvalidOperationException) when (attempt < RoomSeedRetries)
                {
                    // Try another seed; the loop re-throws once the budget is spent.
                }
            }
        }
    }
}
