namespace PFE.Systems.Map
{
    /// <summary>
    /// AS3 <c>Location.bezdna</c> — the <b>bottomless room</b>, where a prop that reaches the last row
    /// of the grid does not stop on it but falls out of the world.
    ///
    /// <para><b>The oracle is eleven lines of <c>Box.forces()</c> and both halves live in the
    /// <c>if(dy &gt; 0)</c> branch</b> (<c>Box.as:1053-1063</c>), i.e. only while a prop is
    /// <i>falling</i>:</para>
    /// <code>
    /// if(Y &gt;= (loc.spaceY - 1) * Tile.tileY &amp;&amp; !loc.bezdna)
    ///    _loc4_ = (loc.spaceY - 1) * Tile.tileY;      // the floor clamp
    /// if(Y &gt;= loc.spaceY * Tile.tileY - 1 &amp;&amp; loc.bezdna)
    /// {
    ///    this.invis = true;
    ///    if(vis) { this.remVisual(); }                 // gone, for ever
    /// }
    /// </code>
    ///
    /// <para><b>Two thresholds one tile apart, and the room picks which one applies.</b> A normal room
    /// stops the prop's <i>bottom</i> on the top edge of the last row
    /// (<c>(spaceY - 1) * tileY</c>); a bottomless room lets it keep falling to within 1 px of the
    /// room's own bottom edge (<c>spaceY * tileY - 1</c>) and then removes it. A room can never take
    /// both arms, so a caller must not chain them as if one were a fallback for the other — that is
    /// why this type exposes two named predicates rather than one "resolve the floor" function.</para>
    ///
    /// <para><b>Both spaces, spelled out once.</b> AS3 is Y-down from the room's top; the port is
    /// Y-up from the room's bottom, and <c>ObjectInstance.position.y</c> is the prop's <b>bottom</b>
    /// edge (<c>GetApproximateBounds</c> builds <c>Rect(x - w/2, y, w, h)</c>). So
    /// <c>yUp = roomHeightPixels - Y_as3</c> and <c>roomHeightPixels = roomHeightTiles *
    /// tileSizePixels</c>. Both halves of the oracle are given here as functions of the tile grid so
    /// the flip is arithmetic a fixture can check rather than a comment a reader has to trust.</para>
    ///
    /// <para><b>What the port does differently, and why.</b> AS3 leaves the invisible box in
    /// <c>loc.objs</c>, still stepping and still gaining <c>Y</c> for ever; it is harmless there
    /// because <c>invis</c> excludes it from <c>Box.checkShelf</c> and <c>remVisual</c> already took
    /// the sprite away. The port instead <b>stops simulating</b> the prop and hides it
    /// (<c>ObjectInstance.fellOutOfWorld</c>), because a prop that keeps integrating without bound is
    /// a leak in a layer that walks every tracked prop each tick. The observable is the same: it is
    /// gone, it is not a shelf, and it is not drawn. <c>RoomInstance.Activate</c> puts it back, which
    /// is AS3's <c>Box.setNull(true)</c> (<c>Box.as:483-491</c>) restoring <c>invis</c> and the
    /// starting position on <c>Location.reactivate</c> (<c>Location.as:2216-2225</c>).</para>
    /// </summary>
    public static class BottomlessRule
    {
        /// <summary>
        /// The oracle's <c>- 1</c> in <c>Y &gt;= spaceY * tileY - 1</c> (<c>Box.as:1057</c>) — the
        /// prop's bottom has to come within <b>one pixel</b> of the room's bottom edge before it is
        /// removed. A tile-sized threshold would swallow a prop one row too early, which is visible:
        /// a crate that should have one more frame of fall disappears instead.
        /// </summary>
        public const float EscapeOffsetPixels = 1f;

        /// <summary>
        /// AS3 <c>(loc.spaceY - 1) * Tile.tileY</c> — the <b>top edge of the last row</b>, in the
        /// oracle's down-positive pixels, measured from the room's top. This is the value
        /// <c>Box.as:1053-1056</c> assigns to <c>_loc4_</c> when a prop reaches the floor of a room
        /// that is not bottomless.
        ///
        /// <para><b>It is a backstop, not the usual answer.</b> In every shipped room the last row is
        /// solid, so the tile sweep refuses the move first and this clamp never binds. It exists for
        /// the room whose bottom row has a hole in it, where AS3 still stops the prop on the row's top
        /// edge rather than letting it drop one tile further.</para>
        /// </summary>
        public static float FloorClampDownY(int roomHeightTiles, float tileSizePixels)
            => (roomHeightTiles - 1) * tileSizePixels;

        /// <summary>
        /// The same edge in the port's <b>y-up</b> space — the value a caller may hand to
        /// <c>Mathf.Clamp</c> as the lower bound of a prop's bottom edge.
        ///
        /// <para>That is <c>roomHeightPixels - (spaceY - 1) * tileY</c>, which reduces to
        /// <c>tileY</c>. It is written as the subtraction rather than as the reduced literal on
        /// purpose: a reader who checks <c>tileSizePixels</c> against the oracle's expression has to do
        /// the algebra in their head, and the first draft of this port clamped to <c>0f</c> — one full
        /// tile too low — because the reduction was assumed rather than derived.</para>
        /// </summary>
        public static float FloorClampY(int roomHeightTiles, float tileSizePixels)
            => roomHeightTiles * tileSizePixels - FloorClampDownY(roomHeightTiles, tileSizePixels);

        /// <summary>
        /// AS3 <c>if(Y &gt;= loc.spaceY * Tile.tileY - 1 &amp;&amp; loc.bezdna)</c>
        /// (<c>Box.as:1057-1063</c>) — <b>this prop has just left the world.</b>
        ///
        /// <para><c>bottomRoomLocalY</c> is the prop's bottom edge in room-local pixels after this
        /// substep's move, y-up. A non-bottomless room answers <c>false</c> for every input, including
        /// one already past the threshold — the clamp above is what handles that case, and conflating
        /// the two would make a normal room eat its props.</para>
        /// </summary>
        /// <param name="bottomRoomLocalY">The prop's bottom edge, room-local pixels, y-up.</param>
        /// <param name="bezdna">The room's <c>Location.bezdna</c>.</param>
        public static bool FallsOut(float bottomRoomLocalY, bool bezdna)
            => bezdna && bottomRoomLocalY <= EscapeOffsetPixels;
    }
}
