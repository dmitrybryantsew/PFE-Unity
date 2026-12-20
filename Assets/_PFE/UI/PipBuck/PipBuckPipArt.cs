using UnityEngine;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The Skills page's twenty-pip progress cells, rendered from the Oracle's own shape data.
    ///
    /// <para><b>Why generated rather than imported.</b> The SMF exports are six 11x21 frames
    /// (regular pip 906 frames 1..3 = shapes 903/904/905, milestone pip 910 frames 1..3 = shapes
    /// 907/908/909), but the composition asset carries no per-frame sprites for them and the page
    /// needs to select a frame per cell. Rebuilding the exact pixels from the exported shapes keeps
    /// the pipeline self-contained and lets the unit tests assert the colours directly.</para>
    /// </summary>
    public static class PipBuckPipArt
    {
        /// <summary>The three SWF frame states, in frame order 1..3.</summary>
        public enum PipFill
        {
            Unfilled = 0,
            Committed = 1,
            Pending = 2,
        }

        /// <summary>Exported sprite size — shapes 903..909 are 11x21 including the 1px stroke.</summary>
        public const int Width = 11;

        /// <inheritdoc cref="Width"/>
        public const int Height = 21;

        private static readonly Color32 Stroke = new Color32(0x00, 0xFF, 0x99, 0xFF);

        private static readonly Color32[] RegularFills =
        {
            new Color32(0x00, 0x00, 0x00, 0xFF), // frame 1 — #000000
            new Color32(0x00, 0xFF, 0x99, 0xFF), // frame 2 — #00FF99
            new Color32(0x00, 0x87, 0x51, 0xFF), // frame 3 — #008751
        };

        private static readonly Color32[] MilestoneFills =
        {
            new Color32(0x51, 0x3A, 0x00, 0xFF), // frame 1 — #513A00
            new Color32(0xFF, 0xFC, 0x00, 0xFF), // frame 2 — #FFFC00
            new Color32(0xD2, 0xA2, 0x01, 0xFF), // frame 3 — #D2A201
        };

        private static readonly Sprite[,] Cache = new Sprite[2, 3];

        /// <summary>
        /// The cell's state from the two levels <c>PipPageStat.setStatItem</c> tests
        /// (<c>PipPageStat.as:530-541</c>).
        /// </summary>
        public static PipFill FillFor(int pipNumber, float minLevel, float level)
        {
            if (pipNumber <= minLevel) return PipFill.Committed;
            if (pipNumber <= level) return PipFill.Pending;
            return PipFill.Unfilled;
        }

        /// <summary>One pixel of a pip, x across and y down from the top-left of the 11x21 sprite.</summary>
        public static Color32 Sample(int x, int y, bool milestone, PipFill fill)
        {
            if (x == 0 || x == Width - 1 || y == 0 || y == Height - 1) return Stroke;

            Color32[] fills = milestone ? MilestoneFills : RegularFills;
            return fills[(int)fill];
        }

        public static Texture2D CreateTexture(bool milestone, PipFill fill)
        {
            var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
            {
                name = "PipBuckPip_" + (milestone ? "Milestone_" : "Regular_") + fill,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };

            var pixels = new Color32[Width * Height];
            for (int y = 0; y < Height; y++)
            {
                int row = (Height - 1 - y) * Width;
                for (int x = 0; x < Width; x++)
                {
                    pixels[row + x] = Sample(x, y, milestone, fill);
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>A cached 11x21 sprite for one cell state.</summary>
        public static Sprite GetSprite(bool milestone, PipFill fill)
        {
            int m = milestone ? 1 : 0;
            int f = (int)fill;
            if (Cache[m, f] != null) return Cache[m, f];

            Texture2D texture = CreateTexture(milestone, fill);
            Sprite sprite = Sprite.Create(
                texture,
                new Rect(0f, 0f, Width, Height),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect);
            sprite.name = texture.name;
            sprite.hideFlags = HideFlags.DontSave;
            Cache[m, f] = sprite;
            return sprite;
        }
    }
}
