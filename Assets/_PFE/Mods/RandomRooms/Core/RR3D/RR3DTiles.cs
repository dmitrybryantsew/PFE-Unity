using System;
using System.Text;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// Turns a band's character grid into the host's tile-data string.
    ///
    /// <para><b>The host format is not a character grid.</b> <c>TileDecoder</c> splits a row on
    /// <c>'.'</c> and reads each token as <i>first char = terrain form, remaining chars = overlay forms
    /// or modifiers</i> (<c>TileDecoder.cs</c>, port of AS3 <c>Tile.dec</c>). Two consequences the
    /// generator's <c>char[][]</c> cannot express, and getting either wrong produces a silently empty
    /// band rather than an error:</para>
    /// <list type="bullet">
    /// <item>An <b>overlay-only</b> cell must still start with a terrain character. <c>"-"</c> alone is
    /// read as a terrain lookup, finds no <c>fForm</c>, logs a warning and decodes to <i>air</i> — so a
    /// beam written that way simply disappears. <c>RRArchitecture.Ladder</c> shows the working form:
    /// <c>"_" + bg + "А"</c>, i.e. air, then overlays. This class follows it (<c>"_А"</c>, <c>"_-"</c>).</item>
    /// <item><b>Water is a modifier, not a form.</b> AS3 appends <c>*</c> to whatever is there
    /// (<c>grid[y, x] += "*"</c>), so a pool cell is <c>"_*"</c> — air that is flagged wet. There is no
    /// water character to emit.</item>
    /// </list>
    ///
    /// <para><b>Row order is the generator's, unchanged.</b> <c>TileDecoder</c> maps
    /// <c>sourceRow 0</c> to <c>y = height - 1</c>, i.e. the top of the room, and
    /// <see cref="RR3DGrid.Cells"/> is already indexed from the top. No flip here — the single
    /// AS3-to-Unity Y flip happens at render time, as it does for every authored room.</para>
    /// </summary>
    public static class RR3DTiles
    {
        /// <summary>Air with a beam/shelf overlay. <c>-</c> is one of AS3's six shelf forms.</summary>
        public static readonly string PlatToken = "_" + RR3DTile.Plat;

        /// <summary>Air with a ladder overlay, the shape <c>RRArchitecture.Ladder</c> writes.</summary>
        public static readonly string LadderToken = "_" + RR3DTile.Ladder;

        /// <summary>Air flagged wet. <c>*</c> is a modifier, not a form.</summary>
        public const string WaterToken = "_*";

        /// <summary>Air, as an empty token — <c>TileDecoder</c> reads it as <c>_</c>.</summary>
        public const string AirToken = "";

        /// <summary>
        /// The token for one generator cell.
        ///
        /// <para>An unrecognised character becomes air rather than throwing: a stray glyph in one cell
        /// should cost that cell, not the whole land. <see cref="IsKnown"/> is what a harness asserts
        /// against, so "no stray characters" is checked where it can be reported rather than silently
        /// absorbed here.</para>
        /// </summary>
        public static string TokenFor(char ch)
        {
            if (ch == RR3DTile.Empty || ch == RR3DTile.Void || ch == '\0') return AirToken;
            if (ch == RR3DTile.Ladder) return LadderToken;
            if (ch == RR3DTile.Water) return WaterToken;
            if (ch == RR3DTile.Plat) return PlatToken;
            if (RR3DTile.WALL.IndexOf(ch) >= 0) return ch.ToString();
            return AirToken;
        }

        /// <summary>Whether <paramref name="ch"/> is a character this class can map.</summary>
        public static bool IsKnown(char ch)
        {
            return ch == RR3DTile.Empty || ch == RR3DTile.Void || ch == '\0'
                || ch == RR3DTile.Ladder || ch == RR3DTile.Water || ch == RR3DTile.Plat
                || RR3DTile.WALL.IndexOf(ch) >= 0;
        }

        /// <summary>
        /// One row of <paramref name="width"/> tokens joined by <c>'.'</c>.
        ///
        /// <para>The count matters: <c>TileDecoder</c> keeps empty entries and indexes a fixed
        /// <c>0..width-1</c> range, so a row with one separator too few shifts every later tile left and
        /// leaves air at the end. <see cref="ToTileDataString"/> therefore always emits exactly
        /// <c>width - 1</c> separators, including for an all-air row (which is <c>"....."</c>, not
        /// <c>""</c> — an empty string makes the decoder skip the row entirely, which is the same result
        /// only by accident).</para>
        /// </summary>
        public static string RowToString(char[] row, int width)
        {
            if (row == null) row = Array.Empty<char>();
            var sb = new StringBuilder(width * 2);
            for (int x = 0; x < width; x++)
            {
                if (x > 0) sb.Append('.');
                sb.Append(x < row.Length ? TokenFor(row[x]) : AirToken);
            }
            return sb.ToString();
        }

        /// <summary>
        /// The whole band as the host reads it: one line per row, top row first.
        /// </summary>
        public static string ToTileDataString(char[][] cells, int width, int height)
        {
            var sb = new StringBuilder(width * height * 2 + height);
            for (int y = 0; y < height; y++)
            {
                if (y > 0) sb.Append('\n');
                sb.Append(RowToString(y < cells.Length ? cells[y] : null, width));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Count characters the mapping would silently turn into air. Used by the offline harness and
        /// by the provider's build log, so "the band is mostly empty" has a cause attached to it.
        /// </summary>
        public static int CountUnknown(char[][] cells, int width, int height)
        {
            int bad = 0;
            for (int y = 0; y < height && y < cells.Length; y++)
            {
                char[] row = cells[y];
                for (int x = 0; x < width; x++)
                {
                    char ch = x < row.Length ? row[x] : '\0';
                    if (!IsKnown(ch)) bad++;
                }
            }
            return bad;
        }
    }
}
