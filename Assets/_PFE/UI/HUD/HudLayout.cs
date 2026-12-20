using UnityEngine;

namespace PFE.UI.HUD
{
    /// <summary>
    /// Which HUD element an anchor belongs to. The names are the port's own; the Oracle identifies
    /// them by MovieClip path (<c>vis.textWeapon</c>, <c>vis.odBar</c>, …), recorded on each table
    /// entry in <see cref="HudLayout"/>.
    /// </summary>
    public enum HudSlot
    {
        /// <summary>Oracle <c>vis.textWeapon</c> — weapon name, magazine readout and ammo type, as one block.</summary>
        WeaponBlock,

        /// <summary>Oracle <c>vis.hpBar</c> — the three-layer health bar (<c>hp</c> / <c>healhp</c> / <c>rad</c>).</summary>
        HealthBar,

        /// <summary>Oracle <c>vis.hp</c> — the <c>ceil(hp)/ceil(maxhp)</c> readout.</summary>
        HealthText,

        /// <summary>Oracle <c>vis.manaBar</c> — the mana-<i>organ</i> wound track.</summary>
        ManaBar,

        /// <summary>Oracle <c>vis.textMana</c> — the magic-<i>budget</i> readout. A different pool from <see cref="ManaBar"/> on purpose.</summary>
        ManaText,

        /// <summary>Oracle <c>vis.xpBar</c> — experience progress.</summary>
        ExperienceBar,

        /// <summary>
        /// Equipped-armour integrity. <b>No Oracle HUD counterpart.</b> AS3 shows armour condition only
        /// on the PipBuck's right-hand monitor row 8 (<c>PipBuck.as:501-545</c>); there is no
        /// <c>armourBar</c> in <c>GUI.as</c>. Kept as a port element, placed with the stat cluster.
        /// </summary>
        ArmourBar,

        /// <summary>The armour readout. See <see cref="ArmourBar"/>.</summary>
        ArmourText,

        /// <summary>
        /// The weapon reload progress bar. <b>Not a HUD element in the Oracle</b>: it is
        /// <c>reloadBar</c> attached to the player's world sprite and positioned above the head
        /// (<c>UnitPlayer.as:338-340</c>, <c>:367</c> <c>reloadbar.y = -scY - 10</c>). The port projects
        /// it onto the player the same way — see <see cref="HudAnchorSource.WorldAnchored"/> and
        /// <c>WorldAnchoredHudElement</c>. The table row is a fallback only.
        /// </summary>
        ReloadIndicator,

        /// <summary>Oracle <c>vis.textItem</c> — the active quick-item readout.</summary>
        ItemReadout,

        /// <summary>Oracle <c>vis.vItem</c> — the active quick-item icon.</summary>
        ItemIcon,

        /// <summary>Oracle <c>vis.odBar</c> — the S.A.T.S. action-point bar.</summary>
        ActionPointsBar,

        /// <summary>Oracle <c>vis.visibility</c> — the 41-frame sneak/detection eye.</summary>
        SneakEye,

        /// <summary>Oracle <c>vis.eff0..eff11</c> — the 12-slot status-effect strip.</summary>
        StatusEffectsStrip,

        /// <summary>Oracle <c>vis.hpbarboss</c> — the top-centre boss health bar.</summary>
        BossHealthBar,

        /// <summary>Oracle <c>vis.hpPet</c> — the companion health bar.</summary>
        PetHealthBar,

        /// <summary>Oracle <c>celObj</c> — the world-anchored interaction prompt.</summary>
        InteractionPrompt,

        /// <summary>Oracle <c>vis.pr_bar</c> — the hold-action progress bar, world-anchored to its target.</summary>
        HoldBar,

        /// <summary>Oracle <c>mess</c> — the notification toast.</summary>
        Toast,

        /// <summary>Oracle <c>vis.info</c> — the right-aligned info log.</summary>
        InfoLog,

        /// <summary>Oracle <c>vis.dial</c> — the dialogue window.</summary>
        Dialogue,

        /// <summary>Oracle <c>vis.inform</c> — the terminal reader.</summary>
        TerminalReader,

        /// <summary>
        /// Oracle <c>vis.imp</c> — the one-time tutorial popup (<c>GUI.impMess</c>,
        /// <c>GUI.as:1905-1932</c>).
        ///
        /// <para><b>Was <c>KeyHint</c>, and that name was wrong.</b> <c>vis.imp</c> is never used for a
        /// key hint anywhere in the oracle: it is created hidden (<c>GUI.as:289</c>), filled and shown
        /// only by <c>impMess</c> (<c>:1924-1927</c>), and hidden again when the player presses
        /// something (<c>:2074</c>). The slot's anchor was right and its name described a use that does
        /// not exist.</para>
        /// </summary>
        ImportantMessage,
    }

    /// <summary>
    /// Where a table entry's value comes from. This is the field that keeps the port honest: a
    /// <see cref="PortChoice"/> is <b>not</b> a faithful position, it is a gap that has not been
    /// closed yet, and it must not be mistaken for one when someone later compares the HUD against
    /// the original.
    /// </summary>
    public enum HudAnchorSource
    {
        /// <summary>
        /// Read straight out of <c>GUI.resizeScreen</c> (<c>GUI.as:310-349</c>), which re-runs on every
        /// screen resize. These are exact and are the contract this whole file exists to carry.
        /// </summary>
        OracleResizeScreen,

        /// <summary>
        /// Set by some other Oracle method, in absolute screen pixels. Ported, but note the Oracle
        /// sets it on a <i>state change</i> rather than on resize, so the port has to re-apply it.
        /// </summary>
        OracleRelative,

