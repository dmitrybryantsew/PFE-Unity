using PFE.Sim.Units;
using PFE.UI.Common;
using UnityEngine;
using UnityEngine.UI;

namespace PFE.UI.HUD
{
    /// <summary>
    /// The sneak/detection eye — the port of the Oracle's <c>vis.visibility</c> clip, driven by
    /// <c>GUI.setVisibility()</c> (<c>inter/GUI.as:971-984</c>) once per frame from <c>GUI.step</c>
    /// (<c>:2033</c>).
    ///
    /// <para><b>What it is.</b> A ring that fills as the world's suspicion of the player (<c>obs</c>)
    /// rises toward <c>maxObs</c>, shown only to a player who can see the meter at all
    /// (<c>showObsInd</c>, which a sneak plate or the <c>stealth</c> effect turns on). It is the one
    /// stealth readout the Oracle has: without it, being spotted is silent until an enemy commits.
    /// All of the arithmetic is <see cref="SneakEyeRules"/>; this class only draws it.</para>
    ///
    /// <para><b>Where it sits.</b> The Oracle re-anchors the clip to the player every frame —
    /// <c>World.w.cam.setKoord(this.vis.visibility, this.gg.X, this.gg.Y - 80)</c> (<c>:981</c>) — so
    /// it is a world-anchored element, not screen furniture. 80 AS3 pixels is <b>0.8 world units</b>
    /// at the port's 100 px/unit, and AS3's Y runs down, so the offset is <c>+0.8</c> on the port's
    /// Y-up axis. <see cref="HudLayout"/> still carries a <c>BottomRight</c> row for
    /// <see cref="HudSlot.SneakEye"/> because that is what <c>GUI.resizeScreen</c> writes
    /// (<c>:318-319</c>) <i>before</i> the first frame — but like the interaction prompt, that row is
    /// only the pre-first-frame default and this element is never registered with the scaler, since
    /// the per-frame anchor would immediately overwrite it.</para>
    ///
    /// <para><b>The artwork is a port choice, and a deliberate one.</b> The Oracle's clip is a
    /// 41-frame eye sprite inside the SWF; the port has no extraction of it, so drawing the real
    /// thing is impossible today. What is drawn instead is a plain radial ring generated at runtime
    /// (<see cref="BuildRingSprite"/>), which reproduces the <i>information</i> — how full the meter
    /// is — and nothing else. The colour ramp (<see cref="ColourFor"/>) is likewise invented: green
    /// at empty, red at full, through the Oracle's own HUD palette. Both are marked here rather than
    /// passed off as Oracle values, and swapping in real art means replacing
    /// <see cref="BuildRingSprite"/> and dropping <see cref="ColourFor"/>, not touching the rules.</para>
    ///
    /// <para><b>Visibility is a <see cref="CanvasGroup"/> alpha.</b> Same reason
    /// <see cref="InteractionPromptView"/> documents: a deactivated GameObject runs no
    /// <c>LateUpdate</c>, and <see cref="WorldAnchoredHudElement"/> needs one more frame of life to
    /// place the ring on the frame it reappears.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class SneakEyeView : MonoBehaviour
    {
        /// <summary>
        /// The ring's drawn size in reference-canvas pixels. <b>Port choice</b>: the Oracle's clip
        /// bounds live in the SWF and are not in script. 44 reads clearly around a unit sprite
        /// without covering it, which is the size the eye needs to be.
        /// </summary>
        public const float RingSize = 44f;

        /// <summary>
        /// How far above the player the ring floats, in world units. <b>Oracle value</b>:
        /// <c>gg.Y - 80</c> (<c>GUI.as:981</c>) at 100 px/unit.
        /// </summary>
        public const float HeadOffsetY = 0.8f;

        /// <summary>The generated texture's edge, in pixels. Power of two, upsampled by the GPU.</summary>
        private const int TextureSize = 128;

        /// <summary>Ring thickness as a fraction of the radius — port choice, see the type remarks.</summary>
        private const float Thickness = 0.22f;

        [SerializeField]
        [Tooltip("The radial fill. Its sprite is generated at runtime — see BuildRingSprite.")]
        private Image _fill;

        [SerializeField]
        [Tooltip("Group whose alpha shows and hides the ring. Never deactivate this GameObject.")]
        private CanvasGroup _group;

        [SerializeField]
        [Tooltip("Pins the ring over the player's head. See WorldAnchoredHudElement.")]
        private WorldAnchoredHudElement _anchor;

        /// <summary>The last frame handed to <see cref="Refresh"/>. For tests and inspection.</summary>
        public int LastFrame { get; private set; }

        /// <summary>The last fill fraction written. For tests and inspection.</summary>
        public float LastFill { get; private set; }

        /// <summary>Whether the ring is currently drawn. For tests and inspection.</summary>
        public bool IsShown { get; private set; }

        /// <summary>
        /// Wire the view. Called once by the bootstrapper; the sprite is built here so a test that
        /// constructs the component directly can also call it.
        /// </summary>
        public void Construct(Image fill, CanvasGroup group, WorldAnchoredHudElement anchor)
        {
            _fill = fill;
            _group = group;
            _anchor = anchor;

            if (_fill != null && _fill.sprite == null)
            {
                _fill.sprite = BuildRingSprite(TextureSize);
                _fill.type = Image.Type.Filled;
                _fill.fillMethod = Image.FillMethod.Radial360;
                _fill.fillOrigin = (int)Image.Origin360.Top;
                _fill.fillClockwise = true;
                _fill.preserveAspect = true;
            }

            Hide();
        }

        /// <summary>Anchor the ring to the unit it describes. Idempotent; call when the player is known.</summary>
        public void SetTarget(Transform target)
        {
            if (_anchor == null || target == null)
            {
                return;
            }

            _anchor.WorldOffset = new Vector3(0f, HeadOffsetY, 0f);
            _anchor.SetTarget(target);
        }

        /// <summary>
        /// Apply one frame of the meter. The gate and the frame both come from
        /// <see cref="SneakEyeRules"/> — nothing is decided here.
        /// </summary>
        /// <param name="showObservationIndicator">AS3 <c>gg.showObsInd</c>.</param>
        /// <param name="observation">AS3 <c>gg.obs</c>.</param>
        /// <param name="maxObservation">AS3 <c>gg.maxObs</c>.</param>
        /// <param name="pipBuckActive">AS3 <c>World.w.pip.active</c>.</param>
        public void Refresh(
            bool showObservationIndicator,
            float observation,
            float maxObservation,
            bool pipBuckActive)
        {
            if (!SneakEyeRules.IsVisible(showObservationIndicator, observation, pipBuckActive))
            {
                Hide();
                return;
            }

            int frame = SneakEyeRules.FrameIndex(observation, maxObservation);
            float fill = SneakEyeRules.FillFraction(frame);

            LastFrame = frame;
            LastFill = fill;
            IsShown = true;

            if (_fill != null)
            {
                _fill.fillAmount = fill;
                _fill.color = ColourFor(fill);
            }

            if (_group != null)
            {
                _group.alpha = 1f;
            }
        }

        /// <summary>Hide the ring without deactivating the GameObject — see the type remarks.</summary>
        public void Hide()
        {
            IsShown = false;

            if (_group != null)
            {
                _group.alpha = 0f;
            }
        }

        /// <summary>
        /// Empty → full as green → yellow → orange → red, through the Oracle's own HUD palette.
        /// <b>Port choice</b>: the Oracle's clip changes appearance across its 41 frames and that
        /// artwork is not available, so the colour is derived from the fill instead of read from it.
        /// </summary>
        private static Color ColourFor(float fill)
        {
            if (fill <= 0.5f)
            {
                return Color.Lerp(PfeUiColors.Green, PfeUiColors.Yellow, fill * 2f);
            }

            if (fill <= 0.8f)
            {
                return Color.Lerp(PfeUiColors.Yellow, PfeUiColors.Orange, (fill - 0.5f) / 0.3f);
            }

            return Color.Lerp(PfeUiColors.Orange, PfeUiColors.Red, (fill - 0.8f) / 0.2f);
        }

        /// <summary>
        /// A soft annulus as a <see cref="Sprite"/>. Generated rather than imported because the port
        /// has no extraction of the Oracle's eye art — see the type remarks. White, so
        /// <see cref="Image.color"/> tints it.
        /// </summary>
        public static Sprite BuildRingSprite(int size)
        {
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "SneakEyeRing",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            float centre = (size - 1) * 0.5f;
            float outer = centre;
            float inner = centre * (1f - Thickness);

            var pixels = new Color32[size * size];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - centre;
                    float dy = y - centre;
                    float distance = Mathf.Sqrt(dx * dx + dy * dy);

                    // Two smooth edges, one pixel wide, so the ring does not alias into a staircase.
                    float a = Mathf.Clamp01(distance - (inner - 1f));
                    float b = Mathf.Clamp01((outer + 1f) - distance);
                    float alpha = Mathf.Min(a, b);

                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)(alpha * 255f));
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, true);

            return Sprite.Create(
                texture,
                new Rect(0f, 0f, size, size),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect);
        }
    }
}
