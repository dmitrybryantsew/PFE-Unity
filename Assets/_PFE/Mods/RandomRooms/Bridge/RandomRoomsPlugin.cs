using System.Collections.Generic;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core.RR3D;

[assembly: PfeModPlugin(typeof(PFE.Mods.RandomRooms.Unity.RandomRoomsPlugin))]

namespace PFE.Mods.RandomRooms.Unity
{
    /// <summary>
    /// RandomRooms mod entry point, discovered by the host's ModLoader through the assembly-level
    /// <see cref="PfeModPluginAttribute"/>. Registers the procedural land provider and the 'rr'
    /// console commands; the host auto-registers the lands declared by the provider's descriptors.
    /// Also exposes the mod's settings schema (land grid size, endless growth, room canvas) which the
    /// host renders in the Main Menu Mods tab.
    /// </summary>
    public sealed class RandomRoomsPlugin : IModPlugin, IModSettingsProvider
    {
        public ModManifest Manifest { get; } = new ModManifest
        {
            modId = "pfe.mods.randomrooms",
            displayName = "RandomRooms",
            version = "13.3.0",
            author = "RandomRooms Contributors / PFE Port",
            description = "Pure C# procedural dungeon generator ported from RandomRooms v13.2",
            loadOrder = 100
        };

        public IReadOnlyList<ModSettingDescriptor> GetSettingsSchema()
        {
            return new[]
            {
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingLandWidth,
                    DisplayName = "Land width (rooms)",
                    Description = "Rooms across the starting map of the 'random_rooms' land.",
                    Type = ModSettingType.Int,
                    DefaultValue = "5",
                    MinValue = RandomRoomsLandProvider.MinLandDimension,
                    MaxValue = RandomRoomsLandProvider.MaxLandDimension
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingLandHeight,
                    DisplayName = "Land height (rooms)",
                    Description = "Rooms down the starting map of the 'random_rooms' land.",
                    Type = ModSettingType.Int,
                    DefaultValue = "5",
                    MinValue = RandomRoomsLandProvider.MinLandDimension,
                    MaxValue = RandomRoomsLandProvider.MaxLandDimension
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingEndlessGrowth,
                    DisplayName = "Endless growth",
                    Description = "The map grows new rooms when you approach its edge.",
                    Type = ModSettingType.Bool,
                    DefaultValue = "true"
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingRoomSizeMode,
                    DisplayName = "Room size",
                    Description = "Fixed: every land uses the selected room size. Random: each land rolls " +
                                  "a size up to the selected one, from its own seed.",
                    Type = ModSettingType.Choice,
                    DefaultValue = RandomRoomsLandProvider.RoomSizeModeRandom,
                    Options = new[] { RandomRoomsLandProvider.RoomSizeModeRandom, RandomRoomsLandProvider.RoomSizeModeFixed }
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingRoomWidth,
                    DisplayName = "Room width (tiles)",
                    Description = $"Type the room width in tiles. {RandomRoomsLandProvider.MinRoomWidth}-" +
                                  $"{RandomRoomsLandProvider.MaxRoomWidth}; random mode rolls each land " +
                                  $"between {RandomRoomsLandProvider.MinRoomWidth} and this value. " +
                                  $"{RandomRoomsLandProvider.MinRoomWidth} is the authored AS3 grid and the " +
                                  "floor — the 22 door slots use a fixed tile lattice, so a room cannot " +
                                  "be narrower. Cost grows fast: 80 tiles wide is ~36 ms per room, 500 " +
                                  "is ~5.7 s.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultRoomWidth.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomWidth,
                    MaxValue = RandomRoomsLandProvider.MaxRoomWidth
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingRoomHeight,
                    DisplayName = "Room height (tiles)",
                    Description = $"Type the room height in tiles. {RandomRoomsLandProvider.MinRoomHeight}-" +
                                  $"{RandomRoomsLandProvider.MaxRoomHeight}. Measured per room at 5x5: " +
                                  "80x48 = 36 ms, 160x80 = 151 ms, 320x160 = 1.1 s, 500x250 = 5.7 s. " +
                                  "Above ~240x120 the land build logs its expected duration and will " +
                                  "visibly stall — that is the generator working, not a hang.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultRoomHeight.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomHeight,
                    MaxValue = RandomRoomsLandProvider.MaxRoomHeight
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingBlockWidth,
                    DisplayName = "Block width (tiles)",
                    Description = "Width of the single room the 'rr_block' land builds. Unlike Room " +
                                  "width this is not rolled: the block is one continuous building, so " +
                                  "its canvas is fixed per seed. 200 is the measured default (~1.0 s, " +
                                  "~145 rooms of 100 tiles). Below 72x40 the canvas is too small to " +
                                  "tile into suites and rooms become ordinary partitions.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultBlockWidth.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomWidth,
                    MaxValue = RandomRoomsLandProvider.MaxRoomWidth
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingBlockHeight,
                    DisplayName = "Block height (tiles)",
                    Description = "Height of the single room the 'rr_block' land builds. 100 with a " +
                                  "200 width gives a 4x4 suite lattice: ~145 rooms, median 100 tiles, " +
                                  "the same room size the authored 48x25 mod builds.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultBlockHeight.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomHeight,
                    MaxValue = RandomRoomsLandProvider.MaxRoomHeight
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingPeacefulArrival,
                    DisplayName = "Peaceful arrival room",
                    Description = "Off (the game's own rule): the room you arrive in is populated like " +
                                  "any other — AS3's Land.newLoc/setLocDif path has no entry-room " +
                                  "branch, so an arrival room holds whatever its difficulty says. On " +
                                  "(RandomRooms v13's rule): the arrival room holds no enemies, no " +
                                  "turrets and no hazards — the fight starts one door later. A land " +
                                  "that is a single room is never peaceful either way, because then " +
                                  "the arrival room would be the whole map.",
                    Type = ModSettingType.Bool,
                    DefaultValue = "false"
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingProfileWidth,
                    DisplayName = "Profile room width (tiles)",
                    Description = "Canvas of the single room the 'rr_profile' land builds for perf " +
                                  "measurement (default 200x100, the canvas that was reported laggy). " +
                                  "The room is always populated and always seeded (1337 unless a seed " +
                                  "is typed in the F2 Land tab), so two captures are comparable.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultProfileWidth.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomWidth,
                    MaxValue = RandomRoomsLandProvider.MaxRoomWidth
                },
                new ModSettingDescriptor
                {
                    Key = RandomRoomsLandProvider.SettingProfileHeight,
                    DisplayName = "Profile room height (tiles)",
                    Description = "Height of the 'rr_profile' measurement room. 200x100 is the default " +
                                  "and the measured stress case: ~1.5 s to generate, ~100 units and " +
                                  "~560 objects in one room.",
                    Type = ModSettingType.Int,
                    DefaultValue = RandomRoomsLandProvider.DefaultProfileHeight.ToString(),
                    MinValue = RandomRoomsLandProvider.MinRoomHeight,
                    MaxValue = RandomRoomsLandProvider.MaxRoomHeight
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingCanvas,
                    DisplayName = "District canvas",
                    Description = "Tile canvas of each cell in the banded district ('rr_3d'). Every cell " +
                                  "of one district must share a canvas, because the host's 22 door slots " +
                                  "sit at absolute tile positions and two neighbours only line up when " +
                                  "their walls coincide. Compact 96x48 is the measured baseline; " +
                                  "Building 144x72 and Mega 180x84 cost roughly quadratically more.",
                    Type = ModSettingType.Choice,
                    DefaultValue = RR3DCatalog.DefaultSize,
                    Options = new[] { "Compact", "Building", "Mega" }
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingDistrictWidth,
                    DisplayName = "District width (cells)",
                    Description = "How many cells wide the banded district is. Keep this at 1 for now: " +
                                  "the perimeter pass carves each boundary slot's approach but does not " +
                                  "yet build the vertical spine that makes every gallery reachable, so a " +
                                  "multi-cell district can leave a cell the player cannot leave.",
                    Type = ModSettingType.Int,
                    DefaultValue = RR3DLandProvider.DefaultDistrictWidth.ToString(),
                    MinValue = 1,
                    MaxValue = RR3DLandProvider.MaxDistrictSide
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingDistrictHeight,
                    DisplayName = "District height (cells)",
                    Description = "How many cells tall the banded district is. See District width — the " +
                                  "same caveat applies.",
                    Type = ModSettingType.Int,
                    DefaultValue = RR3DLandProvider.DefaultDistrictHeight.ToString(),
                    MinValue = 1,
                    MaxValue = RR3DLandProvider.MaxDistrictSide
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingDepth,
                    DisplayName = "District bands (0 = rolled)",
                    Description = "How many z bands each cell stacks on one (x, y). 0 lets the seed decide " +
                                  "(2, 3 or 4). One depth is drawn per district and shared by every cell: " +
                                  "bands are addressed by z, so two cells with different depths would " +
                                  "leave z=3 absent in one of them and a zstep door there would be refused.",
                    Type = ModSettingType.Int,
                    DefaultValue = "0",
                    MinValue = 0,
                    MaxValue = 5
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingAbove,
                    DisplayName = "District floors above (-1 = rolled)",
                    Description = "Floors above the ground datum in each cell. -1 lets the vertical " +
                                  "resolver roll one per seed. 0 is a real instruction, not 'unset': it " +
                                  "builds the underground stack (no street, no roof, no fire escape).",
                    Type = ModSettingType.Int,
                    DefaultValue = "-1",
                    MinValue = -1,
                    MaxValue = 8
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingBelow,
                    DisplayName = "District basements (-1 = rolled)",
                    Description = "Basements below the ground datum in each cell. -1 lets the vertical " +
                                  "resolver roll one per seed.",
                    Type = ModSettingType.Int,
                    DefaultValue = "-1",
                    MinValue = -1,
                    MaxValue = 4
                },
                new ModSettingDescriptor
                {
                    Key = RR3DLandProvider.SettingArchetype,
                    DisplayName = "District archetype",
                    Description = "Force one of the biome's archetypes instead of letting the seed pick " +
                                  "one. An id that does not belong to the biome is ignored, so a stale " +
                                  "value costs a flavour rather than a build.",
                    Type = ModSettingType.String,
                    DefaultValue = "auto"
                }
            };
        }

        public void Register(IModHostContext host)
        {
            if (host == null) return;

            var provider = new RandomRoomsLandProvider(host.Settings);
            host.RegisterProceduralLandProvider(provider);
            host.RegisterConsoleCommands("rr", new RandomRoomsConsole(provider));

            // A second provider, not a fifth LandId on the first: the banded land changes the cell model,
            // the growth rules and the canvas contract at once, so sharing one class would put two
            // incompatible models behind one `if`. The registry dispatches on HandlesLand.
            host.RegisterProceduralLandProvider(new RR3DLandProvider(host.Settings));
        }
    }
}