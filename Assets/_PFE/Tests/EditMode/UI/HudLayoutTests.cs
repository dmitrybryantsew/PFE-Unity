using System.Collections.Generic;
using NUnit.Framework;
using PFE.UI.HUD;
using UnityEngine;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins <see cref="HudLayout"/> — the port of <c>GUI.resizeScreen</c>
    /// (<c>…\pfe\scripts\fe\inter\GUI.as:310-349</c>) — and the one thing the offline probe cannot
    /// reach: that <see cref="HudAnchor.Apply"/> produces the placement it claims on a real
    /// <see cref="RectTransform"/>.
    ///
    /// <para><b>Why the table needs pinning at all.</b> Every number in it is a pixel offset on a
    /// 1200 × 800 sheet, and the Oracle's Y grows <i>down</i> while uGUI's grows <i>up</i>. A sign error
    /// does not throw, does not log, and does not look obviously wrong — the bar is simply 20 px on the
    /// wrong side of the screen. There is nothing to notice it, which is exactly the class of defect
    /// this fixture exists to make loud.</para>
    ///
    /// <para><b>What is deliberately NOT asserted.</b> The Oracle never sets the position of
    /// <c>hpBar</c>, <c>manaBar</c>, <c>xpBar</c> or the effect strip — those live in the SWF symbol
    /// <c>visualGUI</c>, which the importer writes out as a flat PNG. Their rows are tagged
    /// <see cref="HudAnchorSource.PortChoice"/> and only their <i>provenance</i> is asserted here, not
    /// their value: a test that pinned an invented number would launder it into evidence.</para>
    /// </summary>
    [TestFixture]
    public class HudLayoutTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _created)
            {
                if (go != null) Object.DestroyImmediate(go);
            }
            _created.Clear();
        }

        private RectTransform MakeRect(string name, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            _created.Add(go);
            var rect = (RectTransform)go.transform;
            rect.sizeDelta = size;
            return rect;
        }

        // ── The virtual canvas ────────────────────────────────────────────────

        [Test]
        public void ReferenceResolution_IsTheOracles1200x800()
        {
            // GUI.as:158 `screenX = 1200`; GUI.as:160 `screenY = 800`.
            Assert.AreEqual(1200f, HudLayout.ReferenceWidth, "screenX");
            Assert.AreEqual(800f, HudLayout.ReferenceHeight, "screenY");
            Assert.AreEqual(0.5f, HudLayout.MatchWidthOrHeight, 0.0001f,
                "match 0.5 is the only value that does not privilege one axis.");
        }

        // ── Rows taken straight from resizeScreen ─────────────────────────────

        [Test]
        public void WeaponBlock_IsPinnedToTheBottomLeft()
        {
            // GUI.as:314 `vis.textWeapon.y = screenY - 20` -> 20 px up from the bottom edge. The
            // constant part of x is 20 (GUI.as:863 is the dynamic `20 + weapon.textWidth`).
            HudAnchor a = HudLayout.AnchorFor(HudSlot.WeaponBlock);

            Assert.AreEqual(new Vector2(0f, 0f), a.Point, "bottom-left");
            Assert.AreEqual(20f, a.Offset.x, 0.0001f, "x inset");
            Assert.AreEqual(20f, a.Offset.y, 0.0001f,
                "20 px UP from the bottom — the Oracle writes screenY - 20 in a Y-down space.");
        }

        [Test]
        public void ActionPointsBar_IsPinnedToTheBottomRight()
        {
            // GUI.as:316-317 `odBar.x = screenX - 10; odBar.y = screenY - 10`.
            HudAnchor a = HudLayout.AnchorFor(HudSlot.ActionPointsBar);

            Assert.AreEqual(new Vector2(1f, 0f), a.Point, "bottom-right");
            Assert.AreEqual(new Vector2(1f, 0f), a.Pivot, "pinned by its right edge so it drains leftward");
            Assert.AreEqual(-10f, a.Offset.x, 0.0001f);
            Assert.AreEqual(10f, a.Offset.y, 0.0001f, "10 px up, not 10 px down");
        }

        [Test]
        public void SneakEye_HasTheResizeScreenDefault()
        {
            // GUI.as:318-319 `visibility.x = screenX - 10; visibility.y = screenY - 50`. Only the
            // pre-first-frame default: setVisibility re-anchors it to the player's head every frame
            // (GUI.as:981).
            HudAnchor a = HudLayout.AnchorFor(HudSlot.SneakEye);

            Assert.AreEqual(new Vector2(1f, 0f), a.Point);
            Assert.AreEqual(-10f, a.Offset.x, 0.0001f);
            Assert.AreEqual(50f, a.Offset.y, 0.0001f);
        }

        [Test]
        public void ImportantMessage_IsFiftyBelowCentre()
        {
            // GUI.as:347-348 `imp.x = round(screenX / 2); imp.y = round(screenY / 2 - 50)`.
            // `vis.imp` is the one-time tutorial popup (GUI.impMess), not a key hint — see the slot.
            HudAnchor a = HudLayout.AnchorFor(HudSlot.ImportantMessage);

            Assert.AreEqual(new Vector2(0.5f, 0.5f), a.Point);
            Assert.AreEqual(HudLayout.ImportantMessageCentreOffsetY, a.Offset.y, 0.0001f);
            Assert.AreEqual(-50f, a.Offset.y, 0.0001f);
        }

        // ── Rows the Oracle sets in absolute pixels ───────────────────────────

        [Test]
        public void ItemReadout_IsFiftyEightDownFromTheTop()
        {
            // GUI.as:1068,1073 `vis.textItem.y = 58` — absolute, measured DOWN from the top edge.
            HudAnchor a = HudLayout.AnchorFor(HudSlot.ItemReadout);

            Assert.AreEqual(new Vector2(0f, 1f), a.Point, "top-left");
            Assert.AreEqual(-58f, a.Offset.y, 0.0001f,
                "58 down in a Y-down space is -58 in a Y-up, top-anchored one.");
        }

        // ── Apply ─────────────────────────────────────────────────────────────

        [Test]
        public void Apply_PinsTheRectByTheCornerItAnchorsTo()
        {
            RectTransform rect = MakeRect("Weapon Block", new Vector2(220f, 32f));

            HudLayout.Apply(HudSlot.WeaponBlock, rect);

            Assert.AreEqual(new Vector2(0f, 0f), rect.anchorMin);
            Assert.AreEqual(new Vector2(0f, 0f), rect.anchorMax);
            Assert.AreEqual(new Vector2(0f, 0f), rect.pivot);
            Assert.AreEqual(new Vector2(20f, 20f), rect.anchoredPosition);
        }

        [Test]
        public void Apply_DoesNotTouchSizeDelta()
        {
            // A layout pass that resized things would fight whatever built them. The bar's 320x24 is
            // the bootstrapper's; the scaler owns only position.
            RectTransform rect = MakeRect("Health Bar", new Vector2(320f, 24f));

            HudLayout.Apply(HudSlot.HealthBar, rect);

            Assert.AreEqual(new Vector2(320f, 24f), rect.sizeDelta,
                "placement must not resize the element it places.");
        }

        [Test]
        public void Apply_IsIdempotent()
        {
            RectTransform rect = MakeRect("Ammo Counter", new Vector2(220f, 32f));

            HudLayout.Apply(HudSlot.WeaponBlock, rect);
            Vector2 first = rect.anchoredPosition;
            HudLayout.Apply(HudSlot.WeaponBlock, rect);

            Assert.AreEqual(first, rect.anchoredPosition, "re-applying the same anchor must not drift it.");
        }

        [Test]
        public void Apply_NullRect_DoesNotThrow()
        {
            // The scaler can be asked to lay out a rect that was destroyed with its page.
            Assert.DoesNotThrow(() => HudLayout.Apply(HudSlot.HealthBar, null));
        }

        // ── The scaler ────────────────────────────────────────────────────────

        [Test]
        public void Scaler_Register_PlacesImmediatelyAndDoesNotStackDuplicates()
        {
            var scalerGo = new GameObject("HUD Canvas", typeof(RectTransform));
            _created.Add(scalerGo);
            var scaler = scalerGo.AddComponent<HudLayoutScaler>();

            RectTransform first = MakeRect("Ammo Counter", new Vector2(220f, 32f));
            RectTransform second = MakeRect("Ammo Counter (rebuilt)", new Vector2(220f, 32f));

            scaler.Register(HudSlot.WeaponBlock, first);
            Assert.AreEqual(new Vector2(20f, 20f), first.anchoredPosition,
                "Register must place the rect, not merely remember it.");

            scaler.Register(HudSlot.WeaponBlock, second);
            Assert.AreEqual(1, scaler.RegisteredCount, "a rebuilt element must replace, not stack.");
            Assert.AreEqual(new Vector2(20f, 20f), second.anchoredPosition);
        }

        [Test]
        public void Scaler_ApplyAll_RePlacesEveryRegisteredRect()
        {
            // This is the resize path: OnRectTransformDimensionsChange calls ApplyAll, so a rect that
            // something else moved must be put back.
            var scalerGo = new GameObject("HUD Canvas", typeof(RectTransform));
            _created.Add(scalerGo);
            var scaler = scalerGo.AddComponent<HudLayoutScaler>();

            RectTransform health = MakeRect("Health Bar", new Vector2(320f, 24f));
            RectTransform ammo = MakeRect("Ammo Counter", new Vector2(220f, 32f));
            scaler.Register(HudSlot.HealthBar, health);
            scaler.Register(HudSlot.WeaponBlock, ammo);

            health.anchoredPosition = new Vector2(9999f, 9999f);
            ammo.anchorMin = ammo.anchorMax = new Vector2(0.5f, 0.5f);

            scaler.ApplyAll();

            Assert.AreEqual(HudLayout.AnchorFor(HudSlot.HealthBar).Offset, health.anchoredPosition);
            Assert.AreEqual(HudLayout.AnchorFor(HudSlot.WeaponBlock).Point, ammo.anchorMin);
        }

        [Test]
        public void Scaler_ApplyAll_SkipsDestroyedRects()
        {
            var scalerGo = new GameObject("HUD Canvas", typeof(RectTransform));
            _created.Add(scalerGo);
            var scaler = scalerGo.AddComponent<HudLayoutScaler>();

            RectTransform doomed = MakeRect("Hold Bar", new Vector2(240f, 14f));
            scaler.Register(HudSlot.HoldBar, doomed);

            Object.DestroyImmediate(doomed.gameObject);

            Assert.DoesNotThrow(() => scaler.ApplyAll(),
                "a scene teardown must not throw out of a layout pass.");
        }

        [Test]
        public void Scaler_Register_NullRect_IsIgnored()
        {
            var scalerGo = new GameObject("HUD Canvas", typeof(RectTransform));
            _created.Add(scalerGo);
            var scaler = scalerGo.AddComponent<HudLayoutScaler>();

            Assert.DoesNotThrow(() => scaler.Register(HudSlot.HealthBar, null));
            Assert.AreEqual(0, scaler.RegisteredCount);
        }

        [Test]
        public void Scaler_DialogueWindow_StaysCentredOnAnyCanvasWidth()
        {
            // The regression gate for the "interface frame drifted right" report: whatever the
            // canvas size, the dialogue window's pivot-centred anchor keeps it centred — the old
            // code added (width - 1200) / 2 on top of the centred anchor and shoved the window
            // right by that whole amount.
            var scalerGo = new GameObject("HUD Canvas", typeof(RectTransform));
            _created.Add(scalerGo);
            var scaler = scalerGo.AddComponent<HudLayoutScaler>();
            ((RectTransform)scalerGo.transform).sizeDelta = new Vector2(1416f, 682f);

            RectTransform window = MakeRect("Script Dialogue", new Vector2(1200f, 225f));
            scaler.Register(HudSlot.Dialogue, window);
            scaler.DialogueWindow = window;

            scaler.ApplyAll();

            Assert.AreEqual(0f, window.anchoredPosition.x, 0.0001f,
                "centred anchor, zero offset — no drift at any canvas width");
            Assert.AreEqual(0f, window.anchoredPosition.y, 0.0001f,
                "top edge pinned to the canvas top");
            // No Canvas component in this harness, so the scale-factor fallback is 1 and a
            // 1416-unit-wide canvas (wider than the authored 1200) keeps the Oracle's unit scale.
            Assert.AreEqual(1f, window.localScale.x, 0.0001f);
        }

        // ── The pure resizeScreen helpers ─────────────────────────────────────

        [Test]
        public void ToastWidth_ClampsAtFiveHundred()
        {
            // GUI.as:325-335: width = screenX - 550 when that exceeds 500, else 500.
            Assert.AreEqual(650f, HudLayout.ToastWidth(1200f), 0.0001f);
            Assert.AreEqual(500f, HudLayout.ToastWidth(1050f), 0.0001f, "500 is not > 500");
            Assert.AreEqual(500f, HudLayout.ToastWidth(800f), 0.0001f);
            Assert.AreEqual(1370f, HudLayout.ToastWidth(1920f), 0.0001f);
        }

        [Test]
        public void DialogueScale_ShrinksBelow1200AndNeverGrows()
        {
            // GUI.as:336-345.
            Assert.AreEqual(1000f / 1200f, HudLayout.DialogueScale(1000f), 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueScale(1200f), 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueScale(2560f), 0.0001f);
        }

        [Test]
        public void DialogueWindow_IsPinnedToTheTopEdge_NotCentred()
        {
            // `resizeScreen` writes `dial.x` and the scale and never `dial.y` (GUI.as:336-345), so the
            // vertical position is the SWF's own placement: `visualGUI` (sprite 4651) places `dial`
            // (4639) at exactly (0, 0) — depth 424, translateX=0, translateY=0 in assets.swf.
            //
            // This slot was `Centre`, which put the plate at the vertical middle of the canvas. That is
            // the owner's report ("text in the middle rather than in the top"), and it is measurable:
            // the plate's green border sat at y 231..464 of a 729-tall capture, i.e. centred, while the
            // real game has the text at y≈46 of an 808-tall capture of a 1280x800 window — the authored
            // 30 px text inset plus a plate top of 0.
            HudAnchor anchor = HudLayout.AnchorFor(HudSlot.Dialogue);

            Assert.AreEqual(new Vector2(0.5f, 1f), anchor.Point,
                "top edge, horizontally centred — the Oracle only ever writes dial.x");
            Assert.AreEqual(anchor.Point, anchor.Pivot,
                "pivot == anchor point, so Offset.y is measured from the screen's top edge");
            Assert.AreEqual(0f, anchor.Offset.y, 0.0001f,
                "0 is the authored `dial.y`; a negative offset insets the plate and a positive one pushes it off-screen");
            Assert.AreEqual(0f, HudLayout.DialogueTopOffset, 0.0001f,
                "the constant the scaler writes must agree with the table");
        }

        [Test]
        public void DialogueWindow_IsHorizontallyCentred_ZeroXOffset()
        {
            // GUI.as:339,344 `dial.x = (screenX - 1200) / 2` is the inset of the window's LEFT edge
            // from the stage's left edge — equal margins on both sides, i.e. the 1200-wide window is
            // CENTRED on the stage. A pivot-centred uGUI anchor already centres it, so the row's x
            // offset must be 0: adding the Oracle's value on top of the centred anchor double-counts
            // the centring and shoves the frame right by (screenX - 1200) / 2 — the reported
            // "interface frame drifted right".
            HudAnchor anchor = HudLayout.AnchorFor(HudSlot.Dialogue);

            Assert.AreEqual(new Vector2(0.5f, 1f), anchor.Point, "centred anchor");
            Assert.AreEqual(0f, anchor.Offset.x, 0.0001f,
                "centring is the anchor's job; a non-zero offset drifts the frame right");
        }

        [Test]
        public void DialogueLocalScale_DividesOracleScaleByCanvasScaleFactor()
        {
            // The Oracle measures the window in stage pixels (GUI.as:336-345); the CanvasScaler's
            // factor s maps canvas units to stage pixels, so the uGUI localScale is the Oracle's
            // scale divided by s. Without the division the frame is 1200·s px wide (7% narrow at
            // s=0.93) — and with it, a 1316-wide stage puts the frame's left edge at 58 px, exactly
            // the Oracle's (1316 - 1200) / 2.
            Assert.AreEqual(1f, HudLayout.DialogueLocalScale(1316f, 1f), 0.0001f);
            Assert.AreEqual(1f / 0.9f, HudLayout.DialogueLocalScale(1316f, 0.9f), 0.0001f);
            Assert.AreEqual(1000f / 1200f, HudLayout.DialogueLocalScale(1000f, 1f), 0.0001f,
                "below 1200 the Oracle shrinks the window to the stage width");
            Assert.AreEqual(1000f / 1200f / 0.9f, HudLayout.DialogueLocalScale(1000f, 0.9f), 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueLocalScale(800f, 0f), 0.0001f,
                "a non-positive scale factor falls back to 1 rather than dividing by zero");
        }

        [Test]
        public void DialoguePlate_IsTheSwfsOwnGeometry()
        {
            // assets.swf DefineSpriteTag spriteId=4639 (`dial`, GUI.as:242). Its children are placed by
            // explicit matrices, and 20 twips = 1 px:
            //   plate 4520  at (0,0)      edgeBounds 24000x4480, shapeBounds 24010x4490 (the 1px stroke)
            //   txt   4521  at (4360,600) bounds X -40..18839, Y -40..3399
            //   portret 4638 at (640,640)
            //   lmb   390   at (22891,3631) scale 1.7427979
            Assert.AreEqual(1200f, HudLayout.DialogueAuthoredWidth, 0.0001f);
            Assert.AreEqual(225f, HudLayout.DialogueAuthoredHeight, 0.0001f,
                "24000x4480 twips of fill plus the 1px stroke — the port drew 150.");

            Assert.AreEqual(218f, HudLayout.DialogueTextLeft, 0.0001f, "4360 twips");
            Assert.AreEqual(30f, HudLayout.DialogueTextTop, 0.0001f, "600 twips");
            Assert.AreEqual(943.95f, HudLayout.DialogueTextWidth, 0.01f, "18879 twips");
            Assert.AreEqual(171.95f, HudLayout.DialogueTextHeight, 0.01f, "3439 twips");

            Assert.AreEqual(32f, HudLayout.DialoguePortraitLeft, 0.0001f, "640 twips");
            Assert.AreEqual(32f, HudLayout.DialoguePortraitTop, 0.0001f);
            Assert.AreEqual(1144.55f, HudLayout.DialogueKeyLeft, 0.01f, "22891 twips");
            Assert.AreEqual(181.55f, HudLayout.DialogueKeyTop, 0.01f, "3631 twips");
            Assert.AreEqual(1.7427979f, HudLayout.DialogueKeyScale, 0.0001f);
        }

        [Test]
        public void DialoguePortraitCanvas_RegistersTheArtOnTheOraclesOffset()
        {
            // Every exported `portret` frame is 389x325 because the importer writes the clip's OVERALL
            // bounds (measured: the union of all 70 frames is 389.65 x 325.44), while the artwork inside
            // is only 161x161 — canvas x[115,275], y[20,180], identical on all 70 frames and on frame 1
            // nothing at all. So canvas pixel (115,20) IS the sprite's own (0,0), and placing the texture
            // at the Oracle's (32,32) would put the face 115 px right and 20 px down.
            Assert.AreEqual(389f, HudLayout.DialoguePortraitCanvasWidth, 0.0001f);
            Assert.AreEqual(325f, HudLayout.DialoguePortraitCanvasHeight, 0.0001f);
            Assert.AreEqual(115f, HudLayout.DialoguePortraitArtOffsetX, 0.0001f, "canvas x of the art");
            Assert.AreEqual(20f, HudLayout.DialoguePortraitArtOffsetY, 0.0001f, "canvas y of the art");

            Vector2 canvas = HudLayout.DialoguePortraitCanvasPosition();
            Assert.AreEqual(-83f, canvas.x, 0.0001f, "32 - 115: the texture starts left of the plate");
            Assert.AreEqual(12f, canvas.y, 0.0001f, "32 - 20");

            // The identity that actually matters: canvas position + art offset lands on the Oracle's own
            // `portret` placement. A sign error on either constant breaks this and nothing else.
            Assert.AreEqual(HudLayout.DialoguePortraitLeft,
                            canvas.x + HudLayout.DialoguePortraitArtOffsetX, 0.0001f);
            Assert.AreEqual(HudLayout.DialoguePortraitTop,
                            canvas.y + HudLayout.DialoguePortraitArtOffsetY, 0.0001f);

            // uGUI's Y grows up and the Oracle's grows down, so the flip must be present and must be a
            // negation — a mirror, never a floor.
            Vector2 ugui = HudLayout.DialoguePortraitCanvasLeftTopOffset();
            Assert.AreEqual(canvas.x, ugui.x, 0.0001f);
            Assert.AreEqual(-canvas.y, ugui.y, 0.0001f);

            // The overhang is transparent margin only: 161 px of art from y=32 ends at 193, inside the
            // 225 px plate.
            Assert.That(HudLayout.DialoguePortraitTop + 161f, Is.LessThan(HudLayout.DialogueAuthoredHeight),
                "The portrait art must fit inside the plate's height.");
        }

        [Test]
        public void DialogueText_SitsInsideThePlateAndClearsThePortrait()
        {
            // A relational guard, not a restatement: it fails if the field is moved left onto the
            // portrait, right onto the key indicator, or down past the plate's bottom edge.
            Assert.That(HudLayout.DialogueTextLeft, Is.GreaterThan(HudLayout.DialoguePortraitLeft),
                "The field must start to the right of the portrait's slot at x=32.");

            // The field is 943.95 wide from x=218, so it ends at 1161.95 — inside the 1200-wide plate,
            // which is the bound that actually matters (an overrun would cross the border).
            //
            // It is NOT clear of the `lmb` indicator, and asserting that it was is what made this
            // fixture red. `lmb` sits at x=1144.55, so the two boxes overlap by ~17 px — exactly as they
            // do in the SWF: 04_SYMBOLS_AND_ASSETS.md §2 lists `txt` at (218, 30) sized 942x170 and
            // `lmb` at (1144.6, 181.6), and 218 + 942 = 1160 > 1144.6. The overlap is harmless because
            // the field is top-anchored and its glyphs never reach y=181.55 — a guard that demanded
            // clearance would be demanding something the oracle does not do.
            Assert.That(HudLayout.DialogueTextLeft + HudLayout.DialogueTextWidth,
                Is.LessThan(HudLayout.DialogueAuthoredWidth),
                "The field must end inside the 1200-wide plate, or it overruns the border.");

            Assert.That(HudLayout.DialogueTextTop + HudLayout.DialogueTextHeight,
                Is.LessThan(HudLayout.DialogueAuthoredHeight),
                "The field must fit inside the plate, or the last line is clipped.");

            // 16 px body (field 4521's fontHeight=320 twips) in a 172 px field — six or seven lines.
            Assert.AreEqual(16, HudLayout.DialogueFontSize);
            Assert.That(HudLayout.DialogueTextHeight / HudLayout.DialogueFontSize, Is.GreaterThan(5f));
        }

        [Test]
        public void DialogueBezel104_AlignsInnerScreenOverPortraitAndText()
        {
            // DLC/pfeUI.swf sprite 4797 places shape 4678 (1712x332 bitmap 5006, matrix (-0.5,-0.5))
            // at (-224.5, -4.5), so the bitmap top-left sits at (-225, -5) in Flash Y-down, i.e.
            // (-225, +5) in uGUI top-left coordinates. Placing it at (0, 0) instead shifts the casing
            // 225 px to the right, leaving the portrait outside the screen over the left bracket.
            Assert.AreEqual(-225f, HudLayout.DialogueBezelOffsetX, 0.0001f);
            Assert.AreEqual(-5f, HudLayout.DialogueBezelOffsetY, 0.0001f);
            Assert.AreEqual(new Vector2(-225f, 5f), HudLayout.DialogueBezelLeftTopOffset());
            Assert.AreEqual(39f, HudLayout.DialogueBezelTextTop, 0.0001f, "sprite 4797 txt 4679 Y");
            Assert.AreEqual(1121.55f, HudLayout.DialogueBezelKeyLeft, 0.01f, "sprite 4797 lmb 548 X");

            // Inner black screen in Dialogue_Window.png is x[221..1412], y[29..228].
            float screenLeft = HudLayout.DialogueBezelOffsetX + 221f;   // -4
            float screenRight = HudLayout.DialogueBezelOffsetX + 1412f; // 1187
            float screenTop = HudLayout.DialogueBezelOffsetY + 29f;     // 24
            float screenBottom = HudLayout.DialogueBezelOffsetY + 228f; // 223

            // Portrait artwork (161x161 at (32, 32)) must sit inside the black screen.
            Assert.That(HudLayout.DialoguePortraitLeft, Is.GreaterThan(screenLeft));
            Assert.That(HudLayout.DialoguePortraitTop, Is.GreaterThan(screenTop));
            Assert.That(HudLayout.DialoguePortraitTop + 161f, Is.LessThan(screenBottom));

            // 1.04 text field (943.95x171.95 at (218, 39)) must sit cleanly inside the black screen.
            Assert.That(HudLayout.DialogueTextLeft, Is.GreaterThan(screenLeft));
            Assert.That(HudLayout.DialogueTextLeft + HudLayout.DialogueTextWidth, Is.LessThan(screenRight));
            Assert.That(HudLayout.DialogueBezelTextTop, Is.GreaterThan(screenTop));
            Assert.That(HudLayout.DialogueBezelTextTop + HudLayout.DialogueTextHeight, Is.LessThan(screenBottom));

            // 1.04 continue indicator (1121.55, 181.55) must sit inside the black screen.
            Assert.That(HudLayout.DialogueBezelKeyLeft, Is.LessThan(screenRight));
            Assert.That(HudLayout.DialogueKeyTop, Is.LessThan(screenBottom));
        }

        [Test]
        public void DialogueColours_AreTheSwfsOwn()
        {
            // Border: the first LINESTYLE2 on shape 4520 — RGBA(51, 204, 153, 255) = #33CC99, 20 twips.
            Assert.AreEqual(51f / 255f, HudLayout.DialogueBorderColor.r, 0.0001f);
            Assert.AreEqual(204f / 255f, HudLayout.DialogueBorderColor.g, 0.0001f);
            Assert.AreEqual(153f / 255f, HudLayout.DialogueBorderColor.b, 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueBorderColor.a, 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueBorderThickness, 0.0001f);

            // Body: field 4521's textColor — RGBA(0, 255, 153, 255) = #00FF99. The port used white.
            Assert.AreEqual(0f, HudLayout.DialogueTextColor.r, 0.0001f);
            Assert.AreEqual(1f, HudLayout.DialogueTextColor.g, 0.0001f);
            Assert.AreEqual(153f / 255f, HudLayout.DialogueTextColor.b, 0.0001f);

            // The plate is opaque black (fillStyleType="0"), not the 0.78-alpha wash the port drew.
            Assert.AreEqual(1f, HudLayout.DialoguePlateFill.a, 0.0001f);
            Assert.AreEqual(0f, HudLayout.DialoguePlateFill.r, 0.0001f);
        }

        [Test]
        public void SatsScale_IsScreenDividedByOneHundred()
        {
            // GUI.as:322-323.
            Vector2 scale = HudLayout.SatsScale(1200f, 800f);
            Assert.AreEqual(12f, scale.x, 0.0001f);
            Assert.AreEqual(8f, scale.y, 0.0001f);
        }

        // ── setOtstup ─────────────────────────────────────────────────────────

        [Test]
        public void SetOtstup_ShiftsOnlyTheThreeElementsItTouches()
        {
            // GUI.as:1067-1073 moves textItem, vItem and (via 1077/1081) textMana. Everything else in
            // the HUD must be unmoved, or a companion would drag the health bar down the screen.
            float itemNoPet = HudLayout.AnchorFor(HudSlot.ItemReadout, false, true).Offset.y;
            float itemPet = HudLayout.AnchorFor(HudSlot.ItemReadout, true, true).Offset.y;
            Assert.AreEqual(-58f, itemNoPet, 0.0001f);
            Assert.AreEqual(-88f, itemPet, 0.0001f, "58 + 30");

            float healthNoPet = HudLayout.AnchorFor(HudSlot.HealthBar, false, true).Offset.y;
            float healthPet = HudLayout.AnchorFor(HudSlot.HealthBar, true, true).Offset.y;
            Assert.AreEqual(healthNoPet, healthPet, 0.0001f, "the health bar is not in setOtstup");
        }

        [Test]
        public void SetOtstup_CollapsesTheManaLineOntoTheItemRowWhenTheIconIsHidden()
        {
            // GUI.as:1077 `textMana.y = textItem.y + 35` when the item icon shows;
            // GUI.as:1081 `textMana.y = textItem.y` when it does not.
            float iconOn = HudLayout.AnchorFor(HudSlot.ManaText, false, true).Offset.y;
            float iconOff = HudLayout.AnchorFor(HudSlot.ManaText, false, false).Offset.y;

            Assert.AreEqual(-93f, iconOn, 0.0001f, "58 + 35");
            Assert.AreEqual(-58f, iconOff, 0.0001f, "back on the item readout's own row");
        }

        // ── Provenance ────────────────────────────────────────────────────────

        [Test]
        public void EveryHudSlot_HasATableRow()
        {
            // Without a row the scaler silently falls back to "centred", and nothing reports it.
            foreach (HudSlot slot in System.Enum.GetValues(typeof(HudSlot)))
            {
                Assert.IsTrue(HudLayout.HasAnchor(slot), $"no anchor row for {slot}");
            }
        }

        [Test]
        public void ElementsTheOracleNeverPlaces_AreTaggedAsPortChoices()
        {
            // The anti-laundering test: an invented position must never be quoted as a citation.
            //
            // The stat cluster and the effect strip used to be in this list. They are not any more:
            // their positions are PlaceObject2 matrices inside `visualGUI` (4651), read out of the SWF
            // (see HudLayout's table). Only the armour bar is still the port's own — AS3 has no player
            // armour bar at all (see HudSlot.ArmourBar).
            Assert.AreEqual(HudAnchorSource.PortChoice, HudLayout.SourceFor(HudSlot.ArmourBar));
            Assert.AreEqual(HudAnchorSource.PortChoice, HudLayout.SourceFor(HudSlot.ArmourText));

            // ...while the rows that ARE read out of resizeScreen stay tagged as such.
            Assert.AreEqual(HudAnchorSource.OracleResizeScreen, HudLayout.SourceFor(HudSlot.WeaponBlock));
            Assert.AreEqual(HudAnchorSource.OracleResizeScreen, HudLayout.SourceFor(HudSlot.ActionPointsBar));
        }

        [Test]
        public void TheStatClusterAndStrip_AreAuthoredDataFromTheSwf()
        {
            // `resizeScreen` never writes any of these; `visualGUI` places them. Tagging them as a port
            // choice would understate what is known, and tagging them OracleResizeScreen would be a lie.
            Assert.AreEqual(HudAnchorSource.OracleAuthored, HudLayout.SourceFor(HudSlot.HealthBar));
            Assert.AreEqual(HudAnchorSource.OracleAuthored, HudLayout.SourceFor(HudSlot.HealthText));
            Assert.AreEqual(HudAnchorSource.OracleAuthored, HudLayout.SourceFor(HudSlot.ManaBar));
            Assert.AreEqual(HudAnchorSource.OracleAuthored, HudLayout.SourceFor(HudSlot.ExperienceBar));
            Assert.AreEqual(HudAnchorSource.OracleAuthored, HudLayout.SourceFor(HudSlot.StatusEffectsStrip));

            // The values themselves, so a nudge toward "looks right" fails here instead of shipping.
            // hpBar t=(4.35, 6.00); manaBar t=(4.00, 34.60); xpBar t=(3.80, 1.00); eff0 t=(288, 18).
            Assert.AreEqual(4.35f, HudLayout.AnchorFor(HudSlot.HealthBar).Offset.x, 1e-3f);
            Assert.AreEqual(-6f, HudLayout.AnchorFor(HudSlot.HealthBar).Offset.y, 1e-3f);
            Assert.AreEqual(4f, HudLayout.AnchorFor(HudSlot.ManaBar).Offset.x, 1e-3f);
            Assert.AreEqual(-34.6f, HudLayout.AnchorFor(HudSlot.ManaBar).Offset.y, 1e-3f);
            Assert.AreEqual(3.8f, HudLayout.AnchorFor(HudSlot.ExperienceBar).Offset.x, 1e-3f);
            Assert.AreEqual(-1f, HudLayout.AnchorFor(HudSlot.ExperienceBar).Offset.y, 1e-3f);
            Assert.AreEqual(288f, HudLayout.AnchorFor(HudSlot.StatusEffectsStrip).Offset.x, 1e-3f);
            Assert.AreEqual(-18f, HudLayout.AnchorFor(HudSlot.StatusEffectsStrip).Offset.y, 1e-3f);
        }
    }
}
