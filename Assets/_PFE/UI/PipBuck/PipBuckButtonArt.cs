using UnityEngine;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The page-confirm button art (SWF symbol 508, shape 506) without the baked "OK" caption.
    ///
    /// <para>The FFDec export of symbol 508 composites the design-time caption into the PNG, so a
    /// view that draws its own <c>accept</c>/<c>cancel</c> caption over it double-prints. The button
    /// background itself is a single 187x28 rectangle with a radial gradient and a 1px
    /// <c>#00ff99</c> stroke; this class renders that clean plate so the page's own caption is the
    /// only text on it.</para>
    /// </summary>
    public static class PipBuckButtonArt
    {
        public const int Width = 187;
        public const int Height = 28;

        private const float GradientCenterX = 94.1f;
        private const float GradientCenterY = 14f;
        private const float GradientRadiusX = 819.2f * 0.3317f * 0.353405f;
        private const float GradientRadiusY = 819.2f * 0.08369446f;

        private static readonly Color32 Inner = new Color32(0x00, 0x00, 0x00, 0xFF);
        private static readonly Color32 Outer = new Color32(0x00, 0x46, 0x29, 0xFF);
        private static readonly Color32 Stroke = new Color32(0x00, 0xFF, 0x99, 0xFF);

        private static Sprite _sprite;

        /// <summary>One pixel of the clean button plate at <paramref name="x"/>/<paramref name="y"/>.</summary>
        public static Color32 Sample(int x, int y)
        {
            if (x == 0 || x == Width - 1 || y == 0 || y == Height - 1) return Stroke;

            float dx = (x + 0.5f - GradientCenterX) / GradientRadiusX;
            float dy = (y + 0.5f - GradientCenterY) / GradientRadiusY;
            float t = Mathf.Clamp01(Mathf.Sqrt(dx * dx + dy * dy));

            return new Color32(
                (byte)Mathf.RoundToInt(Inner.r + (Outer.r - Inner.r) * t),
                (byte)Mathf.RoundToInt(Inner.g + (Outer.g - Inner.g) * t),
                (byte)Mathf.RoundToInt(Inner.b + (Outer.b - Inner.b) * t),
                0xFF);
        }

        public static Texture2D CreateTexture()
        {
            var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
            {
                name = "PipBuckConfirmButton",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };

            var pixels = new Color32[Width * Height];
            for (int y = 0; y < Height; y++)
            {
                int row = (Height - 1 - y) * Width;
                for (int x = 0; x < Width; x++)
                {
                    pixels[row + x] = Sample(x, y);
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        public static Sprite CreateSprite()
        {
            Texture2D texture = CreateTexture();
            var sprite = Sprite.Create(
                texture,
                new Rect(0f, 0f, Width, Height),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect);
            sprite.name = texture.name;
            sprite.hideFlags = HideFlags.DontSave;
            return sprite;
        }

        /// <summary>Cached clean button sprite.</summary>
        public static Sprite GetSprite()
        {
            if (_sprite == null) _sprite = CreateSprite();
            return _sprite;
        }
    }
}