        /// <summary>
        /// The Oracle never writes this position in code — it is the SWF symbol's own display-list
        /// placement inside <c>visualGUI</c> (4651), read out of the DefineSpriteTag matrices.
        ///
        /// <para>This category exists because <see cref="PortChoice"/>'s rationale ("the pipeline
        /// imports <c>visualGUI</c> as a flat PNG and cannot read coordinates from it") is only true of
        /// the <i>importer</i>, not of the file: the placements are ordinary
        /// <c>PlaceObject2</c> matrices in twips, and a symbol's children can be read straight out of
        /// them. A row tagged here is authored data with a cited twips value, so it must not be quoted
        /// as a guess — and must not be "tidied" toward a rounder number.</para>
        /// </summary>
        OracleAuthored,

        /// <summary>
        /// The Oracle <b>never sets this</b>, and the port has not read it out of the SWF either.
        /// The value below is the port's own and is a known gap — see
        /// <c>docs/GameInterface/06_IMPLEMENTATION_PLAN.md</c> Item I4.
        ///
        /// <para><b>No longer the only answer for a SWF-placed element.</b> This used to say the
        /// position "lives in the SWF symbol <c>visualGUI</c> (4651), which this pipeline imports as a
        /// flat PNG and cannot read coordinates from". The importer cannot, but the file can — see
        /// <see cref="OracleAuthored"/>, which is where the boss bar's row moved once its matrix was
        /// read. A row left here is one nobody has measured yet, not one that is unmeasurable.</para>
        /// </summary>
        PortChoice,

        /// <summary>
        /// The element is <b>not placed on the screen at all</b>: it is projected from a world point
        /// every frame, so its position is a property of the thing it describes rather than a corner of
        /// the canvas. The Oracle does this by re-projecting the element onto its target
        /// (<c>celobj</c> and <c>pr_bar</c>, <c>GUI.as:1461-1463</c>) or by parenting it to the object's
        /// own sprite (<c>reloadBar</c>, <c>UnitPlayer.as:338-340</c>).
        ///
        /// <para>The table row still exists — and is still the value the scaler would apply — so a
        /// missing <see cref="WorldAnchoredHudElement"/> degrades to a fixed position rather than to an
        /// unplaced element. But that row is a <b>fallback, not a ported position</b>: nothing should
        /// quote it as a citation, and the scaler is not asked to register these slots.</para>
        /// </summary>
        WorldAnchored,
    }

    /// <summary>
    /// One HUD element's placement, expressed the way uGUI wants it: a point on the parent rect that
    /// the element is pinned to, plus a pixel offset from that point.
    ///
    /// <para><b>Why a point and not just an anchor enum.</b> The Oracle mixes edges and centres in one
    /// table — <c>screenX - 20</c> is an edge, <c>screenX / 2</c> is a centre, <c>screenY - 50</c> is an
    /// edge on the other axis — so the natural representation is the fraction itself
    /// (<c>0</c>, <c>0.5</c>, <c>1</c>) rather than a fixed set of named corners. A table that can
    /// express <c>(0.5, 1)</c> needs no special case for the boss bar or the toast.</para>
    ///
    /// <para><b>Pivot equals the point.</b> Every entry pins the element by the same corner it is
    /// anchored to, which is what makes an offset read as "this far in from that edge". The one place
    /// this is deliberately different is the Oracle's own behaviour, not the port's: <c>odBar</c> is
    /// anchored bottom-right and grows leftward, so it must be pinned by its right edge.</para>
    /// </summary>
    public readonly struct HudAnchor
    {
        /// <summary>Fraction of the parent rect the element is pinned to, used for both anchorMin and anchorMax.</summary>
        public readonly Vector2 Point;

        /// <summary>The element's own pivot — the corner/centre that sits on <see cref="Point"/>.</summary>
        public readonly Vector2 Pivot;

        /// <summary>Offset from <see cref="Point"/>, in reference-resolution pixels (Y up).</summary>
        public readonly Vector2 Offset;

        public HudAnchor(Vector2 point, Vector2 offset)
            : this(point, point, offset)
        {
        }

        public HudAnchor(Vector2 point, Vector2 pivot, Vector2 offset)
        {
            Point = point;
            Pivot = pivot;
            Offset = offset;
        }

        /// <summary>
        /// Writes the anchor onto <paramref name="rect"/>. Deliberately does <b>not</b> touch
        /// <c>sizeDelta</c>: every element keeps the size it was built with, and a layout pass that
        /// resized things would fight whatever set them.
        /// </summary>
        public void Apply(RectTransform rect)
        {
            if (rect == null) return;

            rect.anchorMin = Point;
            rect.anchorMax = Point;
            rect.pivot = Pivot;
            rect.anchoredPosition = Offset;
        }

        public override string ToString()
        {
            return $"point=({Point.x:0.##},{Point.y:0.##}) pivot=({Pivot.x:0.##},{Pivot.y:0.##}) offset=({Offset.x:0.##},{Offset.y:0.##})";
        }
    }

