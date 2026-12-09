using System;
using System.Collections.Generic;
using UnityEngine;

namespace PFE.ModAPI
{
    /// <summary>
    /// Self-describing metadata for a procedural land supplied by a mod.
    /// Allows host UI (Travel / Debug overlay) and CampaignCatalog to list and configure
    /// any procedural mod land without hardcoding mod-specific IDs or biome lists.
    /// </summary>
    [Serializable]
    public sealed class ProceduralLandDescriptor
    {
        public string LandId;
        public string DisplayName;
        public bool SupportsSeed;
        public string[] Biomes = Array.Empty<string>();
        public string DefaultBiome;
        public Vector3Int InitialBoundsMin = Vector3Int.zero;
        public Vector3Int InitialBoundsMax = new Vector3Int(1, 1, 1);
        public string Tip = "rnd";
        public int Stage = 1;
    }

    /// <summary>
    /// Parameters chosen by the player/UI before launching a procedural mod land.
    /// </summary>
    [Serializable]
    public sealed class ProceduralLandLaunchRequest
    {
        public string LandId;
        public string Biome;
        public uint? Seed;
        public float LandDifficulty;
        public int PlayerLevel;

        /// <summary>
        /// The mod settings this land's build depends on, frozen by the host at launch and replayed
        /// on every other machine.
        ///
        /// <para><b>Why this exists.</b> A procedural land is a pure function of (seed, biome,
        /// canvas, content settings). The seed and biome travel on the launch request; the settings
        /// used to live only in each machine's own <see cref="IModSettings"/>, so a client whose Mods
        /// tab differed from the host's built a different grid, a different room canvas and a
        /// different growth frontier from the same seed — two machines in one world, disagreeing
        /// about what the world is. The snapshot makes the build a property of the session, not of
        /// the local configuration.</para>
        ///
        /// <para><b>Null means "use the live settings".</b> That is the single-player and
        /// host-local case, and it is also what a request written before this field existed looks
        /// like. A non-null map is authoritative: see <see cref="OverrideModSettings"/> for how a
        /// missing key still reads through to the live value.</para>
        ///
        /// <para>Only keys that change geometry belong here — a cosmetic setting that rides the wire
        /// would make two machines disagree about whether they agree.</para>
        /// </summary>
        public Dictionary<string, string> Settings;
    }

    /// <summary>
    /// Wire form of <see cref="ProceduralLandLaunchRequest.Settings"/>: <c>key=value</c> pairs joined
    /// by <c>&amp;</c>.
    ///
    /// <para><b>Why a flat string and not typed fields on the message.</b> The core replication
    /// layer must not learn one mod's setting schema: a provider that adds a setting would otherwise
    /// need a protocol bump. The provider owns the key list; the wire only owns the envelope.</para>
    ///
    /// <para>Encoding is lossy on purpose — a key or value containing <c>&amp;</c> or <c>=</c> is
    /// dropped rather than escaped, because every setting this carries is a number, a bool or a
    /// choice id, and a dropped pair degrades to "the receiver uses its own value" instead of to a
    /// mis-parsed build. <see cref="Decode"/> never throws: a peer's garbage costs a setting, not a
    /// session.</para>
    /// </summary>
    public static class ProceduralLaunchSettings
    {
        /// <summary>
        /// Longest encoded payload the wire will carry. Ten settings of the sizes the providers
        /// declare encode to well under 200 characters; the cap exists so a hostile or buggy sender
        /// cannot grow a land-transition message without bound.
        /// </summary>
        public const int MaxEncodedLength = 512;

        private const char PairSeparator = '&';
        private const char KeyValueSeparator = '=';

        /// <summary>Encode a snapshot. Returns "" for null/empty, never null.</summary>
        public static string Encode(IReadOnlyDictionary<string, string> settings)
        {
            if (settings == null || settings.Count == 0) return string.Empty;

            var builder = new System.Text.StringBuilder();
            foreach (KeyValuePair<string, string> pair in settings)
            {
                if (string.IsNullOrEmpty(pair.Key) || pair.Value == null) continue;
                if (pair.Key.IndexOf(PairSeparator) >= 0 || pair.Key.IndexOf(KeyValueSeparator) >= 0) continue;
                if (pair.Value.IndexOf(PairSeparator) >= 0 || pair.Value.IndexOf(KeyValueSeparator) >= 0) continue;

                int extra = pair.Key.Length + 1 + pair.Value.Length + (builder.Length > 0 ? 1 : 0);
                if (builder.Length + extra > MaxEncodedLength) break;

                if (builder.Length > 0) builder.Append(PairSeparator);
                builder.Append(pair.Key).Append(KeyValueSeparator).Append(pair.Value);
            }
            return builder.ToString();
        }

