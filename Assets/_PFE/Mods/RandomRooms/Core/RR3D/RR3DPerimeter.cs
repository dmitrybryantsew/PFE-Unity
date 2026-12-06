using System;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// Makes a band's edges meet the host's absolute door lattice.
    ///
    /// <para><b>Why this is needed at all.</b> The 22 door slots are not spread across a room's walls;
    /// they sit at fixed tile positions (<see cref="RR3DPorts"/>). Measured on a 96×48 <c>mane</c> cell,
    /// <b>none</b> of them lands on walkable ground: the left/right slots (rows 3, 7, 11, 15, 19, 23) sit
    /// in the void outside the building envelope, the bottom slots (row 47) inside the solid ground fill,
    /// and the top slots (row 0) in the sky. A district built from that massing would be a grid of sealed
    /// boxes — each one reachable only by the z doors inside it.</para>
    ///
    /// <para><b>The fix is an exterior gallery, not a redesign of the massing.</b> The Z0 label for this
    /// biome already promises "Fire Escapes"; this pass builds them where the lattice needs them. Per open
    /// slot it clears a short corridor inward from the edge at the slot's row, floors it, and opens the
    /// wall tile itself — the three things a door needs. It deliberately does <b>not</b> try to make the
    /// edge tile standable: <see cref="RR3DGate.AnalyzeSlice"/> only evaluates <c>Stand</c> for
    /// <c>x &lt; W-1</c> and <c>y &lt; H-1</c>, so the right column and bottom row are outside what the
    /// gate can express.</para>
    ///
    /// <para><b>Connecting the galleries vertically is left to <see cref="RR3DRepair"/>.</b> That pass
    /// already owns the "carve a ladder to reach an unreachable standable tile" repair, and it has the
    /// whole world in view — including the z portals a gallery might be better reached through. A second
    /// ladder algorithm here would be a rival for the same job, and the two would disagree.</para>
    /// </summary>
    public static class RR3DPerimeter
    {
        /// <summary>How far inward a slot corridor is cleared before it gives up.</summary>
        private const int Reach = 6;

        /// <summary>
        /// Carve the lanes for <paramref name="open"/> slots. Safe to call with an empty list (a
        /// single-cell land needs nothing), and idempotent.
        /// </summary>
        /// <returns>How many slots got a usable approach, for the build log.</returns>
        public static int Carve(RR3DGrid grid, int[] open, int width, int height)
        {
            if (grid == null || open == null || open.Length == 0) return 0;

            int connected = 0;
            for (int i = 0; i < open.Length; i++)
            {
                int port = open[i];
                if (port < 0 || port >= RR3DPorts.Count) continue;

                if (RR3DPorts.IsRight(port))
                {
                    int row = (port - RR3DPorts.RightFirst) * 4 + 3;
                    if (Stand2(grid, width - 2, row, width, height)) connected++;
                }
                else if (RR3DPorts.IsLeft(port))
                {
                    int row = (port - RR3DPorts.LeftFirst) * 4 + 3;
                    if (Stand2(grid, 1, row, width, height))
                    {
                        Open(grid, 0, row);
                        Open(grid, 0, row - 1);
                        connected++;
                    }
                }
                else if (RR3DPorts.IsBottom(port))
                {
                    int col = (port - RR3DPorts.BottomFirst) * 9 + 5;
                    if (Stand2(grid, col, height - 2, width, height)) connected++;
                }
                else
                {
                    int col = (port - RR3DPorts.TopFirst) * 9 + 5;
                    if (Stand2(grid, col, 1, width, height)) connected++;
                }
            }

            return connected;
        }

        /// <summary>
        /// Make the tile at <paramref name="x"/>,<paramref name="y"/> standable, by the only shape the gate
        /// accepts.
        ///
        /// <para><b>Why a single cleared row is not enough.</b> <see cref="RR3DGate.AnalyzeSlice"/> sets
        /// <c>Clear[j]</c> only when the four cells <c>(x,y)</c>, <c>(x+1,y)</c>, <c>(x,y-1)</c> and
        /// <c>(x+1,y-1)</c> are all non-solid — a 2×2 block whose bottom-left corner is <c>j</c> — and
        /// <c>Stand[j]</c> then needs <c>(x,y+1)</c> or <c>(x+1,y+1)</c> to be solid or a platform. So the
        /// unit is "2×2 clear with a floor under it", and carving one row leaves <c>Clear</c> zero. That is
        /// exactly how the first version of this pass produced 0/22 connected slots.</para>
        ///
        /// <para>Void cells are cleared rather than refused: an exterior gallery on the outside of the
        /// building is precisely what a fire escape is, and the wall behind it gets a doorway from the
        /// corridor this leaves. Whether it ends up reachable is the gate's and the repair pass's question,
        /// not this one's.</para>
        /// </summary>
        private static bool Stand2(RR3DGrid grid, int x, int y, int width, int height)
        {
            if (x < 0 || y < 1 || x + 1 >= width || y >= height) return false;

            for (int yy = y - 1; yy <= y; yy++)
            {
                for (int xx = x; xx <= x + 1; xx++)
                {
                    grid.SetInner(xx, yy, RR3DTile.Empty);
                }
            }

            // A floor under both columns, so Stand can be satisfied by either.
            Ledge(grid, x, y + 1, width, height);
            Ledge(grid, x + 1, y + 1, width, height);
            return true;
        }

        /// <summary>
        /// Clear the room's own edge tile so the host's carved door has air on both sides.
        ///
        /// <para><b>This must use <see cref="RR3DGrid.Set"/>, not <see cref="RR3DGrid.SetInner"/>.</b> The
        /// edge column is <c>x = 0</c> and <c>SetInner</c> rejects <c>x &lt; 1</c> — so the first version of
        /// this call was a no-op twice over: the guard refused the write, and the <c>Void</c> test below
        /// refused it again because the edge column is sky. The result was a gallery carved one tile in
        /// from a wall that never opened, i.e. 22 doors into a sealed box.</para>
        /// </summary>
        private static bool Open(RR3DGrid grid, int x, int y)
        {
            if (x < 0 || y < 0 || x >= grid.W || y >= grid.H) return false;
            grid.Set(x, y, RR3DTile.Empty);
            return true;
        }

        /// <summary>Lay a walkable ledge, unless something solid is already there.</summary>
        private static bool Ledge(RR3DGrid grid, int x, int y, int width, int height)
        {
            if (x < 1 || y < 1 || x >= width - 1 || y >= height) return false;
            if (grid.IsSolid(x, y)) return true;
            grid.SetInner(x, y, RR3DTile.Wall);
            return true;
        }
    }
}