    /// <summary>
    /// The HUD's placement contract — a direct port of <c>GUI.resizeScreen</c>
    /// (<c>…\pfe\scripts\fe\inter\GUI.as:310-349</c>) onto a <b>1200 × 800</b> virtual canvas.
    ///
    /// <para><b>The virtual resolution is the Oracle's, not a taste call.</b> <c>GUI.as:158-160</c>
    /// declares <c>screenX = 1200</c> / <c>screenY = 800</c>, and every offset in <c>resizeScreen</c> is
    /// measured against those. The camera's own reference is a different pair
    /// (<c>fe.inter.Camera.as:16-18</c>, 1280 × 800) — the UI canvas is a 1200-wide sheet centred over
    /// it, which is why the dialogue window computes <c>x = (screenX - 1200) / 2</c>.</para>
    ///
    /// <para><b>What this file is and is not.</b> It is the <i>contract</i>: one entry per HUD element,
    /// each tagged with where its number came from. It is not a builder — <see cref="HudLayoutScaler"/>
    /// applies it to live <see cref="RectTransform"/>s, and <c>HudBootstrapper</c> creates those. A
    /// layout table with no single owner is how a HUD ends up with three different ideas of where the
    /// bottom-left is.</para>
    ///
    /// <para><b>Y is flipped here, and that is the whole trap.</b> Flash puts <c>(0, 0)</c> at the
    /// top-left and grows Y downward, so <c>screenY - 20</c> is "20 up from the bottom". uGUI puts the
    /// origin at the pivot and grows Y upward, so the same edge is expressed as an anchor of
    /// <c>(x, 0)</c> with a positive offset. Every entry below is written in the uGUI convention; the
    /// Oracle expression it came from is quoted beside it so the flip can be checked rather than
    /// trusted.</para>
    /// </summary>
    public static class HudLayout
    {
        // ── The virtual canvas ────────────────────────────────────────────────

        /// <summary>Oracle <c>screenX</c> default (<c>GUI.as:158</c>).</summary>
        public const float ReferenceWidth = 1200f;

        /// <summary>Oracle <c>screenY</c> default (<c>GUI.as:160</c>).</summary>
        public const float ReferenceHeight = 800f;

        /// <summary>
        /// <c>CanvasScaler.matchWidthOrHeight</c>. 0.5 is the only value that does not privilege one
        /// axis: the Oracle's offsets are in absolute pixels on <i>both</i> axes, so a scaler matched
        /// entirely to width would stretch every vertical offset on a 16:10 or 21:9 display.
        /// </summary>
        public const float MatchWidthOrHeight = 0.5f;

        public static Vector2 ReferenceSize => new Vector2(ReferenceWidth, ReferenceHeight);

        // ── Dialogue window (GUI.as:336-345) ──────────────────────────────────

        /// <summary>The dialogue window's authored width; it is never scaled above 1 (<c>GUI.as:341-345</c>).</summary>
        public const float DialogueAuthoredWidth = 1200f;

        /// <summary>
        /// The dialogue window's vertical offset from the top edge — <b>zero</b>, because
        /// <c>resizeScreen</c> never writes <c>dial.y</c> (<c>GUI.as:336-345</c>) and the SWF places
        /// <c>dial</c> (4639) at <c>(0, 0)</c> inside <c>visualGUI</c> (4651). Named rather than inlined
        /// so the two places that write it — the anchor table and
        /// <see cref="HudLayoutScaler.ApplyScaledSpecials"/> — cannot drift, and so the zero reads as
        /// "authored, not unset".
        /// </summary>
        public const float DialogueTopOffset = 0f;

        /// <summary>
        /// Oracle: <c>dial.scaleX = dial.scaleY = screenX &lt; 1200 ? screenX / 1200 : 1</c>
        /// (<c>GUI.as:336-345</c>). The window <b>shrinks</b> below 1200 and never grows — it is
        /// centred at 1:1 on anything wider.
        ///
        /// <para><b><c>screenX</c> is the real stage width in pixels, not a canvas width.</b> The
        /// CanvasScaler's scale factor <c>s</c> maps canvas units to stage pixels, so a unit-scale
        /// 1200-unit rect is 1200·s px wide — the window must be scaled by
        /// <see cref="DialogueLocalScale"/> to actually occupy 1200 stage px.</para>
        /// </summary>
        public static float DialogueScale(float screenX)
        {
            return screenX < DialogueAuthoredWidth ? screenX / DialogueAuthoredWidth : 1f;
        }

        /// <summary>
        /// The dialogue window's uGUI <c>localScale</c> that makes it exactly
        /// <see cref="DialogueScale"/> × 1200 <b>stage pixels</b> wide: the Oracle's scale divided by
        /// the canvas scale factor (<c>GUI.as:336-345</c> measures in stage pixels; the HUD canvas
        /// is not 1:1 with them — see <see cref="DialogueScale"/>). A non-positive factor falls back
        /// to 1 rather than dividing by zero.
        /// </summary>
        public static float DialogueLocalScale(float screenWidthPx, float canvasScaleFactor)
        {
            float s = canvasScaleFactor > 0f ? canvasScaleFactor : 1f;
            return DialogueScale(screenWidthPx) / s;
        }

        // ── The dialogue plate's own geometry ─────────────────────────────────
        //
        // Every number below is read off the SWF, not eyeballed. The Oracle's dialogue is sprite 4639
        // (`dial`, GUI.as:242) and its four children are placed by explicit matrices
        // (assets.swf, DefineSpriteTag spriteId=4639):
        //
        //   child 4520  (the plate)   translateX=0      translateY=0
        //   child 4521  (`txt`)       translateX=4360   translateY=600
        //   child 4638  (`portret`)   translateX=640    translateY=640
        //   child 390   (`lmb`)       translateX=22891  translateY=3631  scaleX/Y=1.7427979
        //
        // Twips are 1/20 px, so those are (0,0), (218,30), (32,32) and (1144.55,181.55).
        //
        // The port drew a 1200x150 flat black plate with no border and a 24 px white, 24 px-inset
        // text — so it was 75 px short, had none of the authored frame, and set the body in a colour
        // and size the Oracle never uses. The constants below are what the SWF actually says.

        /// <summary>
        /// The dialogue plate's authored height.
        ///
        /// <para><b>225, not the 150 the port drew.</b> Plate shape <c>4520</c>'s <c>edgeBounds</c> are
        /// <c>24000 x 4480</c> twips = 1200 x 224 px of fill; its <c>shapeBounds</c> add the 1 px stroke
        /// on each side, giving <c>1201 x 225</c>. The port's plate was 75 px short, so a three-line
        /// dialogue overflowed it and the bottom edge sat in the wrong place.</para>
        /// </summary>
        public const float DialogueAuthoredHeight = 225f;

        /// <summary>Plate shape <c>4520</c>'s fill: <c>fillStyleType="0"</c>, RGBA(0, 0, 0, 255) —
        /// solid black, not the port's 0.78-alpha wash.</summary>
        public static readonly Color DialoguePlateFill = new Color(0f, 0f, 0f, 1f);

        /// <summary>
        /// The plate's border, <c>#33CC99</c> — the first <c>LINESTYLE2</c> on shape <c>4520</c>,
        /// RGBA(51, 204, 153, 255). This is the "specific border" the port never drew.
        /// </summary>
        public static readonly Color DialogueBorderColor = new Color(51f / 255f, 204f / 255f, 153f / 255f, 1f);

        /// <summary>The border's stroke width: <c>LINESTYLE2 width="20"</c> twips = 1 px.</summary>
        public const float DialogueBorderThickness = 1f;

        /// <summary>Child <c>txt</c> (4521) offset inside the plate — <c>translateX="4360"</c> twips.</summary>
        public const float DialogueTextLeft = 218f;

        /// <summary>Child <c>txt</c> (4521) offset — <c>translateY="600"</c> twips.</summary>
        public const float DialogueTextTop = 30f;

        /// <summary>Field 4521's <c>bounds</c> width: Xmin <c>-40</c> … Xmax <c>18839</c> = 18879 twips.</summary>
        public const float DialogueTextWidth = 943.95f;

        /// <summary>Field 4521's <c>bounds</c> height: Ymin <c>-40</c> … Ymax <c>3399</c> = 3439 twips.</summary>
        public const float DialogueTextHeight = 171.95f;

        /// <summary>The dialogue body's size — field 4521's <c>fontHeight="320"</c> twips = 16 px.
        /// The port used 24.</summary>
        public const int DialogueFontSize = 16;

        /// <summary>
        /// The dialogue body's colour, <c>#00FF99</c> — field 4521's <c>textColor</c>
        /// RGBA(0, 255, 153, 255), which its own <c>initialText</c> repeats as
        /// <c>color="#00ff99"</c>. The port used white.
        /// </summary>
        public static readonly Color DialogueTextColor = new Color(0f, 1f, 153f / 255f, 1f);

        /// <summary>
        /// Child <c>portret</c> (4638) offset — <c>translateX="640"</c> twips = 32 px. This is where the
        /// portrait <b>artwork</b> starts, not where the sprite's texture starts; see
        /// <see cref="DialoguePortraitCanvasLeft"/> for the difference.
        /// </summary>
        public const float DialoguePortraitLeft = 32f;

        /// <summary>Child <c>portret</c> (4638) offset — <c>translateY="640"</c> twips = 32 px.</summary>
        public const float DialoguePortraitTop = 32f;

        // ── The portrait frame's exported canvas ──────────────────────────────
        //
        // The importer writes sprite 4638's frames at the clip's OVERALL bounds, so every one of the 70
        // PNGs is 389 x 325 regardless of how much of it the frame actually uses. Measured, not guessed:
        // the union of all 70 frames' shape bounds is 389.65 x 325.44 px, and the opaque pixels of every
        // frame land in exactly one place — canvas x[115,275], y[20,180] (a 161 x 161 box).
        //
        // So canvas pixel (115, 20) is the sprite's own origin (0, 0). Placing the texture's top-left at
        // (32, 32) would therefore put the artwork 115 px right and 20 px below where the Oracle draws
        // it, which is why the placement subtracts the art offset instead.

        /// <summary>The exported portrait frame's texture size — 389 px wide. See the block above.</summary>
        public const float DialoguePortraitCanvasWidth = 389f;

        /// <summary>The exported portrait frame's texture size — 325 px tall.</summary>
        public const float DialoguePortraitCanvasHeight = 325f;

        /// <summary>
        /// Where the 161 x 161 portrait artwork sits inside the 389 x 325 exported canvas —
        /// canvas pixel 115 is the sprite's origin, so the art starts 115 px into the texture.
        /// </summary>
        public const float DialoguePortraitArtOffsetX = 115f;

        /// <summary>Canvas pixel 20 is the sprite's origin — the art starts 20 px down.</summary>
        public const float DialoguePortraitArtOffsetY = 20f;

        /// <summary>
        /// The portrait texture's top-left, in the dialogue plate's own coordinates.
        ///
        /// <para>Negative on x, which is correct and not a sign error: the Oracle's artwork sits at
        /// (32, 32) but its texture carries 115 px of transparent margin to the left of that, so the
        /// <i>texture</i> starts 83 px outside the plate. Nothing is clipped — the dialogue window has no
        /// mask, and the overhang is fully transparent.</para>
        /// </summary>
        public static Vector2 DialoguePortraitCanvasPosition()
        {
            return new Vector2(DialoguePortraitLeft - DialoguePortraitArtOffsetX,
                               DialoguePortraitTop - DialoguePortraitArtOffsetY);
        }

        /// <summary>As <see cref="DialoguePortraitCanvasPosition"/>, already flipped for uGUI's
        /// downward-negative Y.</summary>
        public static Vector2 DialoguePortraitCanvasLeftTopOffset()
        {
            Vector2 p = DialoguePortraitCanvasPosition();
            return new Vector2(p.x, -p.y);
        }

        /// <summary>Child <c>lmb</c> (390) offset — <c>translateX="22891"</c> twips = 1144.55 px.</summary>
        public const float DialogueKeyLeft = 1144.55f;

        /// <summary>Child <c>lmb</c> (390) offset — <c>translateY="3631"</c> twips = 181.55 px.</summary>
        public const float DialogueKeyTop = 181.55f;

        /// <summary>Child <c>lmb</c>'s placement scale — <c>scaleX="1.7427979"</c>, the only scaled
        /// child of the sprite. <c>GUI.as:1860-1867</c> plays/stops it as the "press to continue"
        /// indicator.</summary>
        public const float DialogueKeyScale = 1.7427979f;

        // ── 1.04 Graphic Update dialogue casing (DLC/pfeUI.swf sprite 4797) ──
        //
        // The 1.04 Graphic Update replaces the pre-1.04 flat 1200x225 plate with a 1712x332 PipBuck
        // casing (bitmap 5006 inside DefineShape4 4678). Measured directly from `DLC/pfeUI.swf`:
        //
        //   shape 4678   bounds x[-0.5..1711.5] y[-0.5..331.5], bitmap 5006 matrix translate (-0.5, -0.5)
        //   sprite 4797  depth 1  shape 4678 (`Bezel`)   translate (-224.5, -4.5)  scale (1, 1)
        //                depth 2  edit  4679 (`txt`)     translate (218.0, 39.0)   bounds 943.95 x 171.95
        //                depth 3  clip  4796 (`portret`) translate (32.0, 32.0)    scale (1, 1)
        //                depth 15 clip  548  (`lmb`)     translate (1121.55, 181.55) scale 1.7427979
        //
        // Bitmap (0, 0) therefore sits at (-224.5 - 0.5, -4.5 - 0.5) = (-225, -5) in `dial`-local
        // coordinates (Flash Y-down). Its 1192x200 inner black screen (PNG x[221..1412], y[29..228])
        // then lands at dial x[-4..1187], y[24..223], enclosing BOTH the portrait at (32, 32) on the
        // left pocket shelf and the text field at (218, 39) to its right, while the left mounting
        // bracket (PNG x[0..183]) and right cables (PNG x[1455..1712]) overhang symmetrically outside
        // the 1200-wide window rect. Placing the bezel at (0, 0) instead shifted the entire casing
        // 225 px to the right, leaving the portrait outside the black screen over the left bracket.

        /// <summary>1.04 bezel bitmap top-left X inside <c>dial</c> (sprite 4797): -224.5 + (-0.5).</summary>
        public const float DialogueBezelOffsetX = -225f;

        /// <summary>1.04 bezel bitmap top-left Y inside <c>dial</c> (Flash Y-down): -4.5 + (-0.5).</summary>
        public const float DialogueBezelOffsetY = -5f;

        /// <summary>1.04 bezel top-left offset in uGUI coordinates (top-left anchored, Y-up).</summary>
        public static Vector2 DialogueBezelLeftTopOffset() =>
            new Vector2(DialogueBezelOffsetX, -DialogueBezelOffsetY);

        /// <summary>1.04 <c>txt</c> (4679) top offset inside <c>dial</c> (sprite 4797) — 9 px lower
        /// than pre-1.04's 30 px so the first line clears the casing's top bezel lip.</summary>
        public const float DialogueBezelTextTop = 39f;

        /// <summary>1.04 <c>lmb</c> (548) left offset inside <c>dial</c> (sprite 4797) — 23 px further
        /// left than pre-1.04's 1144.55 so the indicator clears the curved right bezel.</summary>
        public const float DialogueBezelKeyLeft = 1121.55f;

        // ── Notification toast (GUI.as:325-335) ───────────────────────────────

        /// <summary>Oracle margin: <c>275</c> on each side (<c>GUI.as:325,328</c>).</summary>
        public const float ToastMargin = 275f;

        /// <summary>The toast's minimum authored width, <c>500</c> (<c>GUI.as:333</c>).</summary>
        public const float ToastMinWidth = 500f;

        /// <summary>
        /// Oracle: the toast is <c>screenX - 550</c> wide when that exceeds 500, and 500 wide
        /// otherwise; it is centred either way (<c>GUI.as:325-335</c>).
        /// </summary>
        public static float ToastWidth(float screenX)
        {
            float wide = screenX - ToastMargin * 2f;
            return wide > ToastMinWidth ? wide : ToastMinWidth;
        }

        // ── S.A.T.S. layer (GUI.as:322-323) ───────────────────────────────────

        /// <summary>
        /// Oracle: <c>vis.sats.scaleX = screenX / 100; vis.sats.scaleY = screenY / 100</c>
        /// (<c>GUI.as:322-323</c>). The S.A.T.S. overlay is authored at 100 × 100 and stretched to the
        /// whole screen — it is a scale, not an anchor, which is why it is not in the table.
        /// </summary>
        public static Vector2 SatsScale(float screenX, float screenY)
        {
            return new Vector2(screenX / 100f, screenY / 100f);
        }

        // ── Important-message popup (GUI.as:347-348) ──────────────────────────

        /// <summary>Oracle: <c>imp.y = round(screenY / 2 - 50)</c> (<c>GUI.as:348</c>) — 50 px below centre.</summary>
        public const float ImportantMessageCentreOffsetY = -50f;

        // ── Boss health bar (hpbarboss, sprite 4360) ──────────────────────────

