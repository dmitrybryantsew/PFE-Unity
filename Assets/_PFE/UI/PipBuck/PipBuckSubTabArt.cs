using UnityEngine;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The sub-tab button art — SWF symbol 1011, rendered from its own shapes.
    ///
    /// <para>The exported PNGs have the author's Russian placeholder "Оружие 1" rasterised into
    /// them, exactly like the main tab button symbol 1143. The frame-1/frame-2 background shapes are
    /// plain rectangles with a radial gradient and a green stroke: frame 1 is shape 1004 (1px
    /// stroke, outer stop <c>#004629</c>), frame 2 is shape 1007 (3px stroke, outer stop
    /// <c>#006d40</c>). This class evaluates the same recipe at 138x32.</para>
    /// </summary>
    public static class PipBuckSubTabArt
    {
        public const int Width = 138;
        public const int Height = 32;

        private const float ShapeOffset = 1.5f;
        private const float RectWidth = 132f;
        private const float RectHeight = 28f;
        private const float GradientCenterX = 66f;
        private const float GradientCenterY = 14f;
        private const float GradientRadiusX = 819.2f * 0.0823f;
        private const float GradientRadiusY = 819.2f * 0.0837f;

        private static readonly Color32 GradientInner = new Color32(0x00, 0x00, 0x00, 0xFF);
        private static readonly Color32 GradientOuterNormal = new Color32(0x00, 0x46, 0x29, 0xFF);
        private static readonly Color32 GradientOuterActive = new Color32(0x00, 0x6D, 0x40, 0xFF);
        private static readonly Color32 Stroke = new Color32(0x00, 0xFF, 0x99, 0xFF);

        private const float StrokeWidthNormal = 1f;
        private const float StrokeWidthActive = 3f;
        private const int Supersample = 4;

        private static Sprite _normal;
        private static Sprite _active;

        /// <summary>One pixel of the sub-tab button at <paramref name="x"/>/<paramref name="y"/>.</summary>
        public static Color32 Sample(int x, int y, bool active)
        {
            float halfStroke = (active ? StrokeWidthActive : StrokeWidthNormal) * 0.5f;
            Color32 outer = active ? GradientOuterActive : GradientOuterNormal;

            const int n = Supersample;
            const float step = 1f / n;
            const float first = step * 0.5f;

            int sumR = 0, sumG = 0, sumB = 0, covered = 0;

            for (int iy = 0; iy < n; iy++)
            {
                float shapeY = y + first + iy * step - ShapeOffset;

                for (int ix = 0; ix < n; ix++)
                {
                    float shapeX = x + first + ix * step - ShapeOffset;
                    float signed = SignedDistanceToOutline(shapeX, shapeY);

                    if (signed < -halfStroke) continue;

                    if (signed <= halfStroke)
                    {
                        sumR += Stroke.r;
                        sumG += Stroke.g;
                        sumB += Stroke.b;
                    }
                    else
                    {
                        float t = GradientT(shapeX, shapeY);
                        sumR += (int)(outer.r * t);
                        sumG += (int)(outer.g * t);
                        sumB += (int)(outer.b * t);
                    }

                    covered++;
                }
            }

            if (covered == 0) return new Color32(0, 0, 0, 0);

            const int samples = n * n;
            const int half = samples / 2;

            return new Color32(
                (byte)((sumR + half) / samples),
                (byte)((sumG + half) / samples),
                (byte)((sumB + half) / samples),
                (byte)((covered * 255 + half) / samples));
        }

        private static float SignedDistanceToOutline(float shapeX, float shapeY)
        {
            if (shapeX >= 0f && shapeX <= RectWidth && shapeY >= 0f && shapeY <= RectHeight)
            {
                return Mathf.Min(Mathf.Min(shapeX, RectWidth - shapeX),
                                 Mathf.Min(shapeY, RectHeight - shapeY));
            }

            float outsideX = Mathf.Max(0f, Mathf.Max(-shapeX, shapeX - RectWidth));
            float outsideY = Mathf.Max(0f, Mathf.Max(-shapeY, shapeY - RectHeight));
            return -Mathf.Sqrt(outsideX * outsideX + outsideY * outsideY);
        }

        private static float GradientT(float shapeX, float shapeY)
        {
            float dx = (shapeX - GradientCenterX) / GradientRadiusX;
            float dy = (shapeY - GradientCenterY) / GradientRadiusY;
            float t = Mathf.Sqrt(dx * dx + dy * dy);
            return t > 1f ? 1f : t;
        }

        public static Texture2D CreateTexture(bool active)
        {
            var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
            {
                name = active ? "PipBuckSubTabActive" : "PipBuckSubTabNormal",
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
                    pixels[row + x] = Sample(x, y, active);
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        public static Sprite CreateSprite(bool active)
        {
            Texture2D texture = CreateTexture(active);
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

        /// <summary>Cached sprite for the resting/active frame.</summary>
        public static Sprite GetSprite(bool active)
        {
            if (active)
            {
                if (_active == null) _active = CreateSprite(true);
                return _active;
            }

            if (_normal == null) _normal = CreateSprite(false);
            return _normal;
        }
    }
}
