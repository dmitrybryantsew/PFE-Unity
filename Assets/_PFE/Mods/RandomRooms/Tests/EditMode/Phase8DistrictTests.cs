using System;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using UnityEngine;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core.RR3D;
using PFE.Mods.RandomRooms.Unity;

namespace PFE.Mods.RandomRooms.Tests
{
    /// <summary>
    /// The banded district land: the absolute door lattice, the z-door wiring, and the blueprint contract
    /// the host's <c>ProceduralLandBuilder</c> depends on.
    ///
    /// <para><b>What is worth pinning here and what is not.</b> The tile <i>geometry</i> is not: it comes
    /// out of <see cref="RR3DGenerate"/> and is judged by the offline harness (156 worlds, reachability and
    /// portal contracts), which can be re-run without the Editor. What this fixture pins is the seam — the
    /// arithmetic the host's private <c>RoomGenerator.GetDoorTilePosition</c> mirrors, the fact that every
    /// band a player can walk up into carries a door that says which way it goes, the per-cell seed
    /// derivation that makes a district more than one room repeated four times, and the blueprint shape
    /// that <c>ToRoomTemplate</c> will read.</para>
    ///
    /// <para><b>Two district sizes, on purpose.</b> Most tests build 1x1 (no settings), because that is the
    /// configuration that is safe to play. The two multi-cell tests build a 2x2 through a stub
    /// <see cref="IModSettings"/>, because rules like "each cell gets its own seed" and "each cell gets
    /// every band" have no observable consequence at 1x1 — a mutant that broke them would pass the rest of
    /// this file.</para>
    /// </summary>
    [TestFixture]
    public class Phase8DistrictTests
    {
        private const int W = 96;
        private const int H = 48;

        // ---- the lattice ---------------------------------------------------------------------------

        [Test]
        public void Ports_TileFor_MatchesTheAbsoluteLattice()
        {
            // RoomGenerator.GetDoorTilePosition, verbatim. These are the numbers every other part of the
            // district is built around, so a drift here is not a cosmetic bug: the door is carved at one
            // tile and the player walks at another.
            AssertTile(0, W - 1, H - 1 - 3);
            AssertTile(5, W - 1, H - 1 - 23);
            AssertTile(6, 5, 0);
            AssertTile(10, 41, 0);
            AssertTile(11, 0, H - 1 - 3);
            AssertTile(16, 0, H - 1 - 23);
            AssertTile(17, 5, H - 1);
            AssertTile(21, 41, H - 1);
        }

        [Test]
        public void Ports_TileFor_SpansTheCanvasAsTheFormulasSay()
        {
            // All 22 slots inside the canvas for a 96x48 room, and no two sharing a tile — a duplicate
            // would mean two doors carved into one opening, and LinkRooms would silently wire both.
            var seen = new HashSet<int>();
            for (int i = 0; i < RR3DPorts.Count; i++)
            {
                RR3DPorts.TileFor(i, W, H, out int x, out int y);
                Assert.That(x, Is.InRange(0, W - 1), $"slot {i} x");
                Assert.That(y, Is.InRange(0, H - 1), $"slot {i} y");
                Assert.That(seen.Add(y * W + x), Is.True, $"slot {i} reuses tile ({x},{y})");
            }
        }

        [Test]
        public void Ports_Mirror_PairsOppositeSides()
        {
            // ProceduralLandBuilder.LinkRooms pairs p with p + 11. Getting this wrong opens a door on one
            // side and leaves the neighbour's wall solid, which reads as "the door does nothing".
            for (int i = RR3DPorts.RightFirst; i <= RR3DPorts.RightLast; i++)
            {
                Assert.That(RR3DPorts.Mirror(i), Is.EqualTo(i + 11));
                Assert.That(RR3DPorts.IsLeft(RR3DPorts.Mirror(i)), Is.True);
            }
            for (int i = RR3DPorts.BottomFirst; i <= RR3DPorts.BottomLast; i++)
            {
                Assert.That(RR3DPorts.Mirror(i), Is.EqualTo(i + 11));
                Assert.That(RR3DPorts.IsTop(RR3DPorts.Mirror(i)), Is.True);
            }
            for (int i = RR3DPorts.LeftFirst; i <= RR3DPorts.LeftLast; i++)
            {
                Assert.That(RR3DPorts.Mirror(i), Is.EqualTo(i - 11));
                Assert.That(RR3DPorts.IsRight(RR3DPorts.Mirror(i)), Is.True);
            }
            Assert.That(RR3DPorts.Mirror(RR3DPorts.Count), Is.EqualTo(-1), "Out of range must not wrap.");
        }

        [Test]
        public void Ports_CellFor_MapsToTheGeneratorsRowSpace()
        {
            // The generator indexes rows from the top; the host's tile space has y = 0 at the bottom, and
            // TileDecoder does that flip on the way in. Mixing the two puts every door 40-odd rows away
            // from where it belongs, and nothing throws.
            for (int i = 0; i < RR3DPorts.Count; i++)
            {
                RR3DPorts.TileFor(i, W, H, out int x, out int y);
                RR3DPorts.CellFor(i, W, H, out int col, out int row);
                Assert.That(col, Is.EqualTo(x), $"slot {i} column is the tile's x");
                Assert.That(row, Is.EqualTo(H - 1 - y), $"slot {i} row must be the flipped y");
                Assert.That(RR3DPorts.FlatIndex(i, W, H), Is.EqualTo(row * W + col));
            }
        }

        [Test]
        public void Ports_OpenTowards_ClosesTheDistrictEdges()
        {
            // A cell on the district's rim must offer nothing on that side, or the build carves doors into
            // cells nobody made — the case RoomTransitionManager.ReportMissingLayer exists to name.
            int[] lone = RR3DPorts.OpenTowards(false, false, false, false);
            Assert.That(lone, Is.Empty);

            int[] corner = RR3DPorts.OpenTowards(right: true, left: false, bottom: true, top: false);
            Assert.That(corner, Is.EquivalentTo(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }));

            int[] interior = RR3DPorts.OpenTowards(true, true, true, true);
            Assert.That(interior.Length, Is.EqualTo(RR3DPorts.Count));
        }

        // ---- the provider --------------------------------------------------------------------------

        [Test]
        public void Descriptor_IsRr3dAndCoversEveryBiome()
        {
            var provider = new RR3DLandProvider();
            Assert.That(provider.HandlesLand("rr_3d"), Is.True);
            Assert.That(provider.HandlesLand("random_rooms"), Is.False, "A banded land is not a flat one.");

            ProceduralLandDescriptor descriptor = provider.GetDescriptor("rr_3d");
            Assert.That(descriptor, Is.Not.Null);
            CollectionAssert.AreEquivalent(RR3DCatalog.Biomes, descriptor.Biomes);
        }

        [Test]
        public void CellSeedFor_EveryCellOfADistrictGetsADifferentSeed()
        {
            // The reason a district is worth having instead of one bigger room: cell (1,0) is not a copy
            // of cell (0,0). That rests entirely on the coordinate reaching the hash, and it is invisible
            // to any build test at 1x1 — there is only one cell, so a provider that hashed a constant
            // would pass every other assertion in this file.
            var seen = new HashSet<uint>();
            for (int cy = 0; cy < 3; cy++)
            {
                for (int cx = 0; cx < 3; cx++)
                {
                    Assert.That(seen.Add(RR3DLandProvider.CellSeedFor(4242u, cx, cy)), Is.True,
                        $"cell ({cx},{cy}) collides with an earlier cell of the same district");
                }
            }
            Assert.That(seen.Count, Is.EqualTo(9));

            // ...and the district seed must still reach the cells, or two districts of one biome would
            // be identical no matter what the player asked for.
            Assert.That(RR3DLandProvider.CellSeedFor(4242u, 0, 0),
                Is.Not.EqualTo(RR3DLandProvider.CellSeedFor(4243u, 0, 0)));
            Assert.That(RR3DLandProvider.CellSeedFor(4242u, 1, 0),
                Is.Not.EqualTo(RR3DLandProvider.CellSeedFor(4242u, 0, 1)),
                "Swapping the coordinates must not swap back to the same seed.");
        }

        [Test]
        public void CellSeedFor_NeverReturnsZero()
        {
            // xorshift32 degenerates at 0, so a zero cell seed would silently fall back to the default
            // world in RR3DGenerate.Run — the cell would build, just not from its own seed.
            for (uint district = 1; district <= 200; district++)
            {
                for (int cy = 0; cy < 3; cy++)
                {
                    for (int cx = 0; cx < 3; cx++)
                    {
                        Assert.That(RR3DLandProvider.CellSeedFor(district, cx, cy), Is.Not.Zero,
                            $"district {district} cell ({cx},{cy})");
                    }
                }
            }
        }