        /// <summary>
        /// The boss bar's top edge: <b>64.75 px</b> below the top of the screen.
        ///
        /// <para><b>Where 64.75 comes from, and why it is not a taste value.</b> <c>resizeScreen</c>
        /// writes <c>hpbarboss.x</c> and nothing else (<c>GUI.as:324</c>), so the vertical position is
        /// whatever the SWF placed. Read out of the DefineSpriteTag for <c>visualGUI</c> (4651):
        /// <c>hpbarboss</c> (4360) sits at <c>translateX = 12002</c>, <c>translateY = 1365</c> twips,
        /// i.e. (600.1, 68.25) px — x agrees with <c>screenX / 2</c> on the 1200-wide sheet, which is
        /// the cross-check that the sheet's origin really is the screen's top-left. The bar's own frame
        /// (shape 4359) spans <c>-70..190</c> twips about that anchor, so its top edge is
        /// <c>68.25 - 3.5 = 64.75</c>.</para>
        ///
        /// <para>The owner's screenshot of the running game agrees within a couple of pixels: the
        /// frame's top row measured at 41 px of a 0.671-scaled capture, i.e. ≈61 stage px — JPEG blur
        /// and the 1 px stroke account for the difference. It is <b>not</b> the 20 px the port used to
        /// draw it at.</para>
        /// </summary>
        public const float BossBarTopOffset = 64.75f;

        // ── The anchor table ──────────────────────────────────────────────────

        // Edge/corner shorthands. Written out rather than as magic Vector2s so the intent of each row
        // is readable without decoding two numbers.
        private static readonly Vector2 BottomLeft = new Vector2(0f, 0f);
        private static readonly Vector2 BottomRight = new Vector2(1f, 0f);
        private static readonly Vector2 TopLeft = new Vector2(0f, 1f);
        private static readonly Vector2 TopRight = new Vector2(1f, 1f);
        private static readonly Vector2 TopCentre = new Vector2(0.5f, 1f);
        private static readonly Vector2 BottomCentre = new Vector2(0.5f, 0f);
        private static readonly Vector2 Centre = new Vector2(0.5f, 0.5f);

        // The weapon block's x is dynamic in the Oracle: `vis.textWeapon.x = 20 + weapon.textWidth`
        // (GUI.as:863) slides the block right as the weapon's display name grows. Only the baseline is
        // a constant, and the sliding belongs to whatever view renders the name — not here, because a
        // layout pass that re-ran on resize would undo it.
        private const float WeaponBlockInsetX = 20f;

