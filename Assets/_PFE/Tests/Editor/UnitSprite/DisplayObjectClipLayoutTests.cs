using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.UnitSprite
{
    /// <summary>
    /// Guards <see cref="DisplayObjectClipLayout"/> — the split, canvas, compositing and downscale rules
    /// that decide what a <c>vclass</c> unit's animation frames look like.
    ///
    /// <para><b>Why every rule here is tested rather than eyeballed.</b> Each one fails
    /// <i>silently and plausibly</i>: an off-by-one segment boundary still produces frames, a paste
    /// offset that ignores the ink origin still produces a picture, a box filter that forgets to weight
    /// by alpha still produces a sprite. The result of any of them is "the bloat animates, badly", which
    /// is indistinguishable from "the bloat animates" unless the numbers are pinned. The importer itself
    /// lives in <c>PFE.Editor</c>, which this assembly cannot reference, so the arithmetic was moved here
    /// to be checkable at all.</para>
    ///
    /// <para>The two real clips the assertions are shaped after: <c>bloat1</c>'s <c>osn</c> is 3
    /// unlabelled frames (one looping animation), and <c>visualBloodwing</c>'s is <c>stay / fly / attack /
    /// die</c> over four one-frame frames whose children carry 1/6/1/20 frames.</para>
    /// </summary>
    public class DisplayObjectClipLayoutTests
    {
        // ── Segments ─────────────────────────────────────────────────────────────────────────────

        [Test]
        public void AnUnlabelledClip_IsOneSegmentOverEveryFrame()
        {
            // bloat1: three frames, no labels anywhere. This is the case that made "the bloat has no
            // animation" look like a missing animation rather than a missing state: the clip is one
            // looping sequence, so it has to be imported as ONE state with three frames, not as three
            // states of one frame.
            var labels = new[] { "", "", "" };

            DisplayClipSegment[] segments = DisplayObjectClipLayout.Segments(labels, 3);

            Assert.That(segments.Length, Is.EqualTo(1), "an unlabelled clip is one segment");
            Assert.That(segments[0].Label, Is.Empty);
            Assert.That(segments[0].FirstFrame, Is.EqualTo(1));
            Assert.That(segments[0].FrameCount, Is.EqualTo(3));
            Assert.That(segments[0].IsSingleFrame, Is.False);
            Assert.That(DisplayObjectClipLayout.IsStateSelector(segments), Is.False,
                "one three-frame segment is a timeline, not a state selector");
        }

        [Test]
        public void AFourLabelSelector_SplitsIntoFourOneFrameSegments()
        {
            // visualBloodwing's osn, exactly: the four labels sit on four consecutive frames, and each
            // frame holds one child clip. UnitBat.as:72-103 gotoAndStop()s on these names.
            var labels = new[] { "stay", "fly", "attack", "die" };

            DisplayClipSegment[] segments = DisplayObjectClipLayout.Segments(labels, 4);

            Assert.That(segments.Length, Is.EqualTo(4));
            Assert.That(segments[0].Label, Is.EqualTo("stay"));
            Assert.That(segments[1].Label, Is.EqualTo("fly"));
            Assert.That(segments[2].Label, Is.EqualTo("attack"));
            Assert.That(segments[3].Label, Is.EqualTo("die"));

            foreach (DisplayClipSegment segment in segments)
            {
                Assert.That(segment.FrameCount, Is.EqualTo(1), segment.Label + ": one frame each");
                Assert.That(segment.IsSingleFrame, Is.True, segment.Label);
            }

            Assert.That(DisplayObjectClipLayout.IsStateSelector(segments), Is.True);
        }

        [Test]
        public void ALabelOnFrameOne_DoesNotOpenASecondSegment()
        {
            // Frame 1 always opens a segment. A clip that ALSO labels frame 1 (every labelled clip in
            // the data does) must not produce an empty leading segment — that would shift every state's
            // first frame by one and silently drop the last frame of the clip.
            var labels = new[] { "stay", "", "fly", "", "" };

            DisplayClipSegment[] segments = DisplayObjectClipLayout.Segments(labels, 5);

            Assert.That(segments.Length, Is.EqualTo(2), "two labels, two segments");
            Assert.That(segments[0].Label, Is.EqualTo("stay"));
            Assert.That(segments[0].FirstFrame, Is.EqualTo(1));
            Assert.That(segments[0].FrameCount, Is.EqualTo(2), "stay covers 1..2");
            Assert.That(segments[1].Label, Is.EqualTo("fly"));
            Assert.That(segments[1].FirstFrame, Is.EqualTo(3));
            Assert.That(segments[1].FrameCount, Is.EqualTo(3), "the last segment runs to the end");
        }

        [Test]
        public void ATimelineWithSectionMarkers_IsNotAStateSelector()
        {
            // visualVendor: stay on 1, move1 on 2, move2 on 51, 96 frames. Nothing calls
            // gotoAndStop("move1") — the clip just plays — so importing these as states would freeze a
            // shopkeeper on its first frame. This is the shape the importer must refuse.
            var labels = new string[96];
            labels[0] = "stay";
            labels[1] = "move1";
            labels[50] = "move2";

            DisplayClipSegment[] segments = DisplayObjectClipLayout.Segments(labels, 96);

            Assert.That(segments.Length, Is.EqualTo(3));
            Assert.That(segments[0].FrameCount, Is.EqualTo(1));
            Assert.That(segments[1].FrameCount, Is.EqualTo(49), "move1 covers 2..50");
            Assert.That(segments[2].FrameCount, Is.EqualTo(46), "move2 covers 51..96");
            Assert.That(DisplayObjectClipLayout.IsStateSelector(segments), Is.False);
        }

        [Test]
        public void ALabelTableShorterThanTheClip_IsUnlabelledFromThereOn()
        {
            // The label table is sized from the SWF symbol's frame count and the PNG export can be
            // longer. Indexing past it must mean "no label", not an exception in the middle of an
            // import run.
            var labels = new[] { "stay" };

            DisplayClipSegment[] segments = DisplayObjectClipLayout.Segments(labels, 5);

            Assert.That(segments.Length, Is.EqualTo(1));
            Assert.That(segments[0].FrameCount, Is.EqualTo(5));
        }

        [Test]
        public void AZeroLengthClip_HasNoSegments()
        {
            Assert.That(DisplayObjectClipLayout.Segments(new[] { "stay" }, 0), Is.Empty);
            Assert.That(DisplayObjectClipLayout.Segments(null, 0), Is.Empty);
            Assert.That(DisplayObjectClipLayout.Segments(null, 4).Length, Is.EqualTo(1),
                "a null table is an unlabelled clip, not an empty one");
        }

        [Test]
        public void IsStateSelector_RejectsEmptyAndPartialInput()
        {
            Assert.That(DisplayObjectClipLayout.IsStateSelector(null), Is.False);
            Assert.That(DisplayObjectClipLayout.IsStateSelector(new DisplayClipSegment[0]), Is.False);

            // One multi-frame segment is enough to disqualify the clip — the mixed shape is a timeline
            // with a single-frame intro, which is still a timeline.
            var mixed = new[]
            {
                new DisplayClipSegment("stay", 1, 1),
                new DisplayClipSegment("move", 2, 10),
            };
            Assert.That(DisplayObjectClipLayout.IsStateSelector(mixed), Is.False);
        }

        // ── State ids ────────────────────────────────────────────────────────────────────────────

        [Test]
        public void AnUnlabelledClip_IsFiledUnderStay()
        {
            // Unit.as:2860 initialises animState to "stay", so that is the id a looping clip has to
            // answer to or the animator finds no frames for the state the unit is actually in.
            Assert.That(DisplayObjectClipLayout.As3IdForLabel(null), Is.EqualTo("stay"));
            Assert.That(DisplayObjectClipLayout.As3IdForLabel(""), Is.EqualTo("stay"));
        }

        [Test]
        public void AnUnknownLabel_IsPassedThroughUnchanged()
        {
            // Not coerced onto a nearby id: the importer reports it, and a fabricated state would make
            // a unit appear to animate correctly while showing the wrong frames.
            Assert.That(DisplayObjectClipLayout.As3IdForLabel("move1"), Is.EqualTo("move1"));
            Assert.That(DisplayObjectClipLayout.As3IdForLabel("fly"), Is.EqualTo("fly"));
        }

        // ── Ink origin ───────────────────────────────────────────────────────────────────────────

        [Test]
        public void InkTopLeft_IgnoresTheExportersHalo()
        {
            // FFDec antialiases every shape against the canvas, so the outermost pixels carry alpha 1-8.
            // Taking those as the origin shifts the child by a pixel or two, which is exactly the kind
            // of error that reads as "the sprite is slightly off" and gets blamed on the pivot.
            const int Width = 8;
            const int Height = 8;
            var pixels = new Color32[Width * Height];

            pixels[0] = new Color32(255, 0, 0, DisplayObjectClipLayout.InkThreshold);       // (0,0) halo
            pixels[2 * Width + 1] = new Color32(0, 0, 0, 4);                                // (1,2) halo
            pixels[5 * Width + 3] = new Color32(10, 20, 30, DisplayObjectClipLayout.InkThreshold + 1);

            Vector2Int ink = DisplayObjectClipLayout.InkTopLeft(pixels, Width, Height);

            Assert.That(ink.x, Is.EqualTo(3), "the first pixel above the threshold is the origin");
            Assert.That(ink.y, Is.EqualTo(5));
        }

        [Test]
        public void InkTopLeft_ReportsNoInkAsMinusOne()
        {
            var pixels = new Color32[16];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = new Color32(255, 255, 255, 0);
            }

            Assert.That(DisplayObjectClipLayout.InkTopLeft(pixels, 4, 4), Is.EqualTo(new Vector2Int(-1, -1)));
            Assert.That(DisplayObjectClipLayout.InkTopLeft(null, 4, 4), Is.EqualTo(new Vector2Int(-1, -1)));
        }

        [Test]
        public void InkTopLeft_FindsTheFirstColumnOfTheFirstInkedRow()
        {
            // minX must be the minimum over ALL rows, not the first row's — a subject whose lower rows
            // extend further left than its top row is the normal case for a sprite, and reading only the
            // first inked row would shift the paste.
            const int Width = 6;
            const int Height = 4;
            var pixels = new Color32[Width * Height];

            pixels[0 * Width + 4] = new Color32(0, 0, 0, 255);   // (4,0)
            pixels[2 * Width + 1] = new Color32(0, 0, 0, 255);   // (1,2) — further left, lower down

            Vector2Int ink = DisplayObjectClipLayout.InkTopLeft(pixels, Width, Height);

            Assert.That(ink.x, Is.EqualTo(1));
            Assert.That(ink.y, Is.EqualTo(0));
        }

        // ── Compositing ──────────────────────────────────────────────────────────────────────────

        [Test]
        public void PasteOver_ClipsAtTheDestinationEdges()
        {
            // The child is often wider than its parent's canvas — the bloodwing's osn computes to
            // 374x371 and exports at 350x373 — so a paste with a negative offset is normal and must clip
            // rather than wrap or throw.
            const int Size = 4;
            var destination = new Color32[Size * Size];
            var source = new Color32[Size * Size];
            for (int i = 0; i < source.Length; i++)
            {
                source[i] = new Color32(255, 0, 0, 255);
            }

            DisplayObjectClipLayout.PasteOver(destination, Size, Size, source, Size, Size, -2, -2);

            Assert.That(destination[0].a, Is.EqualTo(255), "(0,0) received the source's (2,2)");
            Assert.That(destination[0].r, Is.EqualTo(255));
            Assert.That(destination[1 * Size + 1].a, Is.EqualTo(255), "(1,1) is the last covered pixel");
            Assert.That(destination[1 * Size + 2].a, Is.EqualTo(0), "(2,1) is outside the 2x2 overlap");
            Assert.That(destination[2 * Size + 0].a, Is.EqualTo(0), "(0,2) is outside the 2x2 overlap");
        }

        [Test]
        public void PasteOver_LeavesTransparentSourcePixelsAlone()
        {
            const int Size = 2;
            var destination = new Color32[Size * Size];
            destination[0] = new Color32(0, 0, 255, 255);
            var source = new Color32[Size * Size];   // all fully transparent

            DisplayObjectClipLayout.PasteOver(destination, Size, Size, source, Size, Size, 0, 0);

            Assert.That(destination[0], Is.EqualTo(new Color32(0, 0, 255, 255)),
                "a transparent source pixel must not erase what is underneath");
        }

        [Test]
        public void PasteOver_BlendsAHalfAlphaPixelOverAnOpaqueOne()
        {
            const int Size = 1;
            var destination = new[] { new Color32(0, 0, 0, 255) };
            var source = new[] { new Color32(255, 255, 255, 128) };

            DisplayObjectClipLayout.PasteOver(destination, Size, Size, source, Size, Size, 0, 0);

            Assert.That(destination[0].r, Is.EqualTo(128));
            Assert.That(destination[0].a, Is.EqualTo(255), "half alpha over opaque stays opaque");
        }

        // ── Downscale ────────────────────────────────────────────────────────────────────────────

        [Test]
        public void Downscale_WeightsColourByAlpha_SoTheCanvasDoesNotFringe()
        {
            // The black-outline artefact, as arithmetic. A 2x2 block holding ONE opaque red pixel and
            // three transparent black ones must average to red, not to a quarter-red (64,0,0) — a plain
            // average pulls every edge towards whatever colour the empty canvas carries, which is the
            // dark fringe that makes a downscaled sprite look outlined in black.
            var source = new[]
            {
                new Color32(255, 0, 0, 255),
                new Color32(0, 0, 0, 0),
                new Color32(0, 0, 0, 0),
                new Color32(0, 0, 0, 0),
            };

            Color32[] result = DisplayObjectClipLayout.Downscale(source, 2, 2, 1, 1);

            Assert.That(result.Length, Is.EqualTo(1));
            Assert.That(result[0].r, Is.EqualTo(255), "the colour is the inked pixel's, not the block's average");
            Assert.That(result[0].g, Is.EqualTo(0));
            Assert.That(result[0].b, Is.EqualTo(0));
            Assert.That(result[0].a, Is.EqualTo(64), "coverage is the mean alpha: 1 of 4 opaque");
        }

        [Test]
        public void Downscale_LeavesAFullyTransparentBlockTransparent()
        {
            // Otherwise the sprite gets a grey rectangle around the subject instead of nothing.
            var source = new Color32[16];
            for (int i = 0; i < source.Length; i++)
            {
                source[i] = new Color32(255, 255, 255, 0);
            }

            Color32[] result = DisplayObjectClipLayout.Downscale(source, 4, 4, 1, 1);

            Assert.That(result[0], Is.EqualTo(new Color32(0, 0, 0, 0)));
        }

        [Test]
        public void Downscale_AtTheSameSize_ReturnsACopy()
        {
            // The 1.0-scale case (every bloat) must not be a no-op that aliases the source: the caller
            // writes the result to a PNG and reuses the source buffer for the next frame.
            var source = new[] { new Color32(1, 2, 3, 255) };

            Color32[] result = DisplayObjectClipLayout.Downscale(source, 1, 1, 1, 1);

            Assert.That(result, Is.Not.SameAs(source));
            Assert.That(result[0], Is.EqualTo(new Color32(1, 2, 3, 255)));
        }

        [Test]
        public void Downscale_RejectsDegenerateInput()
        {
            Assert.That(DisplayObjectClipLayout.Downscale(null, 2, 2, 1, 1), Is.Empty);
            Assert.That(DisplayObjectClipLayout.Downscale(new Color32[4], 2, 2, 0, 1), Is.Empty);
            Assert.That(DisplayObjectClipLayout.Downscale(new Color32[2], 2, 2, 1, 1), Is.Empty,
                "a buffer shorter than width*height is refused rather than read past");
        }

        // ── Preserving the baked vclass animation ────────────────────────────────────────────────

        [Test]
        public void ABakedVclassClip_IsPreserved_WhenTheSourceHasNoBlitRows()
        {
            // The unit that reported "no animation": a one-row sheet of frames the clip pass wrote,
            // and no <blit> rows anywhere. Writing the empty parse result over `animations` is what
            // left the frames on disk and unreachable.
            AnimationSet baked = ClipSet(("stay", 4), ("fly", 6));

            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    hasParsedBlitStates: false, spriteSheetId: string.Empty,
                    spriteSheetLength: 10, spriteSheetColumns: 10, spriteSheetRows: 1, baked),
                Is.True);
        }

        [Test]
        public void AVclassOnlyState_CountsAsBakedFrames()
        {
            // `bac` exists only as an `osn` label (bossraider's quake wind-up), so it is the state a
            // check that read only the `<blit>`-derived ids could miss.
            AnimationSet baked = ClipSet(("bac", 31));

            Assert.That(baked.bac.length, Is.EqualTo(31), "the set really holds a vclass-only state");
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty,
                    spriteSheetLength: 31, spriteSheetColumns: 31, spriteSheetRows: 1, baked),
                Is.True);
        }

        [Test]
        public void ParsedBlitRows_AlwaysWinOverABakedClip()
        {
            // The source is the authority whenever it speaks. A unit that gained <blit> rows must not
            // keep a clip's states because they happen to be non-empty.
            AnimationSet baked = ClipSet(("stay", 4));

            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    hasParsedBlitStates: true, spriteSheetId: string.Empty,
                    spriteSheetLength: 4, spriteSheetColumns: 4, spriteSheetRows: 1, baked),
                Is.False);
        }

        [Test]
        public void AnEmptyAnimationSet_IsNeverPreserved()
        {
            // The state the unconditional write produced: frames on disk, no states. Preserving that
            // would lock the unit into standing still forever, so the empty set is always replaced.
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty, 10, 10, 1, new AnimationSet()),
                Is.False);
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty, 10, 10, 1, null),
                Is.False);
        }

        [Test]
        public void ABlitSheet_IsNeverPreserved()
        {
            // A grid sheet's states can only come from <blit> rows. Preserving an animation over a
            // 24x9 sheet would leave a unit whose animator reads cells that no row addresses.
            AnimationSet baked = ClipSet(("stay", 4));

            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, "sprRaider5", 576, 24, 9, baked), Is.False,
                "a sheet unit names its sheet and is drawn by blitting");
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty, 576, 24, 9, baked), Is.False,
                "a grid is not the clip layout even without a sheet id");
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty, 4, 2, 2, baked), Is.False,
                "two rows is a grid, not a clip");
        }

        [Test]
        public void ASingleFrameSheet_IsNotAClip()
        {
            // One frame is the outer symbol's own picture: there is no animation to preserve, and the
            // unconditional write is the correct answer.
            Assert.That(DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                    false, string.Empty, 1, 1, 1, ClipSet(("stay", 1))),
                Is.False);
        }

        // ── The state-selector canvas ────────────────────────────────────────────────────────────

        [Test]
        public void AFreshCanvas_LeavesNoGhostOfTheFramesFirstPose()
        {
            // The ghost, as arithmetic. FFDec's render of a state-selector frame holds the child's
            // frame 1; child frame 2 is pasted elsewhere. Over the render, frame 1 survives next to
            // frame 2 — over an empty canvas it does not.
            const int Size = 4;
            var render = new Color32[Size * Size];
            render[0] = new Color32(255, 0, 0, 255);           // frame 1's pose, at (0,0)
            render[1] = new Color32(255, 0, 0, 255);

            var frameTwo = new Color32[Size * Size];
            frameTwo[2 * Size + 2] = new Color32(0, 255, 0, 255);   // frame 2's pose, at (2,2)

            Color32[] blank = DisplayObjectClipLayout.StateFrameCanvas(true, render, Size, Size);
            DisplayObjectClipLayout.PasteOver(blank, Size, Size, frameTwo, Size, Size, 0, 0);

            for (int i = 0; i < blank.Length; i++)
            {
                Assert.That(blank[i].r, Is.EqualTo(0),
                    "pixel " + i + " still carries frame 1's red — the ghost this canvas exists to stop");
            }

            Assert.That(blank[2 * Size + 2].g, Is.EqualTo(255), "frame 2 is there");

            Color32[] fromRender = DisplayObjectClipLayout.StateFrameCanvas(false, render, Size, Size);
            DisplayObjectClipLayout.PasteOver(fromRender, Size, Size, frameTwo, Size, Size, 0, 0);

            Assert.That(fromRender[0].r, Is.EqualTo(255),
                "the base-render canvas is the sibling-shapes fallback and must keep what it was given");
        }

        [Test]
        public void AFreshCanvas_IsFullyTransparent_AndIndependentOfTheSource()
        {
            var render = new[] { new Color32(9, 9, 9, 255) };

            Color32[] blank = DisplayObjectClipLayout.StateFrameCanvas(true, render, 1, 1);

            Assert.That(blank[0], Is.EqualTo(new Color32(0, 0, 0, 0)));
            Assert.That(blank, Is.Not.SameAs(render));

            Color32[] copied = DisplayObjectClipLayout.StateFrameCanvas(false, render, 1, 1);
            Assert.That(copied, Is.Not.SameAs(render), "the caller writes into this buffer");
            Assert.That(copied[0], Is.EqualTo(new Color32(9, 9, 9, 255)));

            Assert.That(DisplayObjectClipLayout.StateFrameCanvas(true, null, 0, 4), Is.Empty);
        }

        // ── Replay ───────────────────────────────────────────────────────────────────────────────

        [Test]
        public void AClipThatStops_IsNotReplayed()
        {
            // Every one of these child clips ends in stop(): body_die_861 (bloodwing, frame 20),
            // body_die_876 (bloodwing2), body_die_1089 (bossnecr, 33), body_die_1126 /
            // body_die_1162 (bossraider / bossraider1, 33), body_die_1186 (robobrain, 10),
            // body_die_1219 (sentinel, 18) and body_cast_1083 (bossnecr's cast, frame 30).
            string[] units = { "bloodwing", "bloodwing2", "bossnecr", "bossraider", "bossraider1",
                               "robobrain", "sentinel" };

            foreach (string unitId in units)
            {
                Assert.That(DisplayObjectClipLayout.ShouldReplayState(unitId, "die"), Is.False, unitId + " die");
            }

            Assert.That(DisplayObjectClipLayout.ShouldReplayState("bossnecr", "cast"), Is.False);
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("anyone", "dieali"), Is.False);
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("anyone", "death"), Is.False);
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("anyone", "fall"), Is.False);
        }

        [Test]
        public void EveryOtherState_StillLoops()
        {
            string[] looping = { "stay", "fly", "attack", "walk", "run", "trot", "jump", "plav",
                                 "derg", "bac", "punch", "kick", "laz", "polz", "super", "pre" };

            foreach (string as3Id in looping)
            {
                Assert.That(DisplayObjectClipLayout.ShouldReplayState("bloodwing", as3Id), Is.True, as3Id);
                Assert.That(DisplayObjectClipLayout.ShouldReplayState("bossnecr", as3Id), Is.True, as3Id);
            }
        }

        [Test]
        public void AFishDeath_StillLoops_BecauseItsClipHasNoStopScript()
        {
            // UnitFish's `die` child (symbol2294) carries no AS3 class and no frame script — unlike
            // every body_die_*.as. A blanket "death never repeats" rule would import the fish's state
            // differently from the oracle.
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("fish1", "die"), Is.True);
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("fish2", "die"), Is.True);
            Assert.That(DisplayObjectClipLayout.ShouldReplayState("fish3", "die"), Is.True);
        }

        // ── The refused-clip hazard ──────────────────────────────────────────────────────────────

        [Test]
        public void ARefusedClip_KeepsABakedSheet_ButNotASingleFrame()
        {
            // bossnecr's 235 frames are 44.5 MPx and the sentinel's 15.8 MPx, so both clips are
            // refused. Falling through to the outer-frame path would copy one PNG over f001 and turn
            // an existing animation into a still — the hazard this rule exists for.
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.RejectedKeepExisting, existingFrameCount: 235), Is.True);
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.RejectedKeepExisting, existingFrameCount: 2), Is.True);

            // Nothing to preserve: the fallback writes the same one frame, and still repairs a unit
            // whose only art is the outer symbol.
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.RejectedKeepExisting, existingFrameCount: 1), Is.False);
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.RejectedKeepExisting, existingFrameCount: 0), Is.False);

            // A refusal is the only outcome that keeps art. An imported clip has already rewritten it,
            // and "not a clip" means the outer frames ARE the visual.
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.Imported, 235), Is.False);
            Assert.That(DisplayObjectClipLayout.PreserveExistingSheet(
                    DisplayClipImportResult.NotApplicable, 235), Is.False);
        }

        // ── The bloat emitter's nested clip ──────────────────────────────────────────────────────

        [Test]
        public void ChildPasteOffset_CorrectsForBothBounds()
        {
            // DefineSprite_2441 sits at translation (1.75, -60.5) inside 2447 and is its own width, and
            // it fills the emitter's canvas exactly — so the offset is (0,0), not (1.75,-60.5). That
            // difference IS the bounds correction: FFDec crops each PNG to its symbol's bounds.
            Assert.That(DisplayObjectClipLayout.ChildPasteOffset(
                    1f, 1.75f, -60.5f, -57.25f, -59.5f, -55.5f, -120f),
                Is.EqualTo(new Vector2Int(0, 0)));

            // 2443, the front layer: (1.3 - 52.45 + 55.5, -91.5 - 28.5 + 120) = (4, 0).
            Assert.That(DisplayObjectClipLayout.ChildPasteOffset(
                    1f, 1.3f, -91.5f, -52.45f, -28.5f, -55.5f, -120f),
                Is.EqualTo(new Vector2Int(4, 0)));

            // One of the sixteen bubbles at 1.185: (2.6 - 16.0 + 55.5, -71.25 - 16.0 + 120) = (42, 33).
            Assert.That(DisplayObjectClipLayout.ChildPasteOffset(
                    1.185f, 2.6f, -71.25f, -13.5f, -13.5f, -55.5f, -120f),
                Is.EqualTo(new Vector2Int(42, 33)));
        }

        [Test]
        public void BloatBulkPhases_AreDeterministic_SpreadAndInRange()
        {
            // AS3 gives each of the sixteen copies its own random()*50+1. The bake cannot, so the
            // phases are an even stagger over the same 1..50 range: deterministic by construction, and
            // spread so the sixteen cover the whole loop at every frame instead of pulsing in step.
            const int Count = 16;
            var phases = new int[Count];
            for (int i = 0; i < Count; i++)
            {
                phases[i] = DisplayObjectClipLayout.BloatBulkPhase(i, Count);
            }

            for (int i = 0; i < Count; i++)
            {
                Assert.That(phases[i], Is.InRange(1, 50), "placement " + i);
                Assert.That(DisplayObjectClipLayout.BloatBulkPhase(i, Count), Is.EqualTo(phases[i]),
                    "re-importing must be byte-identical");
            }

            CollectionAssert.AllItemsAreUnique(phases,
                "sixteen copies sharing a phase would pulse in step, which is the look the random start " +
                "exists to prevent");
        }

        [Test]
        public void BloatBulkPhase_HandlesDegenerateCounts()
        {
            Assert.That(DisplayObjectClipLayout.BloatBulkPhase(0, 1), Is.EqualTo(1));
            Assert.That(DisplayObjectClipLayout.BloatBulkPhase(0, 0), Is.EqualTo(1));
            Assert.That(DisplayObjectClipLayout.BloatBulkPhase(3, 2), Is.InRange(1, 50),
                "an index past the count is clamped rather than allowed to leave the range");
        }

        [Test]
        public void BloatBulkFrame_WrapsFrom55To2_NotTo1()
        {
            // bloat_bulk_896.as: frame 55 is `gotoAndPlay(2)`, and frame 1 is the random() selector —
            // a frame no pose ever occupies. Wrapping to 1 would replay the selector every cycle.
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(55, 0), Is.EqualTo(55));
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(55, 1), Is.EqualTo(2));
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(54, 1), Is.EqualTo(55));
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(2, 53), Is.EqualTo(55), "54 frames of loop");
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(2, 54), Is.EqualTo(2), "and back round");

            // Frame 1 is a phase selector: a phase of 1 shows the loop's first pose, never frame 1.
            Assert.That(DisplayObjectClipLayout.BloatBulkFrame(1, 0), Is.EqualTo(2));
        }

        [Test]
        public void BloatBulkFrame_NeverReturnsThePhaseSelectorFrame_OverTheLoop()
        {
            const int Count = 16;
            for (int i = 0; i < Count; i++)
            {
                int phase = DisplayObjectClipLayout.BloatBulkPhase(i, Count);
                for (int step = 0; step < DisplayObjectClipLayout.BloatBulkLoopFrameCount; step++)
                {
                    int frame = DisplayObjectClipLayout.BloatBulkFrame(phase, step);
                    Assert.That(frame, Is.InRange(2, DisplayObjectClipLayout.BloatBulkFrameCount),
                        "phase " + phase + " step " + step);
                }
            }
        }

        /// <summary>A one-row clip set with the named states carrying frames.</summary>
        static AnimationSet ClipSet(params (string As3Id, int Length)[] states)
        {
            var set = new AnimationSet();
            for (int i = 0; i < states.Length; i++)
            {
                set.TrySet(states[i].As3Id, new AnimationFrame
                {
                    row = 0,
                    length = states[i].Length,
                    firstFrame = i,
                    returnFrame = i,
                    frameStep = 1f,
                    replay = true,
                });
            }

            return set;
        }
    }

    /// <summary>
    /// Pins the call sites the arithmetic above cannot reach: <c>UnitSpriteImporter</c> and
    /// <c>UnitDataImporter</c> live in <c>PFE.Editor</c>, which this assembly does not reference, so
    /// "the rule exists" and "the importer asks it" are two different facts and only the second one
    /// fixes the units.
    /// </summary>
    [TestFixture]
    public class DisplayObjectClipImporterWiringLintTests
    {
        const string SpriteImporterPath = "Editor/Importers/UnitSpriteImporter.cs";
        const string UnitImporterPath = "Editor/Importers/UnitDataImporter.cs";

        [Test]
        public void TheDataImporter_AsksBeforeOverwritingBakedAnimations()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnitImporterPath), "private static void Run(bool overwriteExisting");

            Assert.That(body, Does.Contain("DisplayObjectClipLayout.ShouldPreserveExistingAnimations("),
                "writing the parse result unconditionally is the defect: a vclass unit has no <blit> " +
                "rows, so the empty result deleted the clip's states on the second import run.");

            Assert.That(body, Does.Contain("if (!DisplayObjectClipLayout.ShouldPreserveExistingAnimations("),
                "the guard is the negated test, with the write in its `if` arm: a positive test would " +
                "skip the units that genuinely have rows.");

            int guard = body.IndexOf("ShouldPreserveExistingAnimations(", System.StringComparison.Ordinal);
            int write = body.IndexOf("anim.Animations", System.StringComparison.Ordinal);

            Assert.That(write, Is.GreaterThan(guard),
                "the write must come after the decision, or the guard protects nothing.");
        }

        [Test]
        public void TheSpriteImporter_CompositesStateFramesThroughTheCanvasRule()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SpriteImporterPath), "static DisplayClipImportResult ImportDisplayClip(");

            Assert.That(body, Does.Contain("DisplayObjectClipLayout.StateFrameCanvas("),
                "the osn render holds the child's frame 1, so compositing child frame 2 over it leaves " +
                "a ghost. The canvas choice has to go through the tested rule.");
            Assert.That(body, Does.Contain("ClipFrame"),
                "the planned frames still carry the base render for the offset measurement");
        }

        [Test]
        public void TheSpriteImporter_ReplaysThroughTheStopRule()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SpriteImporterPath), "static bool WriteClipFrames(");

            Assert.That(body, Does.Contain("DisplayObjectClipLayout.ShouldReplayState(unit.id, as3Id)"),
                "a hard `replay = true` makes a clipped death loop, which stands the boss back up.");
            Assert.That(body, Does.Not.Contain("replay = true"),
                "the row's replay flag must be decided, not assumed.");
        }

        [Test]
        public void TheSpriteImporter_KeepsABakedSheetWhenAClipIsRefused()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SpriteImporterPath), "static bool ImportVisual(");

            Assert.That(body, Does.Contain("DisplayObjectClipLayout.PreserveExistingSheet("),
                "an over-budget or labelled-timeline clip must not fall through to the outer-frame " +
                "path, which collapses a baked multi-frame sheet to a one-frame still.");
        }

        [Test]
        public void TheSpriteImporter_BakesTheEmitterClip()
        {
            string source = SourceLint.ReadStripped(SpriteImporterPath);

            Assert.That(source, Does.Contain("ImportBloatEmitterClip("),
                "visualBloatEmitter has no `osn` child, so the nested bloat_bulk animation is only " +
                "reachable from a dedicated pass.");
            Assert.That(source, Does.Contain("DisplayObjectClipLayout.BloatBulkFrame("),
                "the 55 -> 2 wrap is the clip's own script; deriving it locally would drift.");
            Assert.That(source, Does.Contain("DisplayObjectClipLayout.BloatBulkPhase("),
                "the sixteen phases must come from the tested stagger, or re-imports are not identical.");
        }
    }

    /// <summary>
    /// Pins the baked state rows actually written to the unit assets on disk, because a rule that
    /// exists in the importer is only useful if the data carries its result.
    /// </summary>
    [TestFixture]
    public class DisplayObjectClipAssetFileTests
    {
        static string ReadUnitAsset(string unitId)
        {
            string path = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data",
                "Resources", "Units", unitId + ".asset");
            Assert.IsTrue(File.Exists(path), "Missing unit asset: " + path);
            return File.ReadAllText(path);
        }

        static int SheetColumns(string asset)
        {
            Match m = Regex.Match(asset, @"^  spriteSheetColumns: (\d+)\s*$", RegexOptions.Multiline);
            Assert.IsTrue(m.Success, "spriteSheetColumns missing");
            return int.Parse(m.Groups[1].Value);
        }

        static int SheetEntryCount(string asset)
        {
            Match list = Regex.Match(asset,
                @"^  spriteSheet:\r?\n((?:  - \{fileID: 21300000, guid: [0-9a-f]{32}, type: 3\}\r?\n)+)",
                RegexOptions.Multiline);
            Assert.IsTrue(list.Success, "spriteSheet list missing or empty");
            return Regex.Matches(list.Groups[1].Value, @"guid:").Count;
        }

        static string StateRow(string asset, string state)
        {
            Match m = Regex.Match(asset,
                @"^    " + Regex.Escape(state) + @":\r?\n((?:      .*\r?\n){7})",
                RegexOptions.Multiline);
            Assert.IsTrue(m.Success, state + " row missing from animations");
            return m.Groups[1].Value;
        }

        static int Field(string row, string name)
        {
            Match m = Regex.Match(row, @"^\s+" + name + @":\s*(-?\d+)\s*$", RegexOptions.Multiline);
            Assert.IsTrue(m.Success, name + " missing from animation row");
            return int.Parse(m.Groups[1].Value);
        }

        [Test]
        public void BloatAndEbloatStayRows_FillTheirOneRowSheet()
        {
            var units = new List<string> { "ebloat" };
            for (int i = 0; i <= 10; i++)
            {
                units.Add("bloat" + i);
            }

            foreach (string unitId in units)
            {
                string asset = ReadUnitAsset(unitId);
                int columns = SheetColumns(asset);

                Assert.That(columns, Is.GreaterThan(0), unitId);
                Assert.That(SheetEntryCount(asset), Is.EqualTo(columns), unitId + " spriteSheet length");

                string stay = StateRow(asset, "stay");
                Assert.That(Field(stay, "row"), Is.EqualTo(0), unitId);
                Assert.That(Field(stay, "firstFrame"), Is.EqualTo(0), unitId);
                Assert.That(Field(stay, "length"), Is.EqualTo(columns),
                    unitId + " stay must cover the whole one-row sheet");
                Assert.That(Field(stay, "frameStep"), Is.EqualTo(1), unitId);
                Assert.That(Field(stay, "replay"), Is.EqualTo(1), unitId);
            }
        }

        [Test]
        public void Bloodwings_KeepTheirStateRows_AndDeathDoesNotReplay()
        {
            string[] units = { "bloodwing", "bloodwing2" };

            foreach (string unitId in units)
            {
                string asset = ReadUnitAsset(unitId);
                int columns = SheetColumns(asset);
                Assert.That(columns, Is.EqualTo(28), unitId + " columns");

                Assert.That(Field(StateRow(asset, "stay"), "length"), Is.EqualTo(1), unitId);
                Assert.That(Field(StateRow(asset, "fly"), "firstFrame"), Is.EqualTo(1), unitId);
                Assert.That(Field(StateRow(asset, "fly"), "length"), Is.EqualTo(6), unitId);
                Assert.That(Field(StateRow(asset, "attack"), "firstFrame"), Is.EqualTo(7), unitId);
                Assert.That(Field(StateRow(asset, "attack"), "length"), Is.EqualTo(1), unitId);
                Assert.That(Field(StateRow(asset, "die"), "firstFrame"), Is.EqualTo(8), unitId);
                Assert.That(Field(StateRow(asset, "die"), "length"), Is.EqualTo(20), unitId);
                Assert.That(Field(StateRow(asset, "die"), "replay"), Is.EqualTo(0),
                    unitId + " die is clipped with stop(); replaying it stands the corpse back up");
                Assert.That(Field(StateRow(asset, "fly"), "replay"), Is.EqualTo(1), unitId);
            }
        }

        [Test]
        public void ClippedBossStates_AreNotReplayed_WhileFishDeathStillLoops()
        {
            Assert.That(Field(StateRow(ReadUnitAsset("bossnecr"), "die"), "replay"), Is.EqualTo(0));
            Assert.That(Field(StateRow(ReadUnitAsset("bossnecr"), "cast"), "replay"), Is.EqualTo(0));
            Assert.That(Field(StateRow(ReadUnitAsset("bossraider"), "die"), "replay"), Is.EqualTo(0));
            Assert.That(Field(StateRow(ReadUnitAsset("bossraider1"), "die"), "replay"), Is.EqualTo(0));

            Assert.That(Field(StateRow(ReadUnitAsset("fish1"), "die"), "replay"), Is.EqualTo(1));
            Assert.That(Field(StateRow(ReadUnitAsset("fish2"), "die"), "replay"), Is.EqualTo(1));
            Assert.That(Field(StateRow(ReadUnitAsset("fish3"), "die"), "replay"), Is.EqualTo(1));
        }

        [Test]
        public void EveryRestoredStateRow_FitsItsOneRowSheet()
        {
            var units = new List<string>
            {
                "moon", "roller", "roller2", "spritebot", "transmitter", "vortex", "ebloat",
                "bloodwing", "bloodwing2", "fish1", "fish2", "fish3", "msp",
                "robobrain", "sentinel", "bossraider", "bossraider1", "bossnecr",
            };
            for (int i = 0; i <= 10; i++)
            {
                units.Add("bloat" + i);
            }

            string[] states =
            {
                "stay", "walk", "trot", "run", "jump", "die", "death", "fall", "sit", "fly",
                "dig", "swim", "crawl", "climb", "preAttack", "attack", "derg", "super",
                "bac", "cast", "drag", "transform",
            };

            foreach (string unitId in units)
            {
                string asset = ReadUnitAsset(unitId);
                int columns = SheetColumns(asset);
                Assert.That(SheetEntryCount(asset), Is.EqualTo(columns), unitId + " spriteSheet length");

                foreach (string state in states)
                {
                    string row = StateRow(asset, state);
                    int length = Field(row, "length");
                    int first = Field(row, "firstFrame");
                    if (length > 0)
                    {
                        Assert.That(first + length, Is.LessThanOrEqualTo(columns),
                            unitId + "." + state + " runs past the sheet (" + first + "+" + length +
                            " > " + columns + ")");
                    }
                }
            }
        }
    }
}
