using System.Collections.Generic;
using NUnit.Framework;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core;
using PFE.Mods.RandomRooms.Unity;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Tests.EditMode
{
    /// <summary>
    /// Mod settings through the seam: the plugin declares a schema the host renders, and the
    /// provider honors land size / endless growth / room canvas values read live from IModSettings.
    /// </summary>
    [TestFixture]
    public class Phase5SettingsTests
    {
        private sealed class StubSettings : IModSettings
        {
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>();

            public int GetInt(string key, int fallback = 0) =>
                Values.TryGetValue(key, out string v) && int.TryParse(v, out int i) ? i : fallback;

            public float GetFloat(string key, float fallback = 0f) =>
                Values.TryGetValue(key, out string v) && float.TryParse(v, out float f) ? f : fallback;

            public bool GetBool(string key, bool fallback = false) =>
                Values.TryGetValue(key, out string v) && bool.TryParse(v, out bool b) ? b : fallback;

            public string GetString(string key, string fallback = "") =>
                Values.TryGetValue(key, out string v) ? v : fallback;
        }

        private static ProceduralLandLaunchRequest Request(string landId)
        {
            return new ProceduralLandLaunchRequest { LandId = landId, Biome = "plant", Seed = 42u };
        }

        [Test]
        public void Plugin_DeclaresSettingsSchema()
        {
            var plugin = new RandomRoomsPlugin();
            IReadOnlyList<ModSettingDescriptor> schema = plugin.GetSettingsSchema();

            Assert.That(schema, Is.Not.Null);
            // 11 RandomRooms keys, then the 7 RR3D ones appended by the second provider. The count
            // was left at 11 when the district provider landed, so it had stopped measuring anything.
            Assert.That(schema.Count, Is.EqualTo(18));
            Assert.That(schema[0].Key, Is.EqualTo(RandomRoomsLandProvider.SettingLandWidth));
            Assert.That(schema[0].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[0].MinValue, Is.EqualTo(RandomRoomsLandProvider.MinLandDimension));
            Assert.That(schema[0].MaxValue, Is.EqualTo(RandomRoomsLandProvider.MaxLandDimension));
            Assert.That(schema[1].Key, Is.EqualTo(RandomRoomsLandProvider.SettingLandHeight));
            Assert.That(schema[2].Key, Is.EqualTo(RandomRoomsLandProvider.SettingEndlessGrowth));
            Assert.That(schema[2].Type, Is.EqualTo(ModSettingType.Bool));

            Assert.That(schema[3].Key, Is.EqualTo(RandomRoomsLandProvider.SettingRoomSizeMode));
            Assert.That(schema[3].Type, Is.EqualTo(ModSettingType.Choice));
            Assert.That(schema[3].Options, Is.EqualTo(new[]
            {
                RandomRoomsLandProvider.RoomSizeModeRandom,
                RandomRoomsLandProvider.RoomSizeModeFixed
            }));

            // The canvas is typed, not chosen from a preset list: two Int rows the host renders as
            // InputFields (ModSettingType.Int -> BuildNumericSettingControl), each carrying the
            // bounds the provider clamps to.
            Assert.That(schema[4].Key, Is.EqualTo(RandomRoomsLandProvider.SettingRoomWidth));
            Assert.That(schema[4].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[4].MinValue, Is.EqualTo(RandomRoomsLandProvider.MinRoomWidth));
            Assert.That(schema[4].MaxValue, Is.EqualTo(RandomRoomsLandProvider.MaxRoomWidth));
            Assert.That(schema[4].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultRoomWidth.ToString()));

            Assert.That(schema[5].Key, Is.EqualTo(RandomRoomsLandProvider.SettingRoomHeight));
            Assert.That(schema[5].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[5].MinValue, Is.EqualTo(RandomRoomsLandProvider.MinRoomHeight));
            Assert.That(schema[5].MaxValue, Is.EqualTo(RandomRoomsLandProvider.MaxRoomHeight));
            Assert.That(schema[5].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultRoomHeight.ToString()));

            // Single-room building block canvas.
            Assert.That(schema[6].Key, Is.EqualTo(RandomRoomsLandProvider.SettingBlockWidth));
            Assert.That(schema[6].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[6].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultBlockWidth.ToString()));

            Assert.That(schema[7].Key, Is.EqualTo(RandomRoomsLandProvider.SettingBlockHeight));
            Assert.That(schema[7].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[7].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultBlockHeight.ToString()));

            // The arrival-room rule and the profile room's canvas.
            Assert.That(schema[8].Key, Is.EqualTo(RandomRoomsLandProvider.SettingPeacefulArrival));
            Assert.That(schema[8].Type, Is.EqualTo(ModSettingType.Bool));
            Assert.That(schema[8].DefaultValue, Is.EqualTo("false"),
                "The game has no entry-room branch, so a populated arrival room is the default");

            Assert.That(schema[9].Key, Is.EqualTo(RandomRoomsLandProvider.SettingProfileWidth));
            Assert.That(schema[9].Type, Is.EqualTo(ModSettingType.Int));
            Assert.That(schema[9].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultProfileWidth.ToString()));
            Assert.That(schema[9].MinValue, Is.EqualTo(RandomRoomsLandProvider.MinRoomWidth));
            Assert.That(schema[9].MaxValue, Is.EqualTo(RandomRoomsLandProvider.MaxRoomWidth));

            Assert.That(schema[10].Key, Is.EqualTo(RandomRoomsLandProvider.SettingProfileHeight));
            Assert.That(schema[10].DefaultValue, Is.EqualTo(RandomRoomsLandProvider.DefaultProfileHeight.ToString()));
        }

        // ── Arrival room + profile room ─────────────────────────────────────────────────────────
        //
        // WHY THESE EXIST. `safe` was passed for every land's (0,0) cell, and RandomRooms turns a
        // safe room into its "arrival" mood, which `RRContentPlan` builds with `peaceful = true` —
        // every danger pass skipped. In a land that is a SINGLE cell that emptied the entire land: the
        // 200x100 block shipped with 0 enemies and 97 once the flag is dropped (same seed, same
        // canvas). These tests pin both halves.
        //
        // The flag is now OFF by default as well: the game has no entry-room branch (Land.newLoc →
        // setLocDif → setObjects populates the arrival room like any other), so a peaceful first room
        // is RandomRooms' own rule and has to be opted into. See ArrivalRoom_IsPopulatedByDefault.

        /// <summary>The `kind` the content director recorded for a spawn, e.g. "enemy".</summary>
        private static string ContentKind(ProceduralObjectSpawn spawn)
        {
            const string needle = "rrContent=\"";
            string p = spawn?.Parameters;
            if (string.IsNullOrEmpty(p)) return string.Empty;
            int at = p.IndexOf(needle, System.StringComparison.Ordinal);
            if (at < 0) return string.Empty;
            int start = at + needle.Length;
            int end = p.IndexOf('"', start);
            return end < 0 ? string.Empty : p.Substring(start, end - start);
        }

        private static int DangerContent(ProceduralRoomBlueprint blueprint)
        {
            int n = 0;
            for (int i = 0; i < blueprint.Objects.Count; i++)
            {
                string kind = ContentKind(blueprint.Objects[i]);
                if (kind == "enemy" || kind == "security" || kind == "hazard" || kind == "special" ||
                    kind == "ambient" || kind == "reinforcement")
                {
                    n++;
                }
            }
            return n;
        }

        private static int UnitTypedObjects(ProceduralRoomBlueprint blueprint)
        {
            int n = 0;
            for (int i = 0; i < blueprint.Objects.Count; i++)
            {
                if (blueprint.Objects[i].Type == "unit") n++;
            }
            return n;
        }

        /// <summary>
        /// A small, fast land: 2x2 rooms at a fixed 64x32 canvas. Room contents are seed- and
        /// <i>serial</i>-derived, not land-size derived (<see cref="RRMapPlan.Ports"/> is
        /// coordinate-based and the serial order is x-major), so a 2x2 land builds byte-identical
        /// rooms to a 5x5 one — it just builds four of them instead of twenty-five.
        /// </summary>
        private static StubSettings FixedCanvas(string width = "64", string height = "32")
        {
            return new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "2",
                    [RandomRoomsLandProvider.SettingLandHeight] = "2",
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomWidth] = width,
                    [RandomRoomsLandProvider.SettingRoomHeight] = height
                }
            };
        }

        [Test]
        public void SingleRoomLand_IsNeverPeaceful()
        {
            // rr_block is ONE cell: the arrival room is the whole land, so a peaceful arrival would
            // leave nothing to fight anywhere in it.
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult result = provider.BuildInitialLand(
                new ProceduralLandLaunchRequest { LandId = RandomRoomsLandProvider.BlockLandId, Biome = "plant", Seed = 1337u });

            Assert.That(result.Rooms.Count, Is.EqualTo(1));
            ProceduralRoomBlueprint only = result.Rooms[0];
            Assert.That(DangerContent(only), Is.GreaterThan(0),
                "A single-room land must be populated: `safe` is meaningless when there is no other room");
            Assert.That(UnitTypedObjects(only), Is.GreaterThan(0),
                "…and at least some of that danger must be typed as a unit for the host to spawn it");
        }

        [Test]
        public void ProfileLand_BuildsOnePopulatedRoomAtProfileCanvas()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingProfileWidth] = "120",
                    [RandomRoomsLandProvider.SettingProfileHeight] = "60"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(
                new ProceduralLandLaunchRequest { LandId = RandomRoomsLandProvider.ProfileLandId, Biome = "plant" });

            Assert.That(result.Rooms.Count, Is.EqualTo(1), "The profile land is exactly one room");
            Assert.That(result.Rooms[0].Width, Is.EqualTo(120));
            Assert.That(result.Rooms[0].Height, Is.EqualTo(60));
            Assert.That(DangerContent(result.Rooms[0]), Is.GreaterThan(0),
                "A perf capture of an empty room measures the wrong thing");

            // Seeded from the fixed default, so two captures describe the same room.
            Assert.That(provider.CurrentSeed, Is.EqualTo(RandomRoomsLandProvider.DefaultProfileSeed));
        }

        [Test]
        public void ArrivalRoom_IsPopulatedByDefault()
        {
            // The game has no entry-room branch: Land.newLoc builds a Location, setLocDif fills its
            // kolEn counts and setObjects spawns them, for the arrival room like any other. So the
            // default must be a populated first room — a peaceful one is RandomRooms' own rule and is
            // opt-in.
            var provider = new RandomRoomsLandProvider(FixedCanvas());
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            ProceduralRoomBlueprint arrival = result.Rooms.Find(bp => bp.Position == new Vector3Int(0, 0, 0));
            Assert.That(arrival, Is.Not.Null);
            Assert.That(DangerContent(arrival), Is.GreaterThan(0),
                "By default the room you arrive in is populated, like the game does it");
        }

        [Test]
        public void PeacefulArrival_CanBeEnabled()
        {
            var settings = FixedCanvas();
            settings.Values[RandomRoomsLandProvider.SettingPeacefulArrival] = "true";

            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            ProceduralRoomBlueprint arrival = result.Rooms.Find(bp => bp.Position == new Vector3Int(0, 0, 0));
            Assert.That(arrival, Is.Not.Null);
            Assert.That(DangerContent(arrival), Is.EqualTo(0),
                "With the setting on, the arrival room is built peaceful (RRContentPlan.peaceful)");

            // Control: the same land's second room is NOT held to that rule.
            ProceduralRoomBlueprint next = result.Rooms.Find(bp => bp.Position == new Vector3Int(1, 0, 0));
            Assert.That(next, Is.Not.Null);
            Assert.That(DangerContent(next), Is.GreaterThan(0),
                "If this is 0 too, the flag over-reached and emptied the land");
        }

        [Test]
        public void NoSettings_BuildsDefault5x5Grid()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(result.BoundsMax, Is.EqualTo(new Vector3Int(5, 5, 1)));
            Assert.That(result.Rooms.Count, Is.EqualTo(25));
        }

        [Test]
        public void LandSizeSettings_ResizeGrid()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "7",
                    [RandomRoomsLandProvider.SettingLandHeight] = "3"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(result.BoundsMax, Is.EqualTo(new Vector3Int(7, 3, 1)));
            Assert.That(result.Rooms.Count, Is.EqualTo(21));

            ProceduralRoomBlueprint exit = result.Rooms.Find(bp => bp.Position == new Vector3Int(6, 2, 0));
            Assert.That(exit, Is.Not.Null, "The exit room must sit at the far corner of the resized grid");
            Assert.That(exit.Archetype, Is.EqualTo("end"));
        }

        [Test]
        public void LandSizeSettings_AreClamped()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "99",
                    [RandomRoomsLandProvider.SettingLandHeight] = "0"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(result.BoundsMax, Is.EqualTo(new Vector3Int(
                RandomRoomsLandProvider.MaxLandDimension, RandomRoomsLandProvider.MinLandDimension, 1)));
        }

        [Test]
        public void EndlessGrowth_CanBeDisabled()
        {
            var settings = new StubSettings
            {
                Values = { [RandomRoomsLandProvider.SettingEndlessGrowth] = "false" }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult build = provider.BuildInitialLand(Request("random_rooms"));

            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 4, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.False, "Growth disabled in settings must suppress expansion");
            Assert.That(expansion.NewRooms, Is.Empty);
        }

        [Test]
        public void EndlessGrowth_DefaultsToEnabled()
        {
            var provider = new RandomRoomsLandProvider(new StubSettings());
            ProceduralLandBuildResult build = provider.BuildInitialLand(Request("random_rooms"));

            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 4, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.True, "Unset setting keeps the endless dungeon growing");
        }

        [Test]
        public void Showroom_IgnoresLandSizeSettings()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "7",
                    [RandomRoomsLandProvider.SettingLandHeight] = "3"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("rr_showroom"));

            Assert.That(result.BoundsMax, Is.EqualTo(new Vector3Int(4, 3, 1)),
                "The showroom is a fixed exhibit and never resizes");
            Assert.That(result.Rooms.Count, Is.EqualTo(12));
        }

        [Test]
        public void RoomSizeFixed_EveryRoomUsesTheTypedCanvas()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "61",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "37"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(result.Rooms, Is.Not.Empty);
            Assert.That(provider.CurrentRoomWidth, Is.EqualTo(61), "A typed size must be honoured exactly");
            Assert.That(provider.CurrentRoomHeight, Is.EqualTo(37));

            foreach (ProceduralRoomBlueprint bp in result.Rooms)
            {
                Assert.That(bp.Width, Is.EqualTo(61), bp.RoomId);
                Assert.That(bp.Height, Is.EqualTo(37), bp.RoomId);

                string[] rows = bp.TileDataString.Replace("\r\n", "\n").Split('\n');
                Assert.That(rows.Length, Is.EqualTo(37), $"{bp.RoomId} row count");
                Assert.That(rows[0].Split('.').Length, Is.EqualTo(61), $"{bp.RoomId} row width");
            }
        }

        [Test]
        public void RoomSize_IsClampedToTheDoorLatticeFloorAndTypedCeiling()
        {
            // Width past the ceiling, height below the floor, on a 2x2 land so the build stays
            // cheap: the point is the clamps, not the geometry. (A clamped 500x250 land would take
            // minutes — the ceiling is a performance boundary, see the provider's constants.)
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingLandWidth] = "2",
                    [RandomRoomsLandProvider.SettingLandHeight] = "2",
                    [RandomRoomsLandProvider.SettingRoomWidth] = "9999",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "1"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(provider.CurrentRoomWidth, Is.EqualTo(RandomRoomsLandProvider.MaxRoomWidth),
                "Above the ceiling is clamped, not rejected");
            Assert.That(provider.CurrentRoomHeight, Is.EqualTo(RandomRoomsLandProvider.MinRoomHeight),
                "Below 25 tiles the 22 door slots cannot be carved on the room's own walls");
        }

        [Test]
        public void RoomSizeRandom_IsSeededAndBoundedByTheTypedMaximum()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeRandom,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "80",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "40"
                }
            };

            ProceduralLandBuildResult first = new RandomRoomsLandProvider(settings).BuildInitialLand(Request("random_rooms"));
            ProceduralLandBuildResult second = new RandomRoomsLandProvider(settings).BuildInitialLand(Request("random_rooms"));

            int width = first.Rooms[0].Width;
            int height = first.Rooms[0].Height;

            Assert.That(second.Rooms[0].Width, Is.EqualTo(width), "The same seed must roll the same canvas");
            Assert.That(second.Rooms[0].Height, Is.EqualTo(height), "The same seed must roll the same canvas");

            Assert.That(width, Is.InRange(RandomRoomsLandProvider.MinRoomWidth, 80),
                "A random canvas must stay inside the typed maximum and the door-lattice floor");
            Assert.That(height, Is.InRange(RandomRoomsLandProvider.MinRoomHeight, 40));

            foreach (ProceduralRoomBlueprint bp in first.Rooms)
            {
                Assert.That(bp.Width, Is.EqualTo(width), "One land, one canvas");
                Assert.That(bp.Height, Is.EqualTo(height), "One land, one canvas");
            }
        }

        [Test]
        public void RoomSizeRandom_VariesAcrossSeeds()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeRandom,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "80",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "40"
                }
            };

            var sizes = new HashSet<int>();
            for (uint seed = 1; seed <= 16; seed++)
            {
                var provider = new RandomRoomsLandProvider(settings);
                ProceduralLandBuildResult result = provider.BuildInitialLand(new ProceduralLandLaunchRequest
                {
                    LandId = "random_rooms",
                    Biome = "plant",
                    Seed = seed
                });
                sizes.Add(result.Rooms[0].Width);
            }

            Assert.That(sizes.Count, Is.GreaterThan(1), "Random mode must not always pick the same canvas");
        }

        [Test]
        public void LegacyRoomSizeKey_IsStillHonoured()
        {
            // A config written before the two numeric keys carries one "WxH" value; it must keep
            // working instead of silently snapping back to the default canvas.
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomSizeLegacy] = "72x36"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            provider.BuildInitialLand(Request("random_rooms"));

            Assert.That(provider.CurrentRoomWidth, Is.EqualTo(72));
            Assert.That(provider.CurrentRoomHeight, Is.EqualTo(36));
        }

        [Test]
        public void Showroom_KeepsTheAuthoredCanvas()
        {
            var settings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "80",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "40"
                }
            };
            var provider = new RandomRoomsLandProvider(settings);
            ProceduralLandBuildResult result = provider.BuildInitialLand(Request("rr_showroom"));

            Assert.That(provider.CurrentRoomWidth, Is.EqualTo(RRSynth.GRID_W));
            Assert.That(provider.CurrentRoomHeight, Is.EqualTo(RRSynth.GRID_H));
            foreach (ProceduralRoomBlueprint bp in result.Rooms)
            {
                Assert.That(bp.Width, Is.EqualTo(RRSynth.GRID_W), bp.RoomId);
                Assert.That(bp.Height, Is.EqualTo(RRSynth.GRID_H), bp.RoomId);
            }
        }

        // ── Frozen launch: host and client must build the same land ──────────────────────────────
        //
        // WHY THESE EXIST. A procedural land is a pure function of (seed, biome, settings), and only
        // the land id used to travel on the wire. The host rolled a seed inside BuildInitialLand when
        // the F2 request did not name one; the client's request never named one either, so each
        // machine generated a dungeon from its own clock-seeded RNG. Two players arrived in "Random
        // Rooms" and in two unrelated buildings. The fix freezes the request on the host and replays
        // it on the client; these tests pin the freeze and the replay.

        [Test]
        public void FreezeLaunchRequest_FillsSeedBiomeAndSettings()
        {
            var provider = new RandomRoomsLandProvider(FixedCanvas());
            ProceduralLandLaunchRequest frozen = provider.FreezeLaunchRequest(
                new ProceduralLandLaunchRequest { LandId = "random_rooms" });

            Assert.That(frozen.Seed, Is.Not.Null, "A frozen request must name a concrete seed");
            Assert.That(frozen.Seed.Value, Is.Not.Zero);
            Assert.That(frozen.Biome, Is.EqualTo("plant"), "The land's default biome, made concrete");
            Assert.That(frozen.Settings, Is.Not.Null);
            Assert.That(frozen.Settings[RandomRoomsLandProvider.SettingLandWidth], Is.EqualTo("2"));
            Assert.That(frozen.Settings[RandomRoomsLandProvider.SettingRoomWidth], Is.EqualTo("64"));
            Assert.That(frozen.Settings[RandomRoomsLandProvider.SettingRoomSizeMode],
                Is.EqualTo(RandomRoomsLandProvider.RoomSizeModeFixed));
        }

        [Test]
        public void FreezeLaunchRequest_IsIdempotent()
        {
            var provider = new RandomRoomsLandProvider(FixedCanvas());
            ProceduralLandLaunchRequest once = provider.FreezeLaunchRequest(
                new ProceduralLandLaunchRequest { LandId = "random_rooms", Seed = 777u });
            ProceduralLandLaunchRequest twice = provider.FreezeLaunchRequest(once);

            Assert.That(twice.Seed, Is.EqualTo(777u), "A named seed must survive a second freeze");
            Assert.That(twice.Settings[RandomRoomsLandProvider.SettingLandWidth], Is.EqualTo("2"));
        }

        [Test]
        public void FrozenRequest_OverridesTheReceiversOwnSettings()
        {
            // Host: 2x2 land, fixed 64x32. Client: 5x5 land, fixed 80x40 — a different Mods tab, which
            // used to mean a different world.
            var hostSettings = FixedCanvas();
            var clientSettings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "5",
                    [RandomRoomsLandProvider.SettingLandHeight] = "5",
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeFixed,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "80",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "40"
                }
            };

            ProceduralLandLaunchRequest frozen = new RandomRoomsLandProvider(hostSettings)
                .FreezeLaunchRequest(new ProceduralLandLaunchRequest { LandId = "random_rooms" });

            var client = new RandomRoomsLandProvider(clientSettings);
            ProceduralLandBuildResult result = client.BuildInitialLand(frozen);

            Assert.That(result.BoundsMax, Is.EqualTo(new Vector3Int(2, 2, 1)),
                "The host's grid must win over the client's land-width setting");
            Assert.That(client.CurrentRoomWidth, Is.EqualTo(64),
                "The host's canvas must win over the client's room-width setting");
            Assert.That(client.CurrentRoomHeight, Is.EqualTo(32));
        }

        [Test]
        public void SameFrozenRequest_BuildsByteIdenticalRoomsOnBothMachines()
        {
            var hostSettings = FixedCanvas();
            var clientSettings = new StubSettings
            {
                Values =
                {
                    [RandomRoomsLandProvider.SettingLandWidth] = "4",
                    [RandomRoomsLandProvider.SettingLandHeight] = "4",
                    [RandomRoomsLandProvider.SettingRoomSizeMode] = RandomRoomsLandProvider.RoomSizeModeRandom,
                    [RandomRoomsLandProvider.SettingRoomWidth] = "96",
                    [RandomRoomsLandProvider.SettingRoomHeight] = "48",
                    [RandomRoomsLandProvider.SettingPeacefulArrival] = "true"
                }
            };

            // The host flow: freeze, then build from the frozen request.
            var host = new RandomRoomsLandProvider(hostSettings);
            ProceduralLandLaunchRequest frozen = host.FreezeLaunchRequest(
                new ProceduralLandLaunchRequest { LandId = "random_rooms" });
            ProceduralLandBuildResult hostBuild = host.BuildInitialLand(frozen);

            // The client flow: the same object, decoded from the wire, built with its own settings.
            var client = new RandomRoomsLandProvider(clientSettings);
            ProceduralLandBuildResult clientBuild = client.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = frozen.LandId,
                Seed = frozen.Seed,
                Biome = frozen.Biome,
                Settings = ProceduralLaunchSettings.Decode(
                    ProceduralLaunchSettings.Encode(frozen.Settings)),
            });

            Assert.That(clientBuild.Rooms.Count, Is.EqualTo(hostBuild.Rooms.Count));
            for (int i = 0; i < hostBuild.Rooms.Count; i++)
            {
                ProceduralRoomBlueprint a = hostBuild.Rooms[i];
                ProceduralRoomBlueprint b = clientBuild.Rooms[i];

                Assert.That(b.Position, Is.EqualTo(a.Position), $"room {i} position");
                Assert.That(b.RoomId, Is.EqualTo(a.RoomId), $"room {i} id");
                Assert.That(b.Archetype, Is.EqualTo(a.Archetype), $"room {i} archetype");
                Assert.That(b.TileDataString, Is.EqualTo(a.TileDataString),
                    $"room {i} tiles differ — the two machines built different rooms from one seed");
                Assert.That(b.DoorPorts, Is.EqualTo(a.DoorPorts), $"room {i} doors");
                Assert.That(b.Objects.Count, Is.EqualTo(a.Objects.Count), $"room {i} object count");
            }
        }

        [Test]
        public void LaunchSettingsCodec_RoundTripsAndRejectsUnencodablePairs()
        {
            var source = new Dictionary<string, string>
            {
                ["land_width"] = "7",
                ["room_size_mode"] = "fixed",
                ["endless_growth"] = "False",
            };

            string encoded = ProceduralLaunchSettings.Encode(source);
            Dictionary<string, string> decoded = ProceduralLaunchSettings.Decode(encoded);

            Assert.That(decoded, Is.EquivalentTo(source));

            // A value that would break the framing is dropped, not escaped: every setting this
            // carries is a number, a bool or a choice id, so "dropped" degrades to "the receiver uses
            // its own value" instead of to a mis-parsed build.
            string lossy = ProceduralLaunchSettings.Encode(new Dictionary<string, string>
            {
                ["good"] = "1",
                ["bad"] = "a&b",
            });
            Assert.That(ProceduralLaunchSettings.Decode(lossy).ContainsKey("bad"), Is.False);
            Assert.That(ProceduralLaunchSettings.Decode(lossy)["good"], Is.EqualTo("1"));

            Assert.That(ProceduralLaunchSettings.Decode(null), Is.Empty);
            Assert.That(ProceduralLaunchSettings.Decode("&&=&"), Is.Empty);
            Assert.That(ProceduralLaunchSettings.Encode(null), Is.Empty);
        }
    }
}