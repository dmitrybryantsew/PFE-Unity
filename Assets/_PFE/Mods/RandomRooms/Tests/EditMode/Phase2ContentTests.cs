using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Mods.RandomRooms.Core;
using PFE.Systems.Map;
using UnityEditor;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Tests.EditMode
{
    [TestFixture]
    public class Phase2ContentTests
    {
        private TileFormDatabase formDb;

        [OneTimeSetUp]
        public void Setup()
        {
            formDb = AssetDatabase.LoadAssetAtPath<TileFormDatabase>("Assets/_PFE/Data/TileFormDatabase.asset");
            if (formDb != null)
            {
                formDb.Initialize();
            }
        }

        [Test]
        public void RRContentBatchTests_64Rooms_PassAllAudits()
        {
            var synth = new RRSynth();
            string[] biomes = { "plant", "stable", "sewer", "mane" };
            int roomsPerBiome = 16;
            var majorEnemyKinds = new HashSet<string>
            {
                "robot", "raider", "slaver", "merc", "alicorn", "zebra", "zombie",
                "landturret", "gutsy", "protect", "eqd", "turret", "armturret", "hturret", "wturret"
            };

            for (int bIdx = 0; bIdx < biomes.Length; bIdx++)
            {
                string biome = biomes[bIdx];

                for (int roomIdx = 0; roomIdx < roomsPerBiome; roomIdx++)
                {
                    uint roomSeed = (uint)(200000 + bIdx * 1000 + roomIdx * 41 + 1);
                    var mapPlan = new RRMapPlan(roomSeed);
                    int[] ports = mapPlan.Ports(2, 2);

                    var context = new GenerationContext
                    {
                        contentVersion = "13",
                        partition = "rules",
                        seed = roomSeed
                    };

                    SynthesizedRoom room = synth.Generate(roomIdx, biome, "", ports, 0, false, false, context);

                    // 1. Validate room structure
                    Assert.IsTrue(RRSynth.ValidateRoom(room), $"Validation failed for {biome} room {roomIdx}");

                    // 2. Decode tiles cleanly through TileDecoder.ParseRoom + TileFormDatabase
                    if (formDb != null)
                    {
                        TileData[,] tiles = TileDecoder.ParseRoom(room.rows, formDb, false, 48, 25);
                        Assert.IsNotNull(tiles);
                        Assert.AreEqual(48, tiles.GetLength(0));
                        Assert.AreEqual(25, tiles.GetLength(1));
                    }

                    // 3. Exactly 1 player spawn
                    int playerCount = 0;
                    var uniqueCodes = new HashSet<string>();
                    var majorActors = new List<SynthesizedObject>();

                    foreach (var obj in room.objects)
                    {
                        Assert.IsFalse(string.IsNullOrEmpty(obj.code), $"Object missing code: {obj.id}");
                        Assert.IsTrue(uniqueCodes.Add(obj.code), $"Duplicate object code: {obj.code}");

                        if (obj.id == "player") playerCount++;

                        if ((obj.rrContent == "enemy" && majorEnemyKinds.Contains(obj.id)) ||
                            obj.rrContent == "security" ||
                            obj.id.Contains("turret"))
                        {
                            majorActors.Add(obj);
                        }
                    }

                    Assert.AreEqual(1, playerCount, $"Expected exactly 1 player spawn in {biome} room {roomIdx}");

                    // 4. Defender spacing rule: all major enemies and turrets >= 4 tiles apart (distance squared >= 16)
                    for (int i = 0; i < majorActors.Count; i++)
                    {
                        for (int j = i + 1; j < majorActors.Count; j++)
                        {
                            var a = majorActors[i];
                            var b = majorActors[j];
                            int dx = a.x - b.x;
                            int dy = a.y - b.y;
                            int distSq = dx * dx + dy * dy;
                            Assert.GreaterOrEqual(distSq, 16,
                                $"Major defenders '{a.id}' at ({a.x},{a.y}) and '{b.id}' at ({b.x},{b.y}) violated >= 4-tile spacing in {biome} seed {roomSeed}");
                        }
                    }

                    // 5. Changing Value (0 vs 100) with same seed does NOT alter terrain, turrets, or main enemy spawns
                    var contextVal0 = new GenerationContext
                    {
                        contentVersion = "13",
                        partition = "rules",
                        seed = roomSeed,
                        valueOverride = 0
                    };
                    var contextVal100 = new GenerationContext
                    {
                        contentVersion = "13",
                        partition = "rules",
                        seed = roomSeed,
                        valueOverride = 100
                    };

                    var roomVal0 = synth.Generate(roomIdx, biome, "", ports, 0, false, false, contextVal0);
                    var roomVal100 = synth.Generate(roomIdx, biome, "", ports, 0, false, false, contextVal100);

                    // Terrain must be identical
                    Assert.AreEqual(roomVal0.tileDataString, roomVal100.tileDataString,
                        $"Terrain changed between Value=0 and Value=100 in {biome} seed {roomSeed}");

                    // Turrets and main enemy spawns must be identical
                    var defenders0 = ExtractDefenders(roomVal0);
                    var defenders100 = ExtractDefenders(roomVal100);
                    Assert.AreEqual(defenders0.Count, defenders100.Count,
                        $"Defender count differed between Value 0 and 100 in {biome} seed {roomSeed}");

                    for (int d = 0; d < defenders0.Count; d++)
                    {
                        Assert.AreEqual(defenders0[d].id, defenders100[d].id);
                        Assert.AreEqual(defenders0[d].x, defenders100[d].x);
                        Assert.AreEqual(defenders0[d].y, defenders100[d].y);
                    }
                }
            }
        }

        private List<SynthesizedObject> ExtractDefenders(SynthesizedRoom r)
        {
            var list = new List<SynthesizedObject>();
            foreach (var o in r.objects)
            {
                if (o.rrContent == "security" || (o.rrContent == "enemy" && o.code.Contains("_p")))
                {
                    list.Add(o);
                }
            }
            return list;
        }
    }

    /// <summary>
    /// The biome→enemy-family rule, pinned so a difficulty term cannot creep into it.
    ///
    /// <para><b>Why this is worth a test of its own.</b> A biome-themed land must contain that biome's
    /// enemies <i>whatever the player's level</i> — the level belongs to the buffs, not to the roster.
    /// The roster is decided here, in <see cref="RREcology"/>, from the theme and the room's depth
    /// only; the player's level reaches the host's <c>RoomDifficulty.enemyLevel</c> and never this
    /// class. That separation is invisible in a playtest until someone enters a Mane land at level 1
    /// and meets robots, so it is asserted rather than described.</para>
    ///
    /// <para>The oracle for the four ids is <c>Location.as:1430-1542</c> (<c>enl2</c>): biome 3's
    /// <c>tipEnemy</c> is <c>floor(rand*3)+3</c> (<c>Land.as:996-1049</c>), i.e. 3/4/5, plus 6 on the
    /// <c>locDifLevel &gt; 12</c> roll — slaver / merc / alicorn / zebra and nothing else.</para>
    /// </summary>
    [TestFixture]
    public class Phase2EcologyTests
    {
        private static readonly string[] ManeFamilies = { "slaver", "merc", "alicorn", "zebra" };

        [Test]
        public void ManeLargeEnemies_AreAlwaysAManeFamily_AtEveryDifficulty()
        {
            // 0..40 spans "player just started" to "deep run", and the room-depth difficulty is
            // 8 + 2*stage, so this covers stage 0..16 as well.
            for (double difficulty = 0; difficulty <= 40; difficulty += 2)
            {
                for (int seed = 0; seed < 64; seed++)
                {
                    var ecology = new RREcology("mane", difficulty, seed, new Lcg(seed).Next);

                    string family = ecology.Large();
                    Assert.That(ManeFamilies, Does.Contain(family),
                        $"difficulty {difficulty}, seed {seed}: a Mane room produced '{family}'");
                }
            }
        }

        [Test]
        public void ManeSmallEnemies_FollowTheOracleSmallGroup()
        {
            // `enl1` is the small group and it is deliberately NOT biome-flavoured: for tipEnemy 3/4
            // (Location.as:1543-1609) the oracle returns molerat / tarakan / rat, and for tipEnemy 5
            // it returns scorp / slime / ant. A tarakan in a Mane room is the oracle's own answer, not
            // a leak from another biome — see Location.as:1543-1609 and the authored rooms_mane, 33 of
            // whose 59 rooms carry an `enl1` marker.
            var allowed = new HashSet<string> { "molerat", "tarakan", "rat", "scorp", "slime", "ant" };

            for (double difficulty = 0; difficulty <= 40; difficulty += 4)
            {
                for (int seed = 0; seed < 32; seed++)
                {
                    var ecology = new RREcology("mane", difficulty, seed, new Lcg(seed).Next);

                    string small = ecology.Small();
                    Assert.That(allowed, Does.Contain(small),
                        $"difficulty {difficulty}, seed {seed}: a Mane room produced small enemy '{small}'");
                }
            }
        }

        /// <summary>
        /// The control for <see cref="ManeLargeEnemies_AreAlwaysAManeFamily_AtEveryDifficulty"/>: the
        /// same assertion applied to a non-Mane theme must FAIL, which is what makes the test above
        /// sensitive to the theme rather than vacuous. Plant's <c>tipEnemy</c> is 0/1/2
        /// (<c>Land.as:996-1049</c>), i.e. zombie / raider / robot — never a Mane family.
        /// </summary>
        [Test]
        public void Control_ANonManeTheme_ProducesFamiliesOutsideTheManeSet()
        {
            var seen = new HashSet<string>();

            for (int seed = 0; seed < 64; seed++)
            {
                var ecology = new RREcology("plant", 10, seed, new Lcg(seed).Next);
                seen.Add(ecology.Large());
            }

            Assert.That(seen, Is.Not.SubsetOf(ManeFamilies),
                "If a plant room only ever produced Mane families, the Mane assertion proves nothing");
        }

        /// <summary>
        /// A cheap, repeatable 0..1 stream. The fixture needs determinism, not a distribution — and a
        /// captured local cannot be passed by <c>ref</c>, which is why the state lives on an object.
        /// </summary>
        private sealed class Lcg
        {
            private int _state;

            public Lcg(int seed)
            {
                _state = seed == 0 ? 1 : seed;
            }

            public double Next()
            {
                _state = unchecked(_state * 1103515245 + 12345);
                return ((_state >> 16) & 0x7fff) / 32768.0;
            }
        }
    }
}
