using System;
using System.Collections.Generic;
using UnityEngine;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// One labelled section of a DisplayObject clip's timeline — the AS3 <c>osn</c> MovieClip a
    /// <c>&lt;vis vclass='visualX'/&gt;</c> unit is drawn from.
    /// </summary>
    /// <remarks>
    /// <para><b>Why a segment and not a frame.</b> Flash labels mark where a section <i>starts</i>, and
    /// the section runs until the next label (or the end of the clip). The two shapes this data
    /// actually contains are:</para>
    /// <list type="bullet">
    /// <item><b>a timeline</b> — no labels at all, so the whole clip is one segment that plays and
    /// loops (every <c>bloat0..10</c>, 3 frames each; <c>turret0</c>, 12; <c>vortex</c>, 3).</item>
    /// <item><b>a state selector</b> — every segment is exactly one frame, because the frame's
    /// <i>child</i> MovieClip is the animation and the label only chooses which child is on stage.
    /// <c>visualBloodwing</c>'s <c>osn</c> is <c>stay / fly / attack / die</c> over four one-frame
    /// segments, and <c>UnitBat.as:72-103</c> is <c>vis.osn.gotoAndStop("fly")</c> and friends.</item>
    /// </list>
    /// <para>The distinction is <b>measured from the clip, not guessed from its labels</b>: a label
    /// called <c>stay</c> means "one state" only when the segment is one frame long.</para>
    /// </remarks>
    public readonly struct DisplayClipSegment
    {
        /// <summary>The AS3 frame label that opens the segment, or empty when the clip has none.</summary>
        public readonly string Label;

        /// <summary>1-based frame number the segment starts on — AS3's own frame numbering.</summary>
        public readonly int FirstFrame;

        /// <summary>How many timeline frames the segment covers.</summary>
        public readonly int FrameCount;

        public DisplayClipSegment(string label, int firstFrame, int frameCount)
        {
            Label = label ?? string.Empty;
            FirstFrame = firstFrame;
            FrameCount = frameCount;
        }

        /// <summary>True when the segment is a single pose whose child supplies the animation.</summary>
        public bool IsSingleFrame => FrameCount == 1;
    }

    /// <summary>
    /// What an attempt to import a <c>vclass</c> unit's DisplayObject clip produced.
    ///
    /// <para><b>Why this is not a <c>bool</c>.</b> The importer's caller has two very different
    /// fallbacks. "This symbol has no clip" (<see cref="NotApplicable"/>) falls through to the
    /// outer-frame path, which is correct: the outer symbol's own frames <i>are</i> the visual. "The
    /// clip exists but was refused" (<see cref="RejectedKeepExisting"/>) is a decision about a clip
    /// that could have animated the unit, and falling through to the outer-frame path there copies
    /// the symbol's single frame over <c>f001.png</c> — turning a previously baked animation into a
    /// one-frame still. Collapsing both into <c>false</c> is what made an over-budget clip destructive
    /// rather than merely skipped.</para>
    /// </summary>
    public enum DisplayClipImportResult
    {
        /// <summary>There is no clip to import; the outer symbol's own frames are the visual.</summary>
        NotApplicable,

        /// <summary>The clip was composited, written and wired onto the definition.</summary>
        Imported,

        /// <summary>
        /// The clip exists but was refused — over <c>MaxClipPixels</c>, or a labelled timeline that is
        /// not a state set. The unit's existing art must be left alone.
        /// </summary>
        RejectedKeepExisting,
    }

    /// <summary>
    /// The arithmetic behind importing a unit's DisplayObject clip — the split, the canvas, the pixel
    /// compositing and the downscale — with no asset pipeline in it.
    ///
    /// <para><b>Why this is separate from the importer.</b> <c>UnitSpriteImporter</c> lives in
    /// <c>PFE.Editor</c>, which <c>PFE.Tests</c> does not reference, so anything decided there can only
    /// be checked by running Unity. Every rule here is the kind that fails <i>silently and plausibly</i>
    /// — an off-by-one segment boundary still yields frames, a paste offset that ignores the ink origin
    /// still yields a picture, a box filter that forgets to weight by alpha still yields a sprite — so
    /// they are pure functions over <see cref="Color32"/> arrays and are tested directly. Same split,
    /// and the same reason, as <see cref="UnitSheetLayout"/> and <c>UnitVulnerabilityParser</c>.</para>
    ///
    /// <para><b>The canvas is the OUTER symbol's frame, and that is what keeps the change invisible at
    /// draw time.</b> A unit is drawn with <c>vis.x = X; vis.y = Y</c> at scale 1
    /// (<c>Unit.as:2969-2977</c>), so the picture's size on screen is the imported PNG's pixel size. The
    /// importer has always written the outer symbol's frame — <c>visualBloodwing</c> is a 1-frame
    /// container over its <c>osn</c>, and the container's frame is the <c>osn</c> canvas scaled by the
    /// placement matrix (<c>0.287</c> for the bloodwing, <c>1.0</c> for every bloat). Writing the clip's
    /// frames into that same canvas means the sprite keeps the size, the pivot convention and the
    /// anchor rule it already had, and only its <i>contents</i> start moving.</para>
    /// </summary>
    public static class DisplayObjectClipLayout
    {
        /// <summary>
        /// Alpha above which a pixel counts as ink when the paste offset is measured.
        ///
        /// <para>Not zero: FFDec's PNGs carry a halo of near-transparent pixels around every edge
        /// (the exporter antialiases against the canvas), and a strict <c>&gt; 0</c> test would take the
        /// halo's outermost speck as the origin. 8/255 is below anything the eye resolves at these
        /// sprite sizes and well above the halo.</para>
        /// </summary>
        public const int InkThreshold = 8;

        /// <summary>
        /// Split a clip's per-frame labels into segments.
        /// </summary>
        /// <param name="labelByFrame">
        /// Frame number → label, 1-based, empty string for a frame with no label. Shorter than
        /// <paramref name="frameCount"/> is treated as "no label from there on".
        /// </param>
        /// <param name="frameCount">The clip's length in frames.</param>
        /// <remarks>
        /// An unlabelled clip yields <b>one</b> segment covering every frame — which is the whole point:
        /// a 3-frame bloat clip is one looping animation, not three states. A labelled clip yields one
        /// segment per label, and the last one runs to the end of the clip.
        /// </remarks>
        public static DisplayClipSegment[] Segments(IReadOnlyList<string> labelByFrame, int frameCount)
        {
            if (frameCount <= 0)
            {
                return Array.Empty<DisplayClipSegment>();
            }

            // The frames that OPEN a segment: frame 1 always, plus every labelled frame.
            var starts = new List<int> { 1 };
            for (int frame = 1; frame <= frameCount; frame++)
            {
                if (frame > 1 && LabelAt(labelByFrame, frame).Length > 0)
                {
                    starts.Add(frame);
                }
            }

            var segments = new DisplayClipSegment[starts.Count];
            for (int i = 0; i < starts.Count; i++)
            {
                int first = starts[i];
                int last = i + 1 < starts.Count ? starts[i + 1] - 1 : frameCount;
                segments[i] = new DisplayClipSegment(LabelAt(labelByFrame, first), first, last - first + 1);
            }

            return segments;
        }

        static string LabelAt(IReadOnlyList<string> labelByFrame, int frame)
        {
            if (labelByFrame == null || frame < 1 || frame > labelByFrame.Count)
            {
                return string.Empty;
            }

            return labelByFrame[frame - 1] ?? string.Empty;
        }

        /// <summary>
        /// True when every segment is a single frame — AS3's "the label picks a child clip" shape,
        /// <c>UnitBat.as:72-103</c>.
        ///
        /// <para>Only this shape is imported as a set of states. A clip whose segments are several
        /// frames long (<c>visualVendor</c>: <c>stay</c> 1, <c>move1</c> 2..50, <c>move2</c> 51..96) is
        /// a timeline with section markers, and nothing in the oracle calls
        /// <c>gotoAndStop("move1")</c> — the clip simply plays. Reading those markers as states would
        /// freeze a shopkeeper on its first frame, so the importer leaves such a unit on the frame it
        /// already has and says so.</para>
        /// </summary>
        public static bool IsStateSelector(DisplayClipSegment[] segments)
        {
            if (segments == null || segments.Length == 0)
            {
                return false;
            }

            for (int i = 0; i < segments.Length; i++)
            {
                if (!segments[i].IsSingleFrame)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// The AS3 animation id a segment's label names.
        ///
        /// <para>An empty label means "the clip has no states", and the whole clip is the unit's resting
        /// animation — AS3's <c>animState</c> starts at <c>"stay"</c> (<c>Unit.as:2860</c>), so that is
        /// what an unlabelled clip is filed under. A label that names no state (<c>move1</c>,
        /// <c>wake</c>, <c>opened</c>) is returned unchanged and the caller reports it; it is
        /// <b>not</b> coerced onto a nearby id.</para>
        /// </summary>
        public static string As3IdForLabel(string label)
        {
            return string.IsNullOrEmpty(label) ? "stay" : label;
        }

        // ── Decisions ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether the data importer must keep the <c>animations</c> already on a unit instead of
        /// writing a fresh <see cref="UnitAnimationParser"/> result over it.
        /// </summary>
        /// <param name="hasParsedBlitStates">
        /// True when the source declared at least one <c>&lt;blit&gt;</c> row — the data's own answer,
        /// which always wins.
        /// </param>
        /// <param name="spriteSheetId">The unit's <c>&lt;vis blit='…'/&gt;</c>, if it has one.</param>
        /// <param name="spriteSheetLength">How many sprites the definition's sheet holds.</param>
        /// <param name="spriteSheetColumns">The definition's column count.</param>
        /// <param name="spriteSheetRows">The definition's row count.</param>
        /// <param name="existingAnimations">The set already on the definition.</param>
        /// <remarks>
        /// <para><b>The bug this answers.</b> A <c>&lt;vis vclass='visualX'/&gt;</c> unit has <b>no</b>
        /// <c>&lt;blit&gt;</c> rows — its animation is the DisplayObject clip that
        /// <c>UnitSpriteImporter</c> bakes into <see cref="AnimationSet"/> and into a one-row sheet. The
        /// importer wrote the parse result unconditionally, so re-running it over an existing asset
        /// replaced those states with an empty set: the unit kept its frames and lost every way to reach
        /// them. That is why "the bloat sprites and the bloodwings have no animation" survived one fix —
        /// the first run built the animation and the second run deleted it.</para>
        ///
        /// <para><b>The shape it preserves is exactly the clip's.</b> One row, one sprite per frame, and
        /// the columns equal the frame count — the layout <c>UnitSpriteImporter</c> writes and nothing
        /// else does. A unit whose sheet is a grid (64 columns x 9 rows) is a blit sheet, and a blit
        /// sheet's states come from <c>&lt;blit&gt;</c> rows: preserving there would leave a sheet with
        /// no states at all, which is worse than the empty set.</para>
        /// </remarks>
        public static bool ShouldPreserveExistingAnimations(
            bool hasParsedBlitStates, string spriteSheetId,
            int spriteSheetLength, int spriteSheetColumns, int spriteSheetRows,
            AnimationSet existingAnimations)
        {
            if (hasParsedBlitStates)
            {
                // The source spoke. Its rows are the unit's states, whatever a previous run baked.
                return false;
            }

            if (!string.IsNullOrEmpty(spriteSheetId))
            {
                // A sheet unit, drawn by blitting. Its states can only come from `<blit>` rows, and
                // this parse just proved there are none.
                return false;
            }

            if (spriteSheetLength <= 1 || spriteSheetRows != 1 || spriteSheetColumns != spriteSheetLength)
            {
                // Not the one-row clip layout. Either there is no baked clip (the first run, or a unit
                // that really is a still) or the sheet belongs to something else and the empty parse
                // result is the honest answer.
                return false;
            }

            // A one-row sheet with a state set is only half a clip: the frames have to be addressable.
            // An empty set over a multi-frame sheet is the exact state the unconditional write produced,
            // and preserving it would keep the unit frozen forever.
            return HasAnyFrames(existingAnimations);
        }

        /// <summary>
        /// True when any state a DisplayObject clip can name carries frames.
        /// </summary>
        /// <remarks>
        /// Walks <see cref="AnimationSet.As3Ids"/> <b>and</b> <see cref="AnimationSet.VclassOnlyIds"/>.
        /// The second list is currently a subset, so the walk is redundant today — deliberately. Those
        /// two ids (<c>bac</c>, <c>cast</c>) are the only states that exist <i>solely</i> as clip labels,
        /// so they are precisely the ones a future reshuffle of <c>As3Ids</c> could strand; a check
        /// that read only <c>As3Ids</c> would then report "no frames" for a bossraider wind-up and
        /// silently wipe it.
        /// </remarks>
        public static bool HasAnyFrames(AnimationSet animations)
        {
            if (animations == null)
            {
                return false;
            }

            foreach (string as3Id in AnimationSet.As3Ids)
            {
                if (animations.Get(as3Id).HasFrames)
                {
                    return true;
                }
            }

            foreach (string as3Id in AnimationSet.VclassOnlyIds)
            {
                if (animations.Get(as3Id).HasFrames)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when a refused clip must leave the definition's existing baked sheet alone.
        /// </summary>
        /// <param name="outcome">What the clip import returned.</param>
        /// <param name="existingFrameCount">How many sprites the definition's sheet holds now.</param>
        /// <remarks>
        /// Only a <see cref="DisplayClipImportResult.RejectedKeepExisting"/> clip that has something to
        /// preserve — more than one frame on disk — stops the outer-frame fallback. A one-frame sheet is
        /// what the fallback would write anyway, so the fallback is harmless there and still repairs a
        /// unit whose only art is the outer symbol.
        /// </remarks>
        public static bool PreserveExistingSheet(DisplayClipImportResult outcome, int existingFrameCount)
        {
            return outcome == DisplayClipImportResult.RejectedKeepExisting && existingFrameCount > 1;
        }

        /// <summary>
        /// Whether a state's frames should loop — <c>replay</c> on the row the importer writes.
        /// </summary>
        /// <param name="unitId">The unit's id, e.g. <c>bloodwing</c>.</param>
        /// <param name="as3Id">The state, e.g. <c>die</c>.</param>
        /// <remarks>
        /// <para><b>A Flash MovieClip loops unless a frame script stops it</b>, and the importer has no
        /// way to see those scripts: FFDec compiles <c>stop()</c> into the generated AS3 class
        /// (<c>addFrameScript</c>) and the SWF itself carries no <c>DoAction</c> tag for them. So the
        /// answer is transcribed from the decompiled classes instead, and it is not uniform:</para>
        /// <list type="bullet">
        /// <item><c>body_die_861</c> (<c>symbol2516</c>, the bloodwing's <c>die</c>) stops on frame 20;
        /// <c>body_die_876</c> (bloodwing2) likewise; <c>body_die_1186</c> (robobrain, 10 frames) on
        /// frame 10; <c>body_die_1126</c>/<c>body_die_1162</c> (bossraider/bossraider1) and
        /// <c>body_die_1089</c> (bossnecr) on their last frame; <c>body_cast_1083</c> on frame 30.</item>
        /// <item>The fish are the exception: <c>visualFish1..3</c>'s <c>die</c> child (<c>symbol2294</c>
        /// and its siblings) carries <b>no</b> class and no frame script, so it loops like anything
        /// else and must keep <c>replay</c>. Camouflaging that with a blanket "death never repeats"
        /// rule would import a state the oracle plays differently.</item>
        /// </list>
        /// <para>A looping <c>die</c> is not harmless: the port's <see cref="AnimationFrame.Step"/>
        /// wraps to the first cell, so a clipped boss visibly stands back up before the corpse is
        /// removed.</para>
        /// </remarks>
        public static bool ShouldReplayState(string unitId, string as3Id)
        {
            if (!IsNonLoopingState(as3Id))
            {
                return true;
            }

            // Only `die` has a looping exception, and only for the three fish.
            return as3Id == "die" && IsFish(unitId);
        }

        /// <summary>The states whose AS3 clip ends in <c>stop()</c>.</summary>
        public static bool IsNonLoopingState(string as3Id)
        {
            switch (as3Id)
            {
                case "die":
                case "dieali":
                case "death":
                case "fall":
                case "cast":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The units whose `die` clip has no <c>stop()</c> script — <c>UnitFish</c> in the oracle.</summary>
        public static bool IsFish(string unitId)
        {
            return unitId == "fish1" || unitId == "fish2" || unitId == "fish3";
        }

        /// <summary>
        /// Where a frame's first ink sits, or <c>(-1,-1)</c> for a frame with no ink at all.
        /// </summary>
        /// <remarks>
        /// <para><b>This is how a child clip is placed inside its parent's canvas, and it is measured
        /// rather than derived.</b> The obvious derivation — SWF placement matrix plus the child's
        /// symbol bounds — is wrong here: a <c>DefineShape</c> RECT covers fills only, while the render
        /// includes strokes, so the numbers do not line up (the bloodwing's <c>osn</c> computes to
        /// 374x371 and exports as 350x373). Measuring the ink instead needs nothing but the two PNGs,
        /// and it is <i>checkable</i>: pasting the child at the offset it yields reproduces the parent's
        /// own render of that frame to within antialiasing — residual 0.2-2.4 of 255 across every
        /// <c>osn</c> state measured on 2026-10-28, and the brute-force optimum is the same pixel.</para>
        ///
        /// <para>Rows are whatever order the caller's pixel buffer is in. Unity's
        /// <c>GetPixels32</c> is bottom-up and a PNG is top-down, but the offset is only ever used
        /// against a buffer in the <b>same</b> space, so the convention cancels and nothing here needs
        /// to know which end is up.</para>
        /// </remarks>
        public static Vector2Int InkTopLeft(Color32[] pixels, int width, int height)
        {
            if (pixels == null || width <= 0 || height <= 0 || pixels.Length < width * height)
            {
                return new Vector2Int(-1, -1);
            }

            int minX = int.MaxValue;
            int minY = int.MaxValue;
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    if (pixels[row + x].a <= InkThreshold)
                    {
                        continue;
                    }

                    if (x < minX) minX = x;
                    if (y < minY) minY = y;

                    // The row's first ink is all this row can contribute to minX.
                    break;
                }
            }

            return minX == int.MaxValue ? new Vector2Int(-1, -1) : new Vector2Int(minX, minY);
        }

        /// <summary>
        /// The canvas one frame is composited on: a fresh transparent one, or a copy of the frame FFDec
        /// rendered for it.
        /// </summary>
        /// <param name="freshCanvas">True when the frame's render must be ignored — see the remarks.</param>
        /// <param name="framePixels">The frame render, or null.</param>
        /// <param name="width">Canvas width.</param>
        /// <param name="height">Canvas height.</param>
        /// <remarks>
        /// <para><b>Why a fresh canvas for a state-selector frame.</b> A <c>visualBloodwing</c>-shaped
        /// <c>osn</c> has one frame per state, and that frame draws <i>one</i> child clip — so FFDec's
        /// PNG for the frame is the child's <b>frame 1</b> rendered in place. Compositing child frame 2
        /// over that picture leaves frame 1's pose behind it: a ghost that is plainly visible when the
        /// two poses differ, which for a 20-frame death or a 6-frame fly they always do. Starting from
        /// an empty canvas draws frame 2 alone.</para>
        ///
        /// <para><b>And why not always.</b> A frame that carries sibling shapes as well as the child has
        /// no other source for those siblings — they live in the render and nowhere else. Dropping the
        /// render there would drop real pixels, so the caller keeps it and says so: a slightly ghosted
        /// first pose is strictly better than a missing shape.</para>
        /// </remarks>
        public static Color32[] StateFrameCanvas(bool freshCanvas, Color32[] framePixels,
                                                 int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                return Array.Empty<Color32>();
            }

            var canvas = new Color32[width * height];
            if (!freshCanvas && framePixels != null && framePixels.Length >= width * height)
            {
                Array.Copy(framePixels, canvas, width * height);
            }

            return canvas;
        }

        /// <summary>
        /// Where a child symbol's PNG goes inside its parent's PNG, from the placement transform and the
        /// two symbols' bounds.
        /// </summary>
        /// <param name="scale">The placement's scale (its X and Y agree in every clip this is used on).</param>
        /// <param name="translateX">The placement's translation, in Flash pixels.</param>
        /// <param name="translateY">The placement's translation, in Flash pixels (Y down).</param>
        /// <param name="childMinX">The child symbol's left bound, in its own coordinates.</param>
        /// <param name="childMinY">The child symbol's top bound.</param>
        /// <param name="parentMinX">The parent symbol's left bound.</param>
        /// <param name="parentMinY">The parent symbol's top bound.</param>
        /// <remarks>
        /// <para><b>The two bounds are what makes this work.</b> An FFDec export is cropped to the
        /// symbol's <i>bounds</i>, not to its registration point, so a placement's translation is not
        /// the pixel offset: <c>offset = translate + scale * childMin - parentMin</c>. Checked against
        /// the bloat emitter, it reproduces FFDec's own render of <c>DefineSprite_2447</c> with a
        /// matching ink bounding box and a centroid within 0.12 px — as close as a resampled raster can
        /// come to a re-rendered vector.</para>
        ///
        /// <para><b>Axis-aligned only.</b> Scale and translation, no rotation or skew: every one of the
        /// emitter's 18 nested placements is a pure scale, which is what makes its frames bakeable at
        /// all. A rotated placement needs a resampler this class does not have, so the caller refuses
        /// those rather than pasting them in the wrong place.</para>
        /// </remarks>
        public static Vector2Int ChildPasteOffset(float scale, float translateX, float translateY,
                                                  float childMinX, float childMinY,
                                                  float parentMinX, float parentMinY)
        {
            return new Vector2Int(
                Mathf.RoundToInt(translateX + scale * childMinX - parentMinX),
                Mathf.RoundToInt(translateY + scale * childMinY - parentMinY));
        }

        /// <summary>
        /// Draw <paramref name="source"/> over <paramref name="destination"/> at an offset, straight
        /// alpha, clipping at the destination's edges.
        /// </summary>
        /// <remarks>
        /// A state-selector frame is <b>one</b> child drawn on an empty canvas, so "paste" and
        /// "composite" are the same operation there — no second layer to blend against, and no colour
        /// transform in any of the clips this importer reads. The bloat emitter is the exception that
        /// forced the general form: it stacks two static layers over sixteen animated ones, all at their
        /// own transforms, so this is an ordered over-blend and the caller layers back to front.
        /// </remarks>
        public static void PasteOver(Color32[] destination, int destinationWidth, int destinationHeight,
                                     Color32[] source, int sourceWidth, int sourceHeight,
                                     int offsetX, int offsetY)
        {
            if (destination == null || source == null ||
                destinationWidth <= 0 || destinationHeight <= 0 ||
                sourceWidth <= 0 || sourceHeight <= 0 ||
                destination.Length < destinationWidth * destinationHeight ||
                source.Length < sourceWidth * sourceHeight)
            {
                return;
            }

            int sourceStartX = Math.Max(0, -offsetX);
            int sourceStartY = Math.Max(0, -offsetY);
            int destinationStartX = Math.Max(0, offsetX);
            int destinationStartY = Math.Max(0, offsetY);

            int columns = Math.Min(sourceWidth - sourceStartX, destinationWidth - destinationStartX);
            int rows = Math.Min(sourceHeight - sourceStartY, destinationHeight - destinationStartY);
            if (columns <= 0 || rows <= 0)
            {
                return;
            }

            for (int y = 0; y < rows; y++)
            {
                int sourceRow = (sourceStartY + y) * sourceWidth + sourceStartX;
                int destinationRow = (destinationStartY + y) * destinationWidth + destinationStartX;

                for (int x = 0; x < columns; x++)
                {
                    Color32 src = source[sourceRow + x];
                    if (src.a == 0)
                    {
                        continue;
                    }

                    if (src.a == 255)
                    {
                        destination[destinationRow + x] = src;
                        continue;
                    }

                    Color32 dst = destination[destinationRow + x];
                    float a = src.a / 255f;
                    float inverse = 1f - a;
                    int alpha = src.a + Mathf.RoundToInt(dst.a * inverse);

                    destination[destinationRow + x] = new Color32(
                        (byte)(src.r * a + dst.r * inverse),
                        (byte)(src.g * a + dst.g * inverse),
                        (byte)(src.b * a + dst.b * inverse),
                        (byte)Mathf.Clamp(alpha, 0, 255));
                }
            }
        }

        /// <summary>
        /// Box-filter <paramref name="source"/> down to <paramref name="width"/> x
        /// <paramref name="height"/>, weighting colour by alpha.
        /// </summary>
        /// <remarks>
        /// <para><b>Alpha-weighted, not a plain average, and that is the whole point.</b> A sprite frame
        /// is mostly transparent canvas around a small subject: averaging straight RGB pulls every edge
        /// pixel towards whatever colour the transparent pixels happen to carry (usually black), which
        /// draws a dark fringe around the subject — the "black outline" artefact. Weighting each sample
        /// by its own alpha and dividing by the total weight is the correct resample of premultiplied
        /// colour, and it leaves fully transparent blocks transparent instead of grey.</para>
        ///
        /// <para>A box filter rather than bilinear because the ratio here is not gentle: the bloodwing's
        /// <c>osn</c> canvas is 350x373 drawn at 0.287, a 3.5x reduction, where point sampling drops
        /// whole wings. It also cannot ring, which matters for art that is 1-bit black outline over
        /// flat colour.</para>
        /// </remarks>
        public static Color32[] Downscale(Color32[] source, int sourceWidth, int sourceHeight,
                                          int width, int height)
        {
            if (source == null || sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0 ||
                source.Length < sourceWidth * sourceHeight)
            {
                return Array.Empty<Color32>();
            }

            if (width == sourceWidth && height == sourceHeight)
            {
                var copy = new Color32[source.Length];
                Array.Copy(source, copy, source.Length);
                return copy;
            }

            var result = new Color32[width * height];

            for (int y = 0; y < height; y++)
            {
                int y0 = (int)((long)y * sourceHeight / height);
                int y1 = (int)((long)(y + 1) * sourceHeight / height);
                if (y1 <= y0) y1 = Math.Min(sourceHeight, y0 + 1);

                for (int x = 0; x < width; x++)
                {
                    int x0 = (int)((long)x * sourceWidth / width);
                    int x1 = (int)((long)(x + 1) * sourceWidth / width);
                    if (x1 <= x0) x1 = Math.Min(sourceWidth, x0 + 1);

                    float red = 0f, green = 0f, blue = 0f, alphaSum = 0f;
                    int samples = 0;

                    for (int sy = y0; sy < y1; sy++)
                    {
                        int row = sy * sourceWidth;
                        for (int sx = x0; sx < x1; sx++)
                        {
                            Color32 pixel = source[row + sx];
                            float a = pixel.a / 255f;
                            red += pixel.r * a;
                            green += pixel.g * a;
                            blue += pixel.b * a;
                            alphaSum += a;
                            samples++;
                        }
                    }

                    if (samples == 0 || alphaSum <= 0f)
                    {
                        result[y * width + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }

                    result[y * width + x] = new Color32(
                        (byte)Mathf.Clamp(Mathf.RoundToInt(red / alphaSum), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(green / alphaSum), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(blue / alphaSum), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(alphaSum / samples * 255f), 0, 255));
                }
            }

            return result;
        }

        // ── The bloat emitter's nested clip ──────────────────────────────────────────────────────

        /// <summary>
        /// Frames in one bloat-bulk sub-clip: <c>DefineSprite_2446</c>, 55 of them.
        /// </summary>
        /// <remarks>
        /// <c>bloat_bulk_896.as:12</c> scripts frame 1 (<c>gotoAndPlay(floor(random*50+1))</c>) and
        /// frame 55 (<c>gotoAndPlay(2)</c>). Frame 1 is therefore a <i>phase selector</i>, never a
        /// visible pose, and the loop it starts is frames <b>2..55</b> — 54 of them.
        /// </remarks>
        public const int BloatBulkFrameCount = 55;

        /// <summary>The length of the loop those 55 frames play: <c>2..55</c>.</summary>
        public const int BloatBulkLoopFrameCount = 54;

        /// <summary>
        /// Where <paramref name="placementIndex"/> of <paramref name="placementCount"/> starts its
        /// sub-clip, as the frame number AS3's <c>gotoAndPlay</c> would jump to.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle randomises this and the port cannot.</b> Every one of the emitter's
        /// sixteen <c>bloat_bulk</c> instances picks its own <c>random()*50+1</c> start, which is what
        /// makes the plume look like sixteen independent bubbles instead of one pulsing shape. A baked
        /// sheet has to pick fixed phases, and an even stagger is the choice that keeps the steady state
        /// closest to random: spaced 50/16 ≈ 3 frames apart, the sixteen instances cover the whole loop
        /// at every single frame, so no frame ever shows all sixteen bubbles in step.</para>
        ///
        /// <para><b>Deterministic, not seeded.</b> A seeded RNG would also be reproducible, but it would
        /// make the phases opaque and untestable; this is arithmetic that a test can state, and
        /// re-importing a unit is byte-identical by construction.</para>
        /// </remarks>
        public static int BloatBulkPhase(int placementIndex, int placementCount)
        {
            if (placementCount <= 1 || placementIndex <= 0)
            {
                return 1;
            }

            int phase = 1 + placementIndex * 50 / placementCount;
            return phase < 1 ? 1 : (phase > 50 ? 50 : phase);
        }

        /// <summary>
        /// The bloat-bulk frame <paramref name="step"/> ticks after <paramref name="phase"/>, in
        /// <b>2..55</b>.
        /// </summary>
        /// <remarks>
        /// The wrap is the whole point: <c>frame55 -&gt; gotoAndPlay(2)</c> means 55 is the last pose
        /// before the clip snaps back to 2, not to 1. Wrapping to 1 instead would re-run the
        /// <c>random()</c> selector every cycle — a frame of a phase-choosing frame that no visible
        /// pose ever occupies, and a visible hiccup at the seam.
        /// </remarks>
        public static int BloatBulkFrame(int phase, int step)
        {
            int start = phase < 2 ? 2 : (phase > BloatBulkFrameCount ? BloatBulkFrameCount : phase);
            int offset = step < 0 ? 0 : step;
            return 2 + (start - 2 + offset) % BloatBulkLoopFrameCount;
        }
    }
}