        /// <summary>Decode a snapshot. Returns an empty map for null/blank/garbage input.</summary>
        public static Dictionary<string, string> Decode(string encoded)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(encoded)) return result;

            if (encoded.Length > MaxEncodedLength) encoded = encoded.Substring(0, MaxEncodedLength);

            string[] pairs = encoded.Split(PairSeparator);
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (pair.Length == 0) continue;

                int split = pair.IndexOf(KeyValueSeparator);
                if (split <= 0) continue;

                string key = pair.Substring(0, split);
                string value = pair.Substring(split + 1);
                result[key] = value;
            }
            return result;
        }
    }

    /// <summary>
    /// Pure-data spawn entry inside a procedural room blueprint (AS3 top-down row space).
    /// </summary>
    [Serializable]
    public sealed class ProceduralObjectSpawn
    {
        public string Id;
        public string Type;
        public Vector2Int As3TileCoord;
        public string Parameters;
    }

    /// <summary>
    /// Pure-data background decoration entry inside a procedural room blueprint (AS3 top-down row space).
    /// </summary>
    [Serializable]
    public sealed class ProceduralBackDecoration
    {
        public string Id;
        public Vector2Int As3TileCoord;
    }

    /// <summary>
    /// Pure-data environment settings for a procedural room blueprint.
    /// </summary>
    [Serializable]
    public sealed class ProceduralRoomEnvironment
    {
        public string MusicTrack = "music_0";
        public string ColorScheme = "";
        public string BackgroundWall = "";
        public bool HasSky;
        public int WaterType;
        public float Radiation;
        public float WaterRadiation;
        public float VisibilityMultiplier = 1f;
        public int Darkness;
        public int BorderType;
    }

    /// <summary>
    /// Pure-data room blueprint returned by an <see cref="IProceduralLandProvider"/>.
    /// The host translates blueprints into runtime RoomTemplate/RoomInstance objects so mods
    /// never depend on host map/rendering internals.
    /// </summary>
    [Serializable]
    public sealed class ProceduralRoomBlueprint
    {
        public Vector3Int Position;
        public string RoomId;
        public string Archetype = "pass";
        public int Danger;
        public float DifficultyOffset;
        public string TileDataString;
        public int[] DoorPorts = Array.Empty<int>();

        /// <summary>
        /// The room canvas in tiles. 0 means "the host default" (48x25, the authored AS3 grid), so a
        /// provider written before this field existed keeps building 48x25 rooms. Every room of one
        /// land must declare the same size: the host's door slots are anchored to the room's own
        /// walls, and two neighbours only line up when those walls coincide.
        /// </summary>
        public int Width;

        /// <summary>The room canvas height in tiles. 0 means the host default. See <see cref="Width"/>.</summary>
        public int Height;

        /// <summary>
        /// Keep this room off the land's minimap — AS3 <c>Location.noMap</c> (<c>Land.as:402</c>).
        ///
        /// <para><b>What it is for.</b> The minimap is keyed on <c>x</c>/<c>y</c> only, so two rooms that
        /// share a cell's coordinates draw over each other and the winner is whichever the dictionary
        /// yielded last. Any land that stacks rooms on one <c>(x, y)</c> — an authored cell's interior, or a
        /// banded district's upper bands — must flag the ones that are not the street view. A provider that
        /// never sets it keeps every room on the map, which is the correct answer for a flat land.</para>
        ///
        /// <para><b>It does <i>not</i> mean "already finished".</b> In <c>RoomSetup</c> the same flag also
        /// skips finalisation, because AS3 builds a cell's interior itself and never runs <c>setDoor()</c> on
        /// it. That skip cannot bite a provider: a procedural land is assembled by
        /// <c>ProceduralLandBuilder.ApplyBuildResult</c>, which bypasses <c>WorldBuilder.BuildLand</c> and so
        /// never reaches <c>RoomSetup.FinalizeAllRooms</c> at all.</para>
        /// </summary>
        public bool NoMap;

        public List<ProceduralObjectSpawn> Objects = new List<ProceduralObjectSpawn>();
        public bool HasPlayerSpawn;
        public Vector2Int As3PlayerSpawn;
        public List<ProceduralBackDecoration> BackgroundDecorations = new List<ProceduralBackDecoration>();
        public ProceduralRoomEnvironment Environment = new ProceduralRoomEnvironment();
    }

    /// <summary>
    /// Pure-data result of building an initial procedural land grid.
    /// </summary>
    public sealed class ProceduralLandBuildResult
    {
        public bool Success;
        public string LandId;
        public Vector3Int BoundsMin;
        public Vector3Int BoundsMax;
        public Vector3Int StartRoomPosition;
        public List<ProceduralRoomBlueprint> Rooms = new List<ProceduralRoomBlueprint>();
    }

    /// <summary>
    /// Pure-data result of dynamically expanding a procedural land grid near its boundaries.
    /// </summary>
    public sealed class ProceduralLandExpansionResult
    {
        public bool Expanded;
        public Vector3Int NewBoundsMin;
        public Vector3Int NewBoundsMax;
        public List<ProceduralRoomBlueprint> NewRooms = new List<ProceduralRoomBlueprint>();
    }

    /// <summary>
    /// Optional host-supplied context for mod console commands registered via
    /// <see cref="IModHostContext.RegisterConsoleCommands"/>.
    /// </summary>
    public interface IModConsoleContext
    {
        string CurrentLandId { get; }
        Vector3Int CurrentRoomPosition { get; }
        Vector3Int BoundsMin { get; }
        Vector3Int BoundsMax { get; }
        int RoomCount { get; }
        void RequestTravelToLand(string landId, bool forceRegenerate = true);

        /// <summary>Moves the player to the room at the given land coordinate, if it exists.</summary>
        bool RequestTeleportToRoom(Vector3Int roomPosition);

        /// <summary>Host-formatted diagnostics of the current room (doors, units, objects).</summary>
        string DescribeCurrentRoom();
    }

    /// <summary>
    /// Typed console command handler contract for mods.
    /// </summary>
    public interface IModConsoleCommandHandler
    {
        string Execute(string commandLine, IModConsoleContext context);
    }

    /// <summary>
    /// Pure-ModAPI capability interface for procedural land generation mods.
    /// Providers describe their supported lands/biomes/seed options and return pure room blueprints.
    /// </summary>
    public interface IProceduralLandProvider
    {
        bool HandlesLand(string landId);

        IReadOnlyList<ProceduralLandDescriptor> GetDescriptors();

        ProceduralLandDescriptor GetDescriptor(string landId);

        void SetPendingLaunchRequest(ProceduralLandLaunchRequest request);

        ProceduralLandLaunchRequest GetPendingLaunchRequest(string landId);

        /// <summary>
        /// Fill in everything <paramref name="request"/> currently leaves to chance, so the same
        /// request can be replayed on another machine and build the same land.
        ///
        /// <para><b>What "left to chance" means.</b> A null seed, an empty biome, and any build
        /// setting the mod would otherwise read from the local <see cref="IModSettings"/>. The
        /// returned request must carry a concrete seed, a concrete biome and a
        /// <see cref="ProceduralLandLaunchRequest.Settings"/> snapshot, and the provider must then
        /// build from exactly those values — the host announces this object and builds it, so a
        /// divergence between the two is a divergence between the two machines.</para>
        ///
        /// <para>Idempotent: freezing an already-frozen request returns it unchanged, which is what
        /// makes it safe to call on every transition rather than only on a UI-driven launch.</para>
        ///
        /// <para>A provider that handles no randomness may return the request as-is; the default
        /// shape of a correct implementation is still "seed, biome, settings, then build".</para>
        /// </summary>
        /// <param name="request">The request to freeze. May be null or partial.</param>
        /// <returns>The frozen request. Never null for a land this provider handles.</returns>
        ProceduralLandLaunchRequest FreezeLaunchRequest(ProceduralLandLaunchRequest request);

        ProceduralLandBuildResult BuildInitialLand(ProceduralLandLaunchRequest request);

        ProceduralLandExpansionResult TryExpandLand(
            string landId,
            Vector3Int playerRoomPos,
            Vector3Int currentBoundsMin,
            Vector3Int currentBoundsMax);
    }
}
