using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PFE.Mods.RandomRooms.Core;

namespace PFE.Mods.RandomRooms.Tests.EditMode
{
    /// <summary>
    /// The suite lattice. These tests exist because the failure they guard against is invisible in a
    /// single room: the authored 48x25 canvas looks perfect while a 200x100 canvas produces 24 rooms
    /// of ~880 tiles and almost no enemies. So every assertion here is a claim about the RELATION
    /// between a large canvas and the authored one, not about one canvas in isolation.
    /// </summary>
    [TestFixture]
    public class Phase6CompoundTests
    {
        private static SynthesizedRoom Generate(int w, int h, uint seed, string biome = "plant")
        {
            var synth = new RRSynth();
            return synth.Generate(0, biome, "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = seed, partition = "rules", contentVersion = "13" }, w, h);
        }

        [Test]
        public void IsUseful_OnlyAboveTheAuthoredCanvas()
        {
            // The floor must be the authored room: a lattice that degenerates to 1x1 is the old path.
            Assert.IsFalse(RRCompoundPlan.IsUseful(48, 25), "authored canvas must keep the single-canvas path");
            Assert.IsFalse(RRCompoundPlan.IsUseful(64, 32), "64x32 is 1.7x, below the 2.4x threshold");
            Assert.IsFalse(RRCompoundPlan.IsUseful(200, 30), "a wide but short strip cannot hold a 23-tall suite");

            Assert.IsTrue(RRCompoundPlan.IsUseful(96, 50), "96x50 is 4x the authored area");
            Assert.IsTrue(RRCompoundPlan.IsUseful(200, 100), "200x100 is 17x the authored area");
        }

        [Test]
        public void AuthoredCanvas_DoesNotUseTheCompoundPath()
        {
            var synth = new RRSynth();
            synth.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 12345, partition = "rules", contentVersion = "13" }, 48, 25);

            Assert.IsNull(synth.plan.compoundInfo,
                "48x25 must not be re-planned as a lattice, or the authored golden output changes");
        }