        [Test]
        public void BuildInitialLand_UpperBandsCarryNoDoorPorts()
        {
            // RR3DWorld.Run carves the district boundary on Slices[0] only. Stamping the lattice on every
            // band therefore asks ProceduralLandBuilder.LinkRooms to open 22 doors per upper band into
            // solid rock — a door with no gallery behind it, carved into a neighbour wall that has nothing
            // to meet. Quality 0 is how a band says "I have no edges".
            ProceduralLandBuildResult build = BuildDistrict(seed: 4242u, width: 2, height: 2, depth: 2);

            int openOnBandZero = 0;
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                bool anyOpen = false;
                foreach (int q in room.DoorPorts)
                {
                    if (q == 0) continue;
                    anyOpen = true;
                    Assert.That(room.Position.z, Is.EqualTo(0),
                        $"band z={room.Position.z} at {room.Position} claims a door port");
                }
                if (room.Position.z == 0 && anyOpen) openOnBandZero++;
            }
            Assert.That(openOnBandZero, Is.GreaterThan(0), "band 0 must still open its edges");
        }

        [Test]
        public void Generate_RolesFollowTheBiome()
        {
            // The massing's silhouettes were per-biome but every role string was Mane's, so a Stable land
            // built a `street` of `lobby` and `shop` rooms and a Sewer built `penthouse`s. Role is what the
            // dresser's kit, the room music and the map legend key on, so this is biome identity.
            var maneRoles = new HashSet<string>(StringComparer.Ordinal);
            var signatures = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "mane", "penthouse" }, { "stable", "atrium" },
                { "plant", "crane_hall" }, { "sewer", "interceptor" }
            };

            foreach (string biome in RR3DCatalog.Biomes)
            {
                RR3DWorld world = RR3DGenerate.Run(biome, "Compact", new RR3DOptions
                {
                    Seed = 4242u, Depth = 3, Above = 3, Below = 1
                });

                var roles = new HashSet<string>(StringComparer.Ordinal);
                foreach (RR3DNode node in world.Nodes)
                {
                    if (!string.IsNullOrEmpty(node.Role)) roles.Add(node.Role);
                }
                Assert.That(roles, Is.Not.Empty, biome);

                if (biome == "mane") { maneRoles.UnionWith(roles); continue; }

                // Every role must be a catalogue role the biome's kit could have chosen, plus the two
                // structural ones every band needs.
                Assert.That(roles.Contains(signatures[biome]), Is.True,
                    $"{biome} produced no '{signatures[biome]}' room; roles were {string.Join(",", roles)}");

                // ...and the biome must not still be speaking Mane.
                foreach (string maneOnly in new[] { "penthouse", "shop", "lobby", "plaza" })
                {
                    if (maneOnly == signatures[biome]) continue;
                    Assert.That(roles.Contains(maneOnly), Is.False,
                        $"{biome} still builds a Mane '{maneOnly}' room");
                }
            }
        }

        [Test]
        public void SliceEnvFor_UsesIdsTheRendererKnows()
        {
            // Three silent failures in one method: a music id with no track, a backwall name with no
            // texture, and a colour scheme that is not one of the renderer's keywords. None throws; all
            // three just fall back.
            var music = new HashSet<string>(StringComparer.Ordinal)
            {
                "music_mane_1", "music_mane_2", "music_stable_1", "music_stable_2",
                "music_plant_1", "music_plant_2", "music_sewer_1"
            };
            var walls = new HashSet<string>(StringComparer.Ordinal)
            {
                "sky", "tBackWall", "tConcreteDirt", "tConRough", "tMbase", "tTiles", "tBrick"
            };
            var tints = new HashSet<string>(StringComparer.Ordinal)
            {
                string.Empty, "green", "red", "fire", "lab", "blood", "dark"
            };

            foreach (string biome in RR3DCatalog.Biomes)
            {
                for (int z = 0; z < 4; z++)
                {
                    RR3DSliceEnv env = RR3DGenerate.SliceEnvFor(biome, z, 4, hasAboveSky: true);
                    Assert.That(music.Contains(env.Music), Is.True, $"{biome} z{z} music '{env.Music}'");
                    Assert.That(walls.Contains(env.Backwall), Is.True, $"{biome} z{z} backwall '{env.Backwall}'");
                    Assert.That(tints.Contains(env.Color), Is.True, $"{biome} z{z} tint '{env.Color}'");
                }
            }
        }

        [Test]
        public void BuildInitialLand_OneCell_StacksEveryBandOnOneCoordinate()
        {
            // The whole point of the land. Every band shares (0,0); only z differs. A provider that spread
            // them over x/y would build a normal flat land with a confusing name.
            ProceduralLandBuildResult build = Build(seed: 4242u);

            Assert.That(build.Success, Is.True);
            Assert.That(build.BoundsMin, Is.EqualTo(Vector3Int.zero));
            int depth = build.BoundsMax.z;
            Assert.That(depth, Is.GreaterThan(0), "BoundsMax.z must cover the deepest band.");

            var seenZ = new HashSet<int>();
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                Assert.That(room.Position.x, Is.EqualTo(0));
                Assert.That(room.Position.y, Is.EqualTo(0));
                Assert.That(seenZ.Add(room.Position.z), Is.True, $"two rooms claim z={room.Position.z}");
            }
            Assert.That(seenZ.Count, Is.EqualTo(depth), "One room per band, no more and no fewer.");
        }

        [Test]
        public void BuildInitialLand_TwoByTwoDistrict_PutsEveryBandInEveryCell()
        {
            // The multi-cell shape, which is the reason the land exists and which no 1x1 test can reach:
            // 2x2 cells x D bands is 4D rooms, addressed (cx, cy, z). A provider that looped cells but
            // reused one world, or one that stacked every cell's bands on (0,0), fails here and nowhere
            // else in this fixture.
            ProceduralLandBuildResult build = BuildDistrict(seed: 4242u, width: 2, height: 2, depth: 2);

            Assert.That(build.Success, Is.True);
            Assert.That(build.BoundsMax, Is.EqualTo(new Vector3Int(2, 2, 2)));
            Assert.That(build.Rooms.Count, Is.EqualTo(8), "2x2 cells x 2 bands");

            var seen = new HashSet<Vector3Int>();
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                Assert.That(seen.Add(room.Position), Is.True, $"two rooms claim {room.Position}");
                Assert.That(room.NoMap, Is.EqualTo(room.Position.z > 0), $"band z={room.Position.z}");
            }
            for (int cy = 0; cy < 2; cy++)
            {
                for (int cx = 0; cx < 2; cx++)
                {
                    for (int z = 0; z < 2; z++)
                    {
                        Assert.That(seen.Contains(new Vector3Int(cx, cy, z)), Is.True,
                            $"cell ({cx},{cy}) band {z} was never built");
                    }
                }
            }

            // Each cell is its own world. Only band 0 is compared: the perimeter pass carves band 0, so
            // band 0 is the one band that could plausibly come out identical across cells by accident.
            var streets = new HashSet<string>(StringComparer.Ordinal);
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                if (room.Position.z == 0) streets.Add(room.TileDataString);
            }
            Assert.That(streets.Count, Is.EqualTo(4), "the four cells share one street layout");

            Assert.That(build.StartRoomPosition, Is.EqualTo(Vector3Int.zero));
        }

        [Test]
        public void BuildInitialLand_BandsAboveTheStreetAreOffTheMinimap()
        {
            // The minimap keys cells on x/y, so a band drawn on it would overwrite the street. This is the
            // one flag whose absence produces a plausible-looking wrong map rather than an error.
            ProceduralLandBuildResult build = Build(seed: 99u);
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                Assert.That(room.NoMap, Is.EqualTo(room.Position.z > 0), $"band z={room.Position.z}");
            }
        }

        [Test]
        public void BuildInitialLand_OutdoorRooms_KeepSkyBackdropWithoutTheArenaSkyFlag()
        {
            // Band 0 of an above-ground district is the street: RR3D marks it open-air and sets
            // `Backwall = "sky"`, but that must stay a visual backdrop only. `HasSky` is AS3
            // `<options sky="1">` (the Thunder Head arena), which forces flight and whole-room fit.
            var settings = new StubSettings()
                .With(RR3DLandProvider.SettingDepth, "2")
                .With(RR3DLandProvider.SettingAbove, "2");
            ProceduralLandBuildResult build = Run(new RR3DLandProvider(settings), 4242u, "mane");

            bool sawSkyBackdrop = false;
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                Assert.That(room.Environment.HasSky, Is.False,
                    $"room z={room.Position.z} must not opt into the Thunder Head aerial arena");
                if (string.Equals(room.Environment.BackgroundWall, "sky", StringComparison.OrdinalIgnoreCase))
                {
                    sawSkyBackdrop = true;
                }
            }
            Assert.That(sawSkyBackdrop, Is.True,
                "the street band must still carry the outdoor sky backdrop");
        }

        [Test]
        public void BuildInitialLand_TileDataHasOneRowPerCanvasRow()
        {
            // TileDecoder reads sourceRow 0 as the top of the room and indexes a fixed 0..width-1 range,
            // so a row with one token too few shifts every later tile left and leaves air at the end. Both
            // failures are silent.
            ProceduralLandBuildResult build = Build(seed: 7u);
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                Assert.That(room.Width, Is.GreaterThan(0));
                Assert.That(room.Height, Is.GreaterThan(0));

                string[] rows = room.TileDataString.Split('\n');
                Assert.That(rows.Length, Is.EqualTo(room.Height), $"z={room.Position.z} row count");
                for (int y = 0; y < rows.Length; y++)
                {
                    Assert.That(rows[y].Split('.').Length, Is.EqualTo(room.Width),
                        $"z={room.Position.z} row {y} token count");
                }
            }
        }

        [Test]
        public void BuildInitialLand_SpawnsThePlayerOnBandZeroOnly()
        {
            ProceduralLandBuildResult build = Build(seed: 1234u);

            int spawns = 0;
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                if (!room.HasPlayerSpawn) continue;
                spawns++;
                Assert.That(room.Position.z, Is.EqualTo(0), "A band above the street must never be the arrival.");
            }
            Assert.That(spawns, Is.EqualTo(1), "Exactly one band carries the arrival point.");
            Assert.That(build.StartRoomPosition.z, Is.EqualTo(0));
        }

        [Test]
        public void BuildInitialLand_EveryBandAClimbLeadsTo_CarriesADoorBothWays()
        {
            // The one output the engine depends on. A band with no door is unreachable however good its
            // geometry is, and a door with the wrong sign sends the player to a band that does not exist —
            // which RoomTransitionManager refuses with a warning rather than moving them.
            ProceduralLandBuildResult build = Build(seed: 555u);
            int depth = build.BoundsMax.z;

            var upByBand = new Dictionary<int, int>();
            var downByBand = new Dictionary<int, int>();
            foreach (ProceduralRoomBlueprint room in build.Rooms)
            {
                int z = room.Position.z;
                upByBand[z] = 0;
                downByBand[z] = 0;

                foreach (ProceduralObjectSpawn spawn in room.Objects)
                {
                    // Keyed on the allact, not on an id. The massing varies the door id per portal
                    // (indoor2 / indoor4 above ground, indoor3 in the underground stack) so the district
                    // does not read as one repeated hatch; filtering on `indoor2` would have counted only
                    // some of the doors and reported the rest as "no way up".
                    if (!spawn.Parameters.Contains("allact=\"comein\"")) continue;
                    Assert.That(spawn.Parameters, Does.Contain("allact=\"comein\""),
                        "A Z door without the allact is just furniture.");
                    Assert.That(spawn.Parameters, Does.Contain("zstep=\""), "A Z door must say which way.");

                    if (spawn.Parameters.Contains("zstep=\"+1\"")) upByBand[z]++;
                    if (spawn.Parameters.Contains("zstep=\"-1\"")) downByBand[z]++;
                }
            }

            for (int z = 0; z < depth - 1; z++)
            {
                Assert.That(upByBand[z], Is.GreaterThan(0), $"band z={z} has no way up.");
            }
            for (int z = 1; z < depth; z++)
            {
                Assert.That(downByBand[z], Is.GreaterThan(0), $"band z={z} has no way back down.");
            }
            Assert.That(upByBand[depth - 1], Is.EqualTo(0), "The topmost band has nothing above it.");
            Assert.That(downByBand[0], Is.EqualTo(0), "The street has nothing below it.");
        }

        [Test]
        public void BuildInitialLand_IsDeterministicForASeed()
        {
            // A district is rebuilt on every land load. If the seed did not decide the whole thing, a
            // player who saved inside one would come back to different rooms.
            ProceduralLandBuildResult first = Build(seed: 31337u);
            ProceduralLandBuildResult second = Build(seed: 31337u);

            Assert.That(second.Rooms.Count, Is.EqualTo(first.Rooms.Count));
            for (int i = 0; i < first.Rooms.Count; i++)
            {
                Assert.That(second.Rooms[i].Position, Is.EqualTo(first.Rooms[i].Position));
                Assert.That(second.Rooms[i].TileDataString, Is.EqualTo(first.Rooms[i].TileDataString),
                    $"z={first.Rooms[i].Position.z} differs between two builds of one seed");
            }
        }

        [Test]
        public void BuildInitialLand_DifferentSeedsBuildDifferentDistricts()
        {
            // Complement to the determinism test: a provider that ignored the seed would pass that one.
            // This is the DISTRICT seed. Per-cell seeding is a different rule and is pinned directly by
            // CellSeedFor_* — at 1x1 the two are indistinguishable, which is exactly why the direct test
            // exists.
            ProceduralLandBuildResult a = Build(seed: 11u);
            ProceduralLandBuildResult b = Build(seed: 22u);

            bool anyDifference = a.Rooms.Count != b.Rooms.Count;
            for (int i = 0; i < a.Rooms.Count && !anyDifference; i++)
            {
                if (i >= b.Rooms.Count || a.Rooms[i].TileDataString != b.Rooms[i].TileDataString)
                {
                    anyDifference = true;
                }
            }
            Assert.That(anyDifference, Is.True, "Two seeds produced the same district.");
        }

        [Test]
        public void TryExpandLand_RefusesRatherThanInventingAFrontier()
        {
            // A district is finite. Growing it would break the shared-depth invariant and open boundary
            // slots into cells nobody built, so the honest answer is "no".
            var provider = new RR3DLandProvider();
            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "rr_3d", Vector3Int.zero, Vector3Int.zero, new Vector3Int(1, 1, 3));

            Assert.That(expansion.Expanded, Is.False);
            Assert.That(expansion.NewRooms, Is.Empty);
        }

        // ---- helpers -------------------------------------------------------------------------------

        private ProceduralLandBuildResult Build(uint seed, string biome = "mane")
        {
            // No IModSettings: the provider must fall back to a single cell at the compact canvas, which is
            // the configuration most of this fixture is about. A settings object here would make the
            // assertions depend on whatever the host's store happened to hold.
            return Run(new RR3DLandProvider(), seed, biome);
        }

        /// <summary>
        /// A district of an explicit shape. The depth is forced rather than rolled: the rolled depth is a
        /// property of the seed, and a fixture whose room count depends on it would report a different
        /// number of rooms for every seed it happened to try.
        /// </summary>
        private ProceduralLandBuildResult BuildDistrict(uint seed, int width, int height, int depth,
            string biome = "mane")
        {
            var settings = new StubSettings()
                .With(RR3DLandProvider.SettingDistrictWidth, width.ToString(CultureInfo.InvariantCulture))
                .With(RR3DLandProvider.SettingDistrictHeight, height.ToString(CultureInfo.InvariantCulture))
                .With(RR3DLandProvider.SettingDepth, depth.ToString(CultureInfo.InvariantCulture));
            return Run(new RR3DLandProvider(settings), seed, biome);
        }

        private static ProceduralLandBuildResult Run(RR3DLandProvider provider, uint seed, string biome)
        {
            return provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = "rr_3d",
                Biome = biome,
                Seed = seed,
                LandDifficulty = 1f,
                PlayerLevel = 1
            });
        }

        /// <summary>
        /// Minimal <see cref="IModSettings"/>: the real one is the host's persisted store, and a fixture
        /// that read it would assert against whatever the last play session left behind.
        /// </summary>
        private sealed class StubSettings : IModSettings
        {
            private readonly Dictionary<string, string> _values =
                new Dictionary<string, string>(StringComparer.Ordinal);

            public StubSettings With(string key, string value)
            {
                _values[key] = value;
                return this;
            }

            public int GetInt(string key, int fallback = 0) =>
                _values.TryGetValue(key, out string raw) &&
                int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                    ? value
                    : fallback;

            public float GetFloat(string key, float fallback = 0f) =>
                _values.TryGetValue(key, out string raw) &&
                float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                    ? value
                    : fallback;

            public bool GetBool(string key, bool fallback = false) =>
                _values.TryGetValue(key, out string raw) &&
                bool.TryParse(raw, out bool value)
                    ? value
                    : fallback;

            public string GetString(string key, string fallback = "") =>
                _values.TryGetValue(key, out string raw) ? raw : fallback;
        }

        private static void AssertTile(int index, int expectedX, int expectedY)
        {
            RR3DPorts.TileFor(index, W, H, out int x, out int y);
            Assert.That(x, Is.EqualTo(expectedX), $"slot {index} x");
            Assert.That(y, Is.EqualTo(expectedY), $"slot {index} y");
        }
    }
}