        /// <summary>
        /// The Oracle's own HUD offsets, in the port's Y-up convention. Read the two comments on each
        /// row together: the first is the Oracle expression, the second is why it lands where it does.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<HudSlot, HudAnchor> Table =
            new System.Collections.Generic.Dictionary<HudSlot, HudAnchor>
            {
                // ── Set by GUI.resizeScreen (exact) ───────────────────────────

                // GUI.as:314 `vis.textWeapon.y = screenY - 20` — 20 px up from the bottom edge.
                // GUI.as:863 is the dynamic x; the constant part is 20.
                { HudSlot.WeaponBlock, new HudAnchor(BottomLeft, new Vector2(WeaponBlockInsetX, 20f)) },

                // GUI.as:316-317 `odBar.x = screenX - 10; odBar.y = screenY - 10` — pinned by its
                // right edge so the bar drains leftward, which is how the Oracle masks it.
                { HudSlot.ActionPointsBar, new HudAnchor(BottomRight, new Vector2(-10f, 10f)) },

                // GUI.as:318-319 `visibility.x = screenX - 10; visibility.y = screenY - 50`.
                // NOTE: this is only the pre-first-frame default. setVisibility re-anchors the eye to
                // the player's head every frame via cam.setKoord (GUI.as:981) — see HudSlot.SneakEye
                // and docs/GameInterface/07_VERIFICATION_AND_QUIRKS.md §2.4.
                { HudSlot.SneakEye, new HudAnchor(BottomRight, new Vector2(-10f, 50f)) },

                // GUI.as:324 `hpbarboss.x = screenX / 2` — horizontally centred. The Oracle never
                // writes its y either, but that does not make the y unknown: it is the SWF's own
                // placement of `hpbarboss` (4360) inside `visualGUI` (4651), translateY = 1365 twips
                // = 68.25 px, less the 3.5 px the frame (4359) hangs above that point. See
                // BossBarTopOffset, and SourceFor(BossHealthBar) for why the row is no longer tagged
                // PortChoice.
                { HudSlot.BossHealthBar, new HudAnchor(TopCentre, new Vector2(0f, -BossBarTopOffset)) },

                // GUI.as:326-335 — the toast is centred with a 275 px side margin, clamped to a
                // 500 px minimum width. The x/y below is the centred anchor; the width is ToastWidth().
                { HudSlot.Toast, new HudAnchor(TopCentre, new Vector2(0f, -20f)) },

                // GUI.as:339,344 `dial.x = (screenX - 1200) / 2` — the inset of the window's LEFT
                // edge from the stage's left edge, i.e. equal margins on both sides: the window is
                // CENTRED on the stage. A pivot-centred uGUI anchor already centres it, so this
                // row's x offset is 0 — the Oracle's value must NOT be added on top of the anchor
                // (that double-counts the centring and shoves the frame right by (screenX-1200)/2).
                // The shrink-below-1200 scale is a localScale, not an anchor: see
                // HudLayoutScaler.ApplyScaledSpecials.
                //
                // **Its Y is not set by resizeScreen, and that is the whole point.** `resizeScreen`
                // writes `dial.x` and the scale and never touches `dial.y` (GUI.as:336-345), so the
                // vertical position is the SWF's own placement — and `visualGUI` (sprite 4651) places
                // `dial` (4639) at exactly (0, 0) (read out of assets.swf: depth 424, translateX=0,
                // translateY=0). The window's top edge is the screen's top edge.
                //
                // This row used to be `Centre`, which put the plate at the vertical middle of the
                // canvas — the reported "text in the middle rather than in the top". Measured against
                // the owner's screenshots: the real game has the plate top at y≈16 of an 808-tall
                // capture of a 1280x800 window (i.e. y=0 in canvas space, with the window frame), and
                // the port had it at y 231..464 of 729, i.e. centred. The authored (218, 30) text
                // offset inside the plate was already right — only the plate itself was misplaced.
                { HudSlot.Dialogue, new HudAnchor(TopCentre, new Vector2(0f, DialogueTopOffset)) },

                // GUI.as:346 `inform.x = round(screenX / 2)` — centred.
                { HudSlot.TerminalReader, new HudAnchor(Centre, Vector2.zero) },

                // GUI.as:347-348 `imp.x = round(screenX / 2); imp.y = round(screenY / 2 - 50)`.
                { HudSlot.ImportantMessage, new HudAnchor(Centre, new Vector2(0f, ImportantMessageCentreOffsetY)) },

                // GUI.as:315 `vis.info.x = screenX - 20` — right edge. Its y is not set; the inset is
                // this port's. See SourceFor(InfoLog).
                { HudSlot.InfoLog, new HudAnchor(TopRight, new Vector2(-20f, -20f)) },

                // ── Set elsewhere in the Oracle, in absolute pixels ───────────

                // GUI.as:1068,1073 `vis.textItem.y = 58` (or 88 while the pet bar is visible).
                // GUI.as:1067,1072 `vitem.y = 70` (or 100). Both are absolute top-left Y, i.e. measured
                // DOWN from the top edge. The x of neither is set anywhere in the Oracle.
                { HudSlot.ItemReadout, new HudAnchor(TopLeft, new Vector2(20f, -58f)) },
                { HudSlot.ItemIcon, new HudAnchor(TopLeft, new Vector2(20f, -70f)) },

                // GUI.as:1077,1081 `textMana.y = textItem.y + 35` when the item icon is visible, else
                // `= textItem.y`. The +35 form is the common case; see HudLayout.ApplyRelative.
                { HudSlot.ManaText, new HudAnchor(TopLeft, new Vector2(20f, -93f)) },

                // ── Authored inside `visualGUI` (4651) ───────────────────────
                //
                // These were tagged PortChoice, with the rationale that the importer writes
                // `visualGUI` out as one flat PNG and cannot read placements from it. The *importer*
                // cannot; the file can. The numbers below are the symbol's own PlaceObject2 matrices
                // in twips, read with `.workbuddy-ai/tools/swf_sprite_layout.py assets.swf 4651`:
                //
                //   hpBar     (9489)  t=(4.35, 6.00)   scale 2.2895
                //   hp        (9745)  t=(6.50, 10.75)
                //   manaBar   (28177) t=(4.00, 34.60)  scale 1.1478
                //   xpBar     (30481) t=(3.80, 1.00)   scale (2.2999, 1.0)
                //   eff0..11  (26385) t=(288 + 34i, 18)
                //
                // The old guesses put the health bar at x=20 and the strip in the top-RIGHT corner;
                // the real strip starts at x=288 — to the right of the bar, on the left half of the
                // screen — which is why the owner's screenshot shows icons beside the health bar
                // rather than in a corner.

                { HudSlot.ExperienceBar, new HudAnchor(TopLeft, new Vector2(3.8f, -1f)) },
                { HudSlot.HealthBar, new HudAnchor(TopLeft, new Vector2(4.35f, -6f)) },

                // The readout is centred *inside* the bar (the Oracle places the field at 6.5, 10.75
                // and the field's own width carries the centring — see `hp` = 9745).
                { HudSlot.HealthText, new HudAnchor(TopLeft, new Vector2(6.5f, -6f)) },

                // GUI.as:1000 draws the ORGAN here, not the budget — see HudSlot.ManaBar.
                { HudSlot.ManaBar, new HudAnchor(TopLeft, new Vector2(4f, -34.6f)) },

                // The strip's own width is 12 x 34 = 408; the first slot's left edge is 288.
                { HudSlot.StatusEffectsStrip, new HudAnchor(TopLeft, new Vector2(288f, -18f)) },

                // ── Port choices ─────────────────────────────────────────────
                //
                // The armour bar has no Oracle counterpart at all (see HudSlot.ArmourBar), so it is
                // placed in the gap the Oracle's own cluster leaves: directly under the mana bar.

                { HudSlot.ArmourBar, new HudAnchor(TopLeft, new Vector2(4f, -46f)) },
                { HudSlot.ArmourText, new HudAnchor(TopLeft, new Vector2(260f, -47f)) },
                { HudSlot.PetHealthBar, new HudAnchor(TopLeft, new Vector2(20f, -80f)) },

                // FALLBACK ONLY. In the Oracle this bar is a child of the player's own world sprite,
                // not a HUD element at all (`UnitPlayer.as:338-340`, `reloadbar.y = -scY - 10` at
                // `:367`), and the port now projects it the same way — see HudSlot.ReloadIndicator and
                // WorldAnchoredHudElement. The scaler does not register this slot; the value below is
                // what an element with no world anchor would fall back to.
                { HudSlot.ReloadIndicator, new HudAnchor(BottomLeft, new Vector2(20f, 56f)) },

                // FALLBACK ONLY, both rows. In the Oracle these two are re-projected onto the target
                // every frame — `cam.setKoord(this.celobj, …)` (GUI.as:1461) and
                // `cam.setKoord(this.pr_bar, …)` (GUI.as:1302), with `pr_bar` then riding the prompt
                // (`celobj.y = pr_bar.y = cam.screenY - 40 - celobj.height`, :1463). The port projects
                // them the same way (WorldAnchoredHudElement); the scaler does not register either slot.
                { HudSlot.InteractionPrompt, new HudAnchor(Centre, Vector2.zero) },
                { HudSlot.HoldBar, new HudAnchor(BottomCentre, new Vector2(0f, 96f)) },
            };

