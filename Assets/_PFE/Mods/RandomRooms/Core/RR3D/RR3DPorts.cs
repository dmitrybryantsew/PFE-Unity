namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// The host's 22 door slots, as arithmetic.
    ///
    /// <para><b>This is a mirror of <c>RoomGenerator.GetDoorTilePosition</c>, and it is absolute.</b>
    /// The slots are not distributed across a room's walls — they sit at fixed tile positions derived
    /// from AS3's formulas, so two neighbouring cells only line up when both are built at the same
    /// canvas. On a 96×48 canvas the slots cover the upper rows and the two vertical edges, which is
    /// why a district's connection lanes have to be placed to meet them rather than the other way
    /// round.</para>
    ///
    /// <para><b>Two coordinate spaces, and mixing them is the easy mistake.</b> The host speaks
    /// <i>room tile space</i> with <c>y = 0</c> at the <b>bottom</b> (Unity's Y-up), because
    /// <c>TileDecoder</c> flips the source rows on the way in. <see cref="RR3DGrid"/> indexes rows
    /// from the <b>top</b>. <see cref="TileFor"/> returns the host's space, <see cref="CellFor"/>
    /// returns the generator's; the second is the one to probe a band's grid with.</para>
    /// </summary>
    public static class RR3DPorts
    {
        /// <summary>How many slots the host allocates. <c>RoomTemplate.doorQuality</c> is sized 24.</summary>
        public const int Count = 22;

        /// <summary>Right wall, six slots, top-most first.</summary>
        public const int RightFirst = 0, RightLast = 5;

        /// <summary>Bottom edge, five slots, left to right.</summary>
        public const int BottomFirst = 6, BottomLast = 10;

        /// <summary>Left wall, six slots, top-most first.</summary>
        public const int LeftFirst = 11, LeftLast = 16;

        /// <summary>Top edge, five slots, left to right.</summary>
        public const int TopFirst = 17, TopLast = 21;

        /// <summary>
        /// A side's slot pairs with the opposite side's slot plus this offset, which is what
        /// <c>ProceduralLandBuilder.LinkRooms</c> adds (<c>pTarget = p + 11</c>). Right 0 ↔ left 11,
        /// bottom 6 ↔ top 17.
        /// </summary>
        public const int MirrorOffset = 11;

        public static bool IsRight(int index) => index >= RightFirst && index <= RightLast;
        public static bool IsBottom(int index) => index >= BottomFirst && index <= BottomLast;
        public static bool IsLeft(int index) => index >= LeftFirst && index <= LeftLast;
        public static bool IsTop(int index) => index >= TopFirst && index <= TopLast;

        /// <summary>
        /// The slot on the opposite side that pairs with <paramref name="index"/>, or <c>-1</c> when
        /// <paramref name="index"/> is out of range. Right ↔ left, bottom ↔ top.
        /// </summary>
        public static int Mirror(int index)
        {
            if (index < 0 || index >= Count) return -1;
            if (IsRight(index)) return index + MirrorOffset;
            if (IsBottom(index)) return index + MirrorOffset;
            if (IsLeft(index)) return index - MirrorOffset;
            return index - MirrorOffset;
        }

        /// <summary>
        /// The slot's probe tile in the host's room tile space (<c>y = 0</c> is the bottom).
        ///
        /// <para>Verbatim from <c>RoomGenerator.GetDoorTilePosition</c>, including the <c>+ 5</c> on the
        /// bottom and top edges: AS3's <c>baseCol</c> is <c>(i - 6) * 9 + 4</c> and <c>DoorCarver</c>
        /// carves <c>[baseCol + 1, baseCol + 2]</c>, so <c>baseCol + 1</c> is always inside the opening.
        /// A mirror that used <c>baseCol</c> would probe a tile one to the left of the door.</para>
        /// </summary>
        public static void TileFor(int index, int width, int height, out int x, out int y)
        {
            if (width <= 0) width = 1;
            if (height <= 0) height = 1;

            if (IsRight(index))
            {
                x = width - 1;
                y = height - 1 - (index * 4 + 3);
            }
            else if (IsBottom(index))
            {
                x = (index - BottomFirst) * 9 + 5;
                y = 0;
            }
            else if (IsLeft(index))
            {
                x = 0;
                y = height - 1 - ((index - LeftFirst) * 4 + 3);
            }
            else if (IsTop(index))
            {
                x = (index - TopFirst) * 9 + 5;
                y = height - 1;
            }
            else
            {
                x = 0;
                y = 0;
            }
        }

        /// <summary>
        /// The slot's tile in the generator's row space (<c>row = 0</c> is the <b>top</b>), which is how
        /// <see cref="RR3DGrid"/> and the gate's per-tile arrays are indexed.
        /// </summary>
        public static void CellFor(int index, int width, int height, out int col, out int row)
        {
            TileFor(index, width, height, out col, out int y);
            row = height - 1 - y;
        }

        /// <summary>
        /// The index into a band's flat per-tile arrays (<c>row * width + col</c>), or <c>-1</c> when the
        /// slot falls outside the canvas. A canvas narrower than 41 tiles cannot hold the bottom/top
        /// slots at all — the highest is at column 41 — so this is a real case, not a guard for form.
        /// </summary>
        public static int FlatIndex(int index, int width, int height)
        {
            CellFor(index, width, height, out int col, out int row);
            if (col < 0 || col >= width || row < 0 || row >= height) return -1;
            return row * width + col;
        }

        /// <summary>
        /// The slots a cell should offer towards each of its four neighbours.
        ///
        /// <para>Returns the indices to open, given which neighbours exist. A cell on the district's
        /// edge gets nothing on that side, which is what keeps a district from opening a door into
        /// nothing — the failure mode <c>RoomTransitionManager.ReportMissingLayer</c> exists to name.</para>
        /// </summary>
        public static int[] OpenTowards(bool right, bool left, bool bottom, bool top)
        {
            int n = (right ? RightLast - RightFirst + 1 : 0)
                  + (bottom ? BottomLast - BottomFirst + 1 : 0)
                  + (left ? LeftLast - LeftFirst + 1 : 0)
                  + (top ? TopLast - TopFirst + 1 : 0);

            var open = new int[n];
            int k = 0;
            if (right) for (int i = RightFirst; i <= RightLast; i++) open[k++] = i;
            if (bottom) for (int i = BottomFirst; i <= BottomLast; i++) open[k++] = i;
            if (left) for (int i = LeftFirst; i <= LeftLast; i++) open[k++] = i;
            if (top) for (int i = TopFirst; i <= TopLast; i++) open[k++] = i;
            return open;
        }
    }
}
