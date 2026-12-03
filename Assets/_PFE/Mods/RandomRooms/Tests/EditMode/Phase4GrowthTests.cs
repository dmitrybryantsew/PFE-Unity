using System.Collections.Generic;
using NUnit.Framework;
using PFE.ModAPI;
using PFE.Mods.RandomRooms.Core;
using PFE.Mods.RandomRooms.Unity;
using UnityEngine;

namespace PFE.Mods.RandomRooms.Tests.EditMode
{
    /// <summary>
    /// Dynamic growth through the new seam: TryExpandLand returns pure expansion blueprints,
    /// never touches existing rooms, and only fires near the grid boundary of the endless dungeon.
    /// </summary>
    [TestFixture]
    public class Phase4GrowthTests
    {
        private static ProceduralLandBuildResult Build5x5(RandomRoomsLandProvider provider, uint seed = 1337u)
        {
            return provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = "random_rooms",
                Biome = "plant",
                Seed = seed
            });
        }

        private static ProceduralLandBuildResult BuildMane(RandomRoomsLandProvider provider, uint seed = 1337u)
        {
            return provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = "random_rooms",
                Biome = "mane",
                Seed = seed
            });
        }

        [Test]
        public void TryExpandLand_RightEdge_AddsColumn()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = Build5x5(provider);

            // x >= width - 2 triggers growth to the right; y = 0 stays away from the bottom trigger.
            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(3, 0, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.True);
            Assert.That(expansion.NewBoundsMax, Is.EqualTo(new Vector3Int(6, 5, 1)));
            Assert.That(expansion.NewRooms.Count, Is.EqualTo(5), "One new column of 5 rooms");

            var existing = new HashSet<Vector3Int>();
            foreach (ProceduralRoomBlueprint bp in build.Rooms) existing.Add(bp.Position);
            foreach (ProceduralRoomBlueprint bp in expansion.NewRooms)
            {
                Assert.That(bp.Position.x, Is.EqualTo(5), "New rooms must be the fresh column");
                Assert.That(existing.Contains(bp.Position), Is.False, "Growth must never re-issue an existing cell");
            }
        }

        [Test]
        public void TryExpandLand_Corner_ExpandsBothAxes()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = Build5x5(provider);

            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 4, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.True);
            Assert.That(expansion.NewBoundsMax, Is.EqualTo(new Vector3Int(6, 6, 1)));
            Assert.That(expansion.NewRooms.Count, Is.EqualTo(11), "6x6 minus the original 25 rooms");
        }

        [Test]
        public void TryExpandLand_ExpandedGrid_KeepsGrowing()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = Build5x5(provider);

            ProceduralLandExpansionResult first = provider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 2, 0), build.BoundsMin, build.BoundsMax);
            Assert.That(first.Expanded, Is.True);

            // Standing near the new right edge of the 6x5 grid grows it again.
            ProceduralLandExpansionResult second = provider.TryExpandLand(
                "random_rooms", new Vector3Int(5, 2, 0), first.NewBoundsMin, first.NewBoundsMax);
            Assert.That(second.Expanded, Is.True);
            Assert.That(second.NewBoundsMax, Is.EqualTo(new Vector3Int(7, 5, 1)));
            Assert.That(second.NewRooms.Count, Is.EqualTo(5));
        }

        [Test]
        public void TryExpandLand_NotNearEdge_DoesNotExpand()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = Build5x5(provider);

            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(1, 1, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.False);
            Assert.That(expansion.NewRooms.Count, Is.EqualTo(0));
            Assert.That(expansion.NewBoundsMax, Is.EqualTo(build.BoundsMax));
        }

        [Test]
        public void TryExpandLand_Showroom_NeverExpands()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = provider.BuildInitialLand(new ProceduralLandLaunchRequest
            {
                LandId = "rr_showroom",
                Biome = "plant",
                Seed = 5555u
            });

            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "rr_showroom", new Vector3Int(3, 2, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.False, "The showroom is a fixed exhibit");
        }

        [Test]
        public void TryExpandLand_IsDeterministic_PerSeed()
        {
            var firstProvider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult firstBuild = Build5x5(firstProvider, 2024u);
            ProceduralLandExpansionResult first = firstProvider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 4, 0), firstBuild.BoundsMin, firstBuild.BoundsMax);

            var secondProvider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult secondBuild = Build5x5(secondProvider, 2024u);
            ProceduralLandExpansionResult second = secondProvider.TryExpandLand(
                "random_rooms", new Vector3Int(4, 4, 0), secondBuild.BoundsMin, secondBuild.BoundsMax);

            Assert.That(first.NewRooms.Count, Is.EqualTo(second.NewRooms.Count));
            for (int i = 0; i < first.NewRooms.Count; i++)
            {
                Assert.That(second.NewRooms[i].Position, Is.EqualTo(first.NewRooms[i].Position));
                Assert.That(second.NewRooms[i].TileDataString, Is.EqualTo(first.NewRooms[i].TileDataString));
            }
        }

        // ---- Depth axis: a Mane land is a climb, so its depth runs UP the grid ----

        /// <summary>
        /// <c>random_mane</c> is entered at <c>{0,4}</c> of a 5x5 grid and treats row 0 as the roof,
        /// where its exits are. A procedural Mane land has to agree on both ends or the player starts
        /// on the roof and walks out through the basement.
        /// </summary>
        [Test]
        public void ManeLand_ArrivesAtTheBottomRow_AndExitsAtTheTop()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = BuildMane(provider);

            Assert.That(provider.CurrentAxis, Is.EqualTo(RRVerticalAxis.Up));
            Assert.That(build.StartRoomPosition, Is.EqualTo(new Vector3Int(0, 4, 0)),
                "Mane is entered at street level: the bottom row");
            Assert.That(provider.ExitRoomPosition, Is.EqualTo(new Vector3Int(4, 0, 0)),
                "Mane's exits are on row 0: the roof");
        }

        /// <summary>
        /// Growth must extend the end the arrival row is NOT on. The bottom row is the anchor: every
        /// existing room is addressed from it, so moving it would silently re-label the whole land.
        /// </summary>
        [Test]
        public void ManeLand_GrowsUpward_AndTheArrivalRowStaysPut()
        {
            var provider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult build = BuildMane(provider);

            // One row short of the top of a 5x5 grid — the trigger mirrored from the plant case.
            ProceduralLandExpansionResult expansion = provider.TryExpandLand(
                "random_rooms", new Vector3Int(2, 1, 0), build.BoundsMin, build.BoundsMax);

            Assert.That(expansion.Expanded, Is.True);
            Assert.That(expansion.NewBoundsMin, Is.EqualTo(new Vector3Int(0, -1, 0)),
                "the new row is added above row 0");
            Assert.That(expansion.NewBoundsMax, Is.EqualTo(new Vector3Int(5, 5, 1)),
                "the arrival row must not move");
            Assert.That(expansion.NewRooms.Count, Is.EqualTo(5));

            foreach (ProceduralRoomBlueprint bp in expansion.NewRooms)
            {
                Assert.That(bp.Position.y, Is.EqualTo(-1));
                Assert.That(bp.RoomId, Is.Not.EqualTo("rr_exit"),
                    "growth never re-issues the exit room");
            }

            // The exit is one row behind the frontier, exactly as on a Down land.
            Assert.That(provider.ExitRoomPosition, Is.EqualTo(new Vector3Int(4, 0, 0)));
        }

        /// <summary>
        /// The invariant the whole axis rests on: growth changes the bounds, and the depth→row
        /// mapping must not change with them. If it did, every room already built would be addressed
        /// from a different anchor and the doors would stop lining up.
        /// </summary>
        [Test]
        public void Orientation_GrowthNeverMovesAnExistingDepth()
        {
            foreach (RRVerticalAxis axis in new[] { RRVerticalAxis.Down, RRVerticalAxis.Up })
            {
                for (int depth = 0; depth < 5; depth++)
                {
                    int before = RROrientation.ToLandRow(axis, depth, 0, 5);

                    // The one end growth moves: max grows for Down, min shrinks for Up.
                    int after = axis == RRVerticalAxis.Up
                        ? RROrientation.ToLandRow(axis, depth, -3, 5)
                        : RROrientation.ToLandRow(axis, depth, 0, 8);

                    Assert.That(after, Is.EqualTo(before),
                        $"{axis}: depth {depth} moved after growth");
                    Assert.That(RROrientation.ToDepth(axis, before, -3, 8), Is.EqualTo(depth),
                        $"{axis}: depth {depth} does not round-trip");
                }
            }
        }

        /// <summary>
        /// The plan declares slots 6-10 as "the wall facing deeper". On an Up land that is the top
        /// wall, so the two bands swap — and only they. A horizontal socket that moved would break
        /// every left/right door in the land.
        /// </summary>
        [Test]
        public void FlipVerticalPorts_SwapsTheTwoVerticalBands_AndNothingElse()
        {
            int[] ports = RRPorts.Empty();
            ports[7] = 2;   // bottom band, offset 1
            ports[19] = 3;  // top band, offset 2
            ports[2] = 3;   // right wall
            ports[13] = 2;  // left wall

            RROrientation.FlipVerticalPorts(ports);

            Assert.That(ports[17], Is.EqualTo(2), "bottom slot 7 must become top slot 17");
            Assert.That(ports[8], Is.EqualTo(3), "top slot 19 must become bottom slot 8");
            Assert.That(ports[7], Is.EqualTo(0));
            Assert.That(ports[19], Is.EqualTo(0));
            Assert.That(ports[2], Is.EqualTo(3), "horizontal sockets must not move");
            Assert.That(ports[13], Is.EqualTo(2));
        }

        /// <summary>
        /// The same seed must produce the same <i>plan</i> on either axis: the orientation is a
        /// mapping applied after the plan, not an input to it. So a Mane land's sockets are exactly
        /// the plant land's sockets with the two vertical bands swapped, cell for cell.
        /// </summary>
        [Test]
        public void Orientation_DoesNotChangeThePlan_OnlyWhereItIsPlaced()
        {
            var plantProvider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult plant = plantProvider.BuildInitialLand(
                new ProceduralLandLaunchRequest { LandId = "random_rooms", Biome = "plant", Seed = 909u });

            var maneProvider = new RandomRoomsLandProvider();
            ProceduralLandBuildResult mane = BuildMane(maneProvider, 909u);

            Assert.That(mane.Rooms.Count, Is.EqualTo(plant.Rooms.Count));

            foreach (ProceduralRoomBlueprint manRoom in mane.Rooms)
            {
                int depth = RROrientation.ToDepth(
                    RRVerticalAxis.Up, manRoom.Position.y, mane.BoundsMin.y, mane.BoundsMax.y);
                var plantPos = new Vector3Int(manRoom.Position.x, depth, 0);

                ProceduralRoomBlueprint plantRoom = plant.Rooms.Find(r => r.Position == plantPos);
                Assert.That(plantRoom, Is.Not.Null, $"no plant counterpart for depth cell {plantPos}");

                int[] expected = (int[])plantRoom.DoorPorts.Clone();
                RROrientation.FlipVerticalPorts(expected);

                Assert.That(manRoom.DoorPorts, Is.EqualTo(expected),
                    $"depth cell {plantPos}: the plan must be identical, only its walls relabelled");
            }
        }
    }
}
