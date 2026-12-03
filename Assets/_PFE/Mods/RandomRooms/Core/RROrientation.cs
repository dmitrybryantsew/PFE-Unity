using System;

namespace PFE.Mods.RandomRooms.Core
{
    /// <summary>
    /// Which way a land's depth runs across land rows.
    ///
    /// <para><b>Why a land has one at all.</b> A land's grid rows are not symmetric: <c>Land.as</c>
    /// hardcodes, per <c>conf</c>, which row the player arrives on and which row holds the exits. Two
    /// families exist in the authored data and they are mirror images of each other:</para>
    ///
    /// <list type="bullet">
    /// <item><b>Down</b> — arrive on the top row, exits on the bottom. <c>rooms_plant</c> (conf 0)
    /// enters at <c>{0,0}</c> and puts its exits on <c>y == my-1</c> (<c>Land.as:511-539</c>);
    /// <c>rooms_stable</c> (conf 1) and <c>rooms_sewer</c> (conf 2) follow the same convention.</item>
    /// <item><b>Up</b> — arrive on the bottom row, exits on row 0. <c>rooms_mane</c> (conf 3) enters
    /// at <c>{0,4}</c> of a 5x5 grid, treats row 0 as the roof and places its exits there
    /// (<c>Land.as:490-506</c>); <c>rooms_encl</c> (conf 6) enters at <c>{0,7}</c> of a 3x8 grid and
    /// also exits on row 0. Both are climbs: you start at street level and work your way up.</item>
    /// </list>
    ///
    /// <para><b>Why the plan is not mirrored.</b> <see cref="RRMapPlan"/> decides its neighbour
    /// sockets in a <i>depth</i> space — depth 0 is the arrival row and depth increases away from it,
    /// because <c>ParentLeft</c> anchors at depth 0 and <c>Vslot</c> walks a per-column recurrence from
    /// depth 0 downwards. Mirroring the plan would have to re-anchor that recurrence at the far end,
    /// which is exactly the end growth moves, so every existing room's slot numbers would change as the
    /// land grew. Instead the plan keeps its own depth space untouched and this type is the one place
    /// depth is mapped onto a land row. A seed therefore produces the same plan whichever axis the
    /// land is drawn on, and growth never renumbers a slot.</para>
    /// </summary>
    public enum RRVerticalAxis
    {
        /// <summary>Depth grows with the land row: entry on the top row, land extends downward.</summary>
        Down = 0,

        /// <summary>Depth shrinks the land row: entry on the bottom row, land extends upward.</summary>
        Up = 1
    }

    /// <summary>
    /// Maps the plan's depth space onto land rows, and rewrites a room's sockets to match.
    ///
    /// <para><b>The invariant that makes growth safe.</b> Only one end of a land's row bounds is the
    /// anchor: <c>landRowMin</c> for <see cref="RRVerticalAxis.Down"/> and <c>landRowMax - 1</c> for
    /// <see cref="RRVerticalAxis.Up"/>. Growth extends the <i>other</i> end, so the anchor row — and
    /// therefore the depth-to-row mapping — is fixed for the land's whole life. That is what lets a
    /// land grow in either direction without moving a single room that already exists.</para>
    /// </summary>
    public static class RROrientation
    {
        /// <summary>
        /// The axis a biome is traversed along.
        ///
        /// <para>Keyed by biome name because a biome's traversal is part of what the biome <i>is</i>,
        /// the same way <see cref="RRScene"/> owns its palettes and backwalls. The list is short and
        /// data-driven on purpose: a new biome that is a climb is one line here, and nothing outside
        /// the mod has to know.</para>
        /// </summary>
        public static RRVerticalAxis ForBiome(string biome)
        {
            switch (biome)
            {
                // rooms_mane: entry {0,4} of 5x5, roof and exits on row 0.
                case "mane":
                // rooms_encl: entry {0,7} of 3x8, exits on row 0. Not an RR biome yet — listed here
                // because the day it becomes one, its orientation must not be "the default".
                case "encl":
                    return RRVerticalAxis.Up;

                default:
                    // plant / stable / sewer / mbase / canter all arrive at {0,0} and exit away from
                    // it, which is what Down already describes.
                    return RRVerticalAxis.Down;
            }
        }

        /// <summary>
        /// The land row depth 0 lands on — the arrival row, and the end of the bounds that growth
        /// never moves.
        /// </summary>
        public static int EntryLandRow(RRVerticalAxis axis, int landRowMin, int landRowMax)
        {
            return axis == RRVerticalAxis.Up ? landRowMax - 1 : landRowMin;
        }

        /// <summary>Depth (0 = arrival row, growing away from it) → land row.</summary>
        public static int ToLandRow(RRVerticalAxis axis, int depth, int landRowMin, int landRowMax)
        {
            int entry = EntryLandRow(axis, landRowMin, landRowMax);
            return axis == RRVerticalAxis.Up ? entry - depth : entry + depth;
        }

        /// <summary>Land row → depth. Inverse of <see cref="ToLandRow"/>.</summary>
        public static int ToDepth(RRVerticalAxis axis, int landRow, int landRowMin, int landRowMax)
        {
            int entry = EntryLandRow(axis, landRowMin, landRowMax);
            return axis == RRVerticalAxis.Up ? entry - landRow : landRow - entry;
        }

        /// <summary>
        /// Swap a room's two vertical socket bands in place, so a passage the plan declared on the
        /// wall facing deeper ends up on the wall that actually faces deeper.
        ///
        /// <para>Slots 6-10 are the bottom wall and 17-21 the top wall (<see cref="RRPorts.Rect"/>),
        /// and slot <c>6+i</c> and slot <c>17+i</c> sit at the same column — so swapping <i>within</i>
        /// the same offset keeps the opening above its partner, which is what makes two neighbouring
        /// rooms' doors line up. A horizontal mirror is a different operation
        /// (<see cref="RRPorts.Mirror"/>) and is not wanted here: a climb keeps its left and right
        /// walls.</para>
        /// </summary>
        public static int[] FlipVerticalPorts(int[] ports)
        {
            if (ports == null) return null;
            for (int i = 0; i < 5; i++)
            {
                int bottom = 6 + i;
                int top = 17 + i;
                int tmp = ports[bottom];
                ports[bottom] = ports[top];
                ports[top] = tmp;
            }
            return ports;
        }
    }
}