        /// <summary>
        /// Where the anchor for <paramref name="slot"/> came from. Every <see cref="HudAnchorSource.PortChoice"/>
        /// is an open gap, not a ported value — see the table's trailing block.
        /// </summary>
        public static HudAnchorSource SourceFor(HudSlot slot)
        {
            switch (slot)
            {
                case HudSlot.WeaponBlock:
                case HudSlot.ActionPointsBar:
                case HudSlot.SneakEye:
                case HudSlot.Dialogue:
                case HudSlot.TerminalReader:
                case HudSlot.ImportantMessage:
                    return HudAnchorSource.OracleResizeScreen;

                // The Oracle sets these, but in another method and on a state change rather than on
                // resize — so a port must re-apply them, and their x is still its own.
                case HudSlot.ItemReadout:
                case HudSlot.ItemIcon:
                case HudSlot.ManaText:
                    return HudAnchorSource.OracleRelative;

                // These three are not screen elements at all — they are projected from a world point
                // every frame (see HudAnchorSource.WorldAnchored). Their table rows still exist as a
                // fallback, but the scaler is not asked to register them.
                case HudSlot.ReloadIndicator:
                case HudSlot.HoldBar:
                case HudSlot.InteractionPrompt:
                    return HudAnchorSource.WorldAnchored;

                // Both halves are authored: x from resizeScreen, y from the symbol's own matrix inside
                // visualGUI. Neither is a guess, which is why this is not with the rows below.
                case HudSlot.BossHealthBar:
                    return HudAnchorSource.OracleAuthored;

                // The stat cluster and the effect strip. The Oracle never writes these in
                // `resizeScreen` — their positions are the symbol's own placements inside
                // `visualGUI` (4651), read out of the SWF's PlaceObject2 matrices. Authored data with a
                // cited twips value, so it must not be quoted as a guess (see HudAnchorSource).
                case HudSlot.HealthBar:
                case HudSlot.HealthText:
                case HudSlot.ManaBar:
                case HudSlot.ExperienceBar:
                case HudSlot.StatusEffectsStrip:
                    return HudAnchorSource.OracleAuthored;

                // Horizontally centred by the Oracle, vertically not set. Classified as a port choice
                // rather than as Oracle-set because half the anchor is invented and half is not, and a
                // "mostly ported" tag is how an invented value gets quoted as a citation.
                case HudSlot.Toast:
                case HudSlot.InfoLog:
                default:
                    return HudAnchorSource.PortChoice;
            }
        }

        /// <summary>
        /// The anchor for <paramref name="slot"/>. Falls back to the centred anchor for a slot that has
        /// no row — every slot does today, and the fallback exists so a new enum member cannot throw
        /// out of a layout pass during a resize.
        /// </summary>
        public static HudAnchor AnchorFor(HudSlot slot)
        {
            return Table.TryGetValue(slot, out HudAnchor anchor)
                ? anchor
                : new HudAnchor(Centre, Vector2.zero);
        }

        /// <summary>Applies <paramref name="slot"/>'s anchor to a live rect. Null-tolerant.</summary>
        public static void Apply(HudSlot slot, RectTransform rect)
        {
            AnchorFor(slot).Apply(rect);
        }

        /// <summary>True when the slot has a row in the table.</summary>
        public static bool HasAnchor(HudSlot slot)
        {
            return Table.ContainsKey(slot);
        }

        /// <summary>
        /// The Oracle's <c>setOtstup</c> (<c>GUI.as:1063-1083</c>) as a pure function: the quick-item
        /// readout, its icon and the mana line all shift down by 30 px while the pet bar is on screen,
        /// and the mana line sits 35 px below the item readout only when the item icon is visible.
        ///
        /// <para>Separate from <see cref="AnchorFor(HudSlot)"/> because it is <i>state-dependent</i>
        /// placement: the table's rows are the resting positions and this is the adjustment. Folding it
        /// into the table would mean two rows for one element and no way to express "which is active".</para>
        ///
        /// <para><b>Signs.</b> Flash grows Y downward, so <c>y = 58 + 30</c> is 30 px <i>lower</i> on
        /// screen — which in this file's Y-up, top-anchored convention is a <i>more negative</i> offset.
        /// Hence the <c>-30</c> below, and the <c>+35</c> that brings the mana line back up to the item
        /// readout's own row when the icon is hidden.</para>
        /// </summary>
        public static HudAnchor AnchorFor(HudSlot slot, bool petBarVisible, bool itemIconVisible)
        {
            HudAnchor anchor = AnchorFor(slot);

            // Only the three elements setOtstup touches move. Guarded rather than applied to whatever
            // slot the caller passes, because a blanket shift would silently drag every other element
            // 30 px down the moment a pet exists.
            bool shiftedByOtstup = slot == HudSlot.ItemReadout
                                   || slot == HudSlot.ItemIcon
                                   || slot == HudSlot.ManaText;

            if (!shiftedByOtstup)
            {
                return anchor;
            }

            // textMana rides below textItem only while the item icon is showing (GUI.as:1077,1081).
            if (slot == HudSlot.ManaText && !itemIconVisible)
            {
                anchor = Shift(anchor, 0f, 35f);
            }

            if (petBarVisible)
            {
                anchor = Shift(anchor, 0f, -30f);
            }

            return anchor;
        }

        /// <summary>Applies the state-dependent anchor from <see cref="AnchorFor(HudSlot,bool,bool)"/>.</summary>
        public static void ApplyRelative(HudSlot slot, RectTransform rect, bool petBarVisible, bool itemIconVisible)
        {
            AnchorFor(slot, petBarVisible, itemIconVisible).Apply(rect);
        }

        private static HudAnchor Shift(HudAnchor anchor, float dx, float dy)
        {
            return new HudAnchor(anchor.Point, anchor.Pivot,
                new Vector2(anchor.Offset.x + dx, anchor.Offset.y + dy));
        }
    }
}