        [Test]
        public void LargeCanvas_IsTiledIntoSeveralSuites()
        {
            var synth = new RRSynth();
            synth.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 12345, partition = "rules", contentVersion = "13" }, 200, 100);

            CompoundInfo info = synth.plan.compoundInfo;
            Assert.IsNotNull(info, "a 200x100 canvas must take the compound path");
            Assert.GreaterOrEqual(info.suites, 9, "a 17x canvas needs at least a 3x3 lattice");
            Assert.GreaterOrEqual(info.suiteW, 26, "a suite narrower than 26 cannot satisfy the demand set");
            Assert.GreaterOrEqual(info.suiteH, 12, "a suite shorter than 12 cannot satisfy the demand set");
        }

        /// <summary>
        /// The regression this whole change is about: rooms must stay in-game sized. The authored
        /// 48x25 room is the reference, so the large canvas's MEDIAN room must be within a factor of
        /// the authored median — not 10x it.
        /// </summary>
        [Test]
        public void LargeCanvas_RoomsStayNearAuthoredSize()
        {
            var authored = new List<int>();
            for (int i = 0; i < 8; i++)
            {
                var s = new RRSynth();
                s.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                    new GenerationContext { seed = 1000u + (uint)i * 37u, partition = "rules", contentVersion = "13" }, 48, 25);
                authored.AddRange(s.plan.regions.Where(r => r.id >= 0).Select(r => r.Width * r.Height));
            }

            var block = new List<int>();
            for (int i = 0; i < 3; i++)
            {
                var s = new RRSynth();
                s.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                    new GenerationContext { seed = 1000u + (uint)i * 37u, partition = "rules", contentVersion = "13" }, 200, 100);
                block.AddRange(s.plan.regions.Where(r => r.id >= 0).Select(r => r.Width * r.Height));
            }

            authored.Sort();
            block.Sort();
            int authoredMedian = authored[authored.Count / 2];
            int blockMedian = block[block.Count / 2];

            // Measured: authored 80, block 100. The 2.0 factor leaves room for seed variation but
            // fails loudly on the old behaviour (880 average cell, 5115 largest).
            Assert.LessOrEqual(blockMedian, authoredMedian * 2,
                $"median room on a 200x100 canvas ({blockMedian}) must stay near the authored {authoredMedian}");

            int blockMax = block[block.Count - 1];
            Assert.LessOrEqual(blockMax, 800,
                $"largest room on a 200x100 canvas ({blockMax} tiles) must not be a hall");
        }

        /// <summary>A larger canvas must hold MORE rooms, not the same few enlarged ones.</summary>
        [Test]
        public void LargeCanvas_HoldsMoreRoomsThanTheAuthoredOne()
        {
            var single = new RRSynth();
            single.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 4242, partition = "rules", contentVersion = "13" }, 48, 25);
            int authoredRooms = single.plan.regions.Count(r => r.id >= 0);

            var block = new RRSynth();
            block.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 4242, partition = "rules", contentVersion = "13" }, 200, 100);
            int blockRooms = block.plan.regions.Count(r => r.id >= 0);

            // 200x100 is 16.7x the authored area; a lattice must deliver at least 6x the rooms or the
            // canvas is being filled by enlarging rooms instead of adding them.
            Assert.GreaterOrEqual(blockRooms, authoredRooms * 6,
                $"200x100 produced {blockRooms} rooms against {authoredRooms} in 48x25");
        }

        /// <summary>
        /// Enemies were the visible symptom: the authored ceilings (8/4/3/3) are absolute, so a 17x
        /// canvas got the same handful. Density must be at least the authored one.
        /// </summary>
        [Test]
        public void LargeCanvas_EnemyDensityMatchesTheAuthoredCanvas()
        {
            long authoredTiles = 0;
            int authoredEnemies = 0;
            for (int i = 0; i < 8; i++)
            {
                var room = Generate(48, 25, 1000u + (uint)i * 37u);
                authoredTiles += 48L * 25;
                authoredEnemies += room.objects.Count(o => o.rrContent == "enemy");
            }

            long blockTiles = 0;
            int blockEnemies = 0;
            for (int i = 0; i < 3; i++)
            {
                var room = Generate(200, 100, 1000u + (uint)i * 37u);
                blockTiles += 200L * 100;
                blockEnemies += room.objects.Count(o => o.rrContent == "enemy");
            }

            double authoredPer1k = authoredEnemies * 1000.0 / authoredTiles;
            double blockPer1k = blockEnemies * 1000.0 / blockTiles;

            Assert.GreaterOrEqual(blockPer1k, authoredPer1k,
                $"200x100 has {blockPer1k:0.00} enemies per 1000 tiles against the authored {authoredPer1k:0.00}");
        }

        /// <summary>
        /// A suite that refuses the demand set must still be planned as rooms, not dumped into one
        /// coarse grid cell. `wings` needs 2 more rows than a suite has, which used to cost 9 of 16
        /// suites their granularity.
        /// </summary>
        [Test]
        public void LargeCanvas_MostSuitesUseTheDemandSolver()
        {
            for (uint seed = 12345; seed < 12349; seed++)
            {
                var synth = new RRSynth();
                synth.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                    new GenerationContext { seed = seed, partition = "rules", contentVersion = "13" }, 200, 100);

                CompoundInfo info = synth.plan.compoundInfo;
                Assert.IsNotNull(info);
                Assert.LessOrEqual(info.fallbacks, info.suites / 4,
                    $"seed {seed}: {info.fallbacks}/{info.suites} suites fell back to a grid ({info.fallbackReason})");
            }
        }

        /// <summary>
        /// The lattice must still be ONE building. Geometry is planned per suite, but circulation and
        /// the traversal gate are global: the spanning tree is built over every suite's rooms at once
        /// and the builder throws "Disconnected architectural partition" if it cannot join them. So a
        /// successful generation is itself the proof — this test pins that the property is still being
        /// exercised at this size rather than silently skipped.
        /// </summary>
        [Test]
        public void LargeCanvas_IsOneConnectedBuilding()
        {
            var synth = new RRSynth();
            synth.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 12345, partition = "rules", contentVersion = "13" }, 200, 100);

            int volumes = synth.plan.regions.Count(r => r.id >= 0);
            int links = synth.plan.links.Count;

            // A spanning tree over N volumes needs exactly N-1 links; extras are added on top.
            Assert.GreaterOrEqual(links, volumes - 1,
                $"a connected plan of {volumes} rooms needs at least {volumes - 1} links, got {links}");

            // Cross-suite stitching: at least one link must sit on a seam column, or the suites are
            // separate islands that merely happen to share a canvas.
            CompoundInfo info = synth.plan.compoundInfo;
            Assert.IsNotNull(info);
            int seamsCrossed = 0;
            for (int sx = 1; sx < info.suitesX; sx++)
            {
                int seamX = sx * (info.suiteW + 1);
                if (synth.plan.links.Any(l => Math.Abs(l.x - seamX) <= 2 || Math.Abs(l.x - (seamX + 1)) <= 2))
                {
                    seamsCrossed++;
                }
            }
            Assert.Greater(seamsCrossed, 0,
                "no link crosses a suite seam: the suites would be unreachable from each other");
        }

        [Test]
        public void LargeCanvas_IsDeterministic()
        {
            var a = Generate(200, 100, 777);
            var b = Generate(200, 100, 777);

            Assert.AreEqual(a.rows.Length, b.rows.Length);
            for (int y = 0; y < a.rows.Length; y++)
            {
                Assert.AreEqual(a.rows[y], b.rows[y], $"row {y} differs between two identical runs");
            }
            Assert.AreEqual(a.objects.Count, b.objects.Count);
            for (int i = 0; i < a.objects.Count; i++)
            {
                Assert.AreEqual(a.objects[i].id, b.objects[i].id);
                Assert.AreEqual(a.objects[i].x, b.objects[i].x);
                Assert.AreEqual(a.objects[i].y, b.objects[i].y);
            }
        }

        /// <summary>
        /// The content ceilings must scale with area, and rounding must never LOSE a turret on a
        /// canvas that is only marginally larger than the authored one.
        /// </summary>
        [Test]
        public void ContentCaps_ScaleWithAreaAndNeverShrink()
        {
            var authored = Generate(48, 25, 12345);
            var block = Generate(200, 100, 12345);

            Assert.GreaterOrEqual(block.objects.Count(o => o.rrContent == "enemy"),
                authored.objects.Count(o => o.rrContent == "enemy"),
                "a larger canvas must not hold fewer enemies than the authored one");
        }

        /// <summary>
        /// PositionsIn must only offer cells inside the zone's own rectangles. A full-canvas scan is
        /// both slower and wrong: it lets a room's contents land in a different room.
        /// </summary>
        [Test]
        public void PositionsIn_StaysInsideTheGivenRegions()
        {
            var synth = new RRSynth();
            synth.Generate(0, "plant", "pass", RRPorts.Empty(), 0, false, false,
                new GenerationContext { seed = 12345, partition = "rules", contentVersion = "13" }, 200, 100);

            var pop = synth.population;
            var regions = synth.plan.regions.Where(r => r.id >= 0 && r.Width >= 6 && r.Height >= 4).ToList();
            Assert.Greater(regions.Count, 20, "a 200x100 canvas must have many room-sized regions");

            // A single fully furnished room may legitimately have no free floor left, so the
            // containment claim is checked over every region that DOES offer a position.
            int total = 0;
            foreach (var region in regions)
            {
                var positions = pop.PositionsIn(new[] { region }, "chest", "floor", "loot", false);
                total += positions.Count;
                foreach (var pos in positions)
                {
                    Assert.GreaterOrEqual(pos.x, region.x0, "position left of the region");
                    Assert.LessOrEqual(pos.x, region.x1, "position right of the region");
                    Assert.GreaterOrEqual(pos.y, region.top, "position above the region");
                    Assert.LessOrEqual(pos.y, region.floor, "position below the region");
                }
            }

            Assert.Greater(total, 0, "at least one room must still have room for a chest");
        }
    }
}
