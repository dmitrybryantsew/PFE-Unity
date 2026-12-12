using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.UnitSprite
{
    /// <summary>
    /// Pins the two things that kept <b>21 units</b> on the bitmap's flat <c>10 px</c> anchor: which
    /// name the runtime asks for, and whether the table answers for a frame the exporter rounded.
    ///
    /// <para><b>The bug, in one line each.</b> <c>UnitSpriteAnchor.ApplyResolved</c> only consulted
    /// <see cref="VisualSpriteOrigins"/> when <c>UnitDefinition.visualClassName</c> was set — but only
    /// a minority of units declare it. The rest are named by convention (<c>bloat7</c>) or by the
    /// oracle's own <c>"vis" + id</c> (<c>UnitTrap.as:22</c>), so they kept the sheet rule: the bear
    /// trap hung a pixel above the floor, the 394 px trigger can floated ~140 px in the air, and
    /// <c>spectre</c> (88.95 px) sat 79 px too high.</para>
    ///
    /// <para><b>And a second gate behind the first.</b> Adding the names alone is not enough: the
    /// aspect check is <i>relative</i>, so one truncated pixel on a 40x5 pressure plate is a 3 % "crop
    /// change" and the entry is refused anyway. The frames below are the measured exports, so the
    /// numbers are the ones the game will draw.</para>
    /// </summary>
    [TestFixture]
    public class VisualSpriteOriginsTests
    {
        // ── The ±1 px rounding gate ──────────────────────────────────────────────────────────────

        /// <summary>
        /// The bear trap: exported 40x20, solved against 40.1x20.8 — 3.67 % in aspect, and every bit
        /// of it integer truncation. Its anchor is 1.02 px up, so the trap sits on the floor.
        /// </summary>
        [Test]
        public void BearTrap_IsAnchored_EvenThoughItsFrameIsThreePercentOffInAspect()
        {
            float entryAspect = 40.1f / 20.8f;
            float frameAspect = 40f / 20f;
            Assert.That(Mathf.Abs(frameAspect - entryAspect),
                Is.GreaterThan(VisualSpriteOrigins.AspectTolerance * entryAspect),
                "precondition: the aspect test alone REFUSES this frame — that is the bug being fixed. " +
                "If this stops holding, the test below no longer proves the rounding rule is needed.");

            bool found = VisualSpriteOrigins.TryGetFeetGap("vismtrap", 40f, 20f, out float feetGap);

            Assert.IsTrue(found, "vismtrap must be in the table (the generator emits `vis` + id) and its " +
                                 "40x20 export must be accepted as the same canvas truncated.");
            Assert.That(feetGap, Is.EqualTo(0.98f).Within(0.01f),
                "1.02 px solved against a 20.8 px canvas, drawn in a 20 px frame. A value of 10 here " +
                "means the bitmap rule ran — the trap floats a pixel above the floor.");
        }

        /// <summary>
        /// The pressure plate: 40x5 exported against a 40.0x5.2 canvas. Two pixels of height make the
        /// relative aspect bound useless, which is why the rule is a pixel count and not a percentage.
        /// </summary>
        [Test]
        public void PressurePlate_FivePixelsTall_IsAnchored()
        {
            bool found = VisualSpriteOrigins.TryGetFeetGap("vistrigplate", 40f, 5f, out float feetGap);

            Assert.IsTrue(found, "a 40x5 frame against a 40.0x5.2 canvas is the same crop; refusing it " +
                                 "left the plate 8.35 px too high (10 vs 1.65).");
            Assert.That(feetGap, Is.EqualTo(1.59f).Within(0.01f));
        }

        /// <summary>
        /// The ridge: 11x25 against 11.9x25.0 — 7.17 % in aspect, the worst truncation artefact in the
        /// table, and still not a crop change (it is 0.9 px narrower).
        /// </summary>
        [Test]
        public void NarrowRidge_IsAnchored_AndKeepsItsHorizontalOrigin()
        {
            Assert.IsTrue(VisualSpriteOrigins.TryGet("vistrigridge", 11f, 25f, out Vector2 anchor),
                "a frame 0.9 px narrower than the solved canvas is the same canvas truncated.");

            Assert.That(anchor.y, Is.EqualTo(0f).Within(0.01f), "the ridge's origin is on its bottom edge");
            Assert.That(anchor.x, Is.EqualTo(6.42f).Within(0.01f),
                "6.95 px of a 11.9 px canvas, rescaled to 11 px. The ridge is not centred — AS3 puts " +
                "the symbol's own origin there.");
        }

        // ── The units that were missing from the table entirely ──────────────────────────────────

        /// <summary>
        /// The rounding allowance is <b>exactly one pixel</b>, and this pins both sides of the boundary.
        ///
        /// <para>Without the two-pixel half, the constant can be widened to 2 and every other test still
        /// passes — the three crop mismatches in the table are tens of pixels out, so they stay refused
        /// however generous the allowance becomes. A widening that silently accepts a 2 px crop change
        /// would then be invisible, which is the same class of defect as the one being fixed.</para>
        /// </summary>
        [Test]
        public void TheRoundingAllowanceIsExactlyOnePixel()
        {
            // One pixel over on each axis: still the same canvas, truncated.
            Assert.IsTrue(VisualSpriteOrigins.TryGet("vismtrap", 41f, 21f, out _),
                "40.1 x 20.8 solved, 41 x 21 drawn — within a pixel on both axes, so the same crop.");

            // 1.9 px and 2.0 px over: past the allowance, and 4.45 % apart in aspect, so it is refused
            // as a different crop. Two pixels would let this through.
            Assert.IsFalse(VisualSpriteOrigins.TryGet("vismtrap", 42f, 22.8f, out _),
                "the allowance is one pixel, not two. A frame 1.9 px wider than the solved canvas is " +
                "not truncation of that canvas — at that point the aspect test is the only thing " +
                "separating a rounding artefact from a re-cropped symbol, and it must still apply.");
        }

        /// <summary>
        /// The 394 px trigger can. This is the loudest one: its anchor is 150.76 px above its bottom
        /// edge, so the bitmap rule drew it <b>140 px into the air</b>.
        /// </summary>
        [Test]
        public void TriggerCan_AnchorsNearItsTop_NotTenPixels()
        {
            Assert.IsTrue(VisualSpriteOrigins.TryGetFeetGap("vistrigcans", 394f, 394f, out float feetGap));

            Assert.That(feetGap, Is.EqualTo(150.53f).Within(0.05f),
                "150.76 px solved against a 394.6 px canvas, drawn at 394. The bitmap rule's flat 10 " +
                "would put the can 140 px in the air, which is the report this fixes.");
        }

        /// <summary>A wall segment's origin is 15 px up, not 10 — a 5 px seam at every join.</summary>
        [Test]
        public void WallSegment_AnchorsFifteenPixelsUp()
        {
            Assert.IsTrue(VisualSpriteOrigins.TryGetFeetGap("vismwall", 40f, 150f, out float feetGap));

            Assert.That(feetGap, Is.EqualTo(15f).Within(0.01f));
        }

        /// <summary>
        /// Every unit `vis{id}` symbol must be in the table. This is the guard on the generator's
        /// filter: it used to skip every name that did not start with <c>visual</c>, which excluded
        /// this whole family — and the table is generated, so a hand-edit is not an option.
        /// </summary>
        [Test]
        public void EveryUnitVisSymbolIsInTheTable()
        {
            string[] symbols =
            {
                "visdamexpl1", "visdamgren", "visdamshot", "visencl", "vismtrap",
                "vismwall", "vistrigcans", "vistriglaser", "vistrigplate", "vistrigridge",
            };

            foreach (string symbol in symbols)
            {
                Assert.IsTrue(VisualSpriteOrigins.TryGetEntry(symbol, out _),
                    $"{symbol} is missing from VisualSpriteOrigins. The generator derives these from " +
                    "`vis` + the unit id; a `startswith(\"visual\")` filter drops all ten of them, and " +
                    "the table is generated, so hand-adding the entry is not the fix.");
            }

            // The negative control. Without it the loop above is satisfiable by a lookup that answers
            // for every name, which is exactly the shape of a test that cannot fail.
            Assert.IsFalse(VisualSpriteOrigins.TryGetEntry("visNotASymbol", out _),
                "TryGetEntry must refuse a name the table does not carry, or the presence assertions " +
                "above prove nothing.");
            Assert.IsFalse(VisualSpriteOrigins.TryGetEntry(null, out _),
                "a null name is not an entry.");
        }

        // ── What must NOT change ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Three entries describe a genuinely different crop than the frame on disk, and the rounding
        /// rule must not swallow them. Each is tens of pixels out, so the anchor solved for the old
        /// crop would be wrong — falling back to the bitmap rule is the safe answer.
        /// </summary>
        [Test]
        public void RealCropMismatches_AreStillRefused()
        {
            // scythe: 47.8x61.2 solved, 58x61 exported — 10.2 px wider.
            Assert.IsFalse(VisualSpriteOrigins.TryGet("visualScythe", 58f, 61f, out _),
                "visualScythe is a real crop change (21.6 %). Accepting it would anchor the scythe " +
                "from the wrong edge of a canvas it does not fill.");

            // moon: 70.2x76.2 solved, 98x101 exported.
            Assert.IsFalse(VisualSpriteOrigins.TryGet("visualMoon", 98f, 101f, out _),
                "visualMoon is 27.8 px wider than the solved canvas — a different crop, not rounding.");

            // sentinel: 573.8x628.9 solved, 140x148 exported (a different export zoom entirely).
            Assert.IsFalse(VisualSpriteOrigins.TryGet("visualSentinel2", 140f, 148f, out _),
                "visualSentinel2 disagrees on both axes by hundreds of pixels.");
        }

        /// <summary>
        /// The lookup is case-insensitive because the name usually comes from a <i>folder</i>, and the
        /// folder is a filesystem artefact: <c>ponpon</c>'s art is in <c>visualPonpon/</c> while the
        /// SWF symbol is <c>visualPonPon</c>. An ordinal lookup missed it and the NPC floated 5.3 px.
        /// </summary>
        [Test]
        public void LookupIgnoresCase_BecauseTheNameComesFromAFolder()
        {
            Assert.IsTrue(VisualSpriteOrigins.TryGetFeetGap("visualPonPon", 100f, 98f, out float exact),
                "precondition: the SWF's own spelling must resolve.");

            Assert.IsTrue(VisualSpriteOrigins.TryGetFeetGap("visualPonpon", 100f, 98f, out float derived),
                "the derived name is `visual` + PascalCase(id) = visualPonpon, and the folder carries " +
                "that spelling. A case-sensitive table refuses it and the unit keeps the 10 px rule.");

            Assert.That(derived, Is.EqualTo(exact).Within(0.001f));
            Assert.That(exact, Is.EqualTo(4.63f).Within(0.02f), "4.67 solved against 98.8, drawn at 98");
        }

        // ── The name order ───────────────────────────────────────────────────────────────────────

        [Test]
        public void Candidates_FollowTheImportersOrder()
        {
            // Convention first: bloat7 declares no vclass, so the derived name is the answer.
            CollectionAssert.AreEqual(new[] { "visualBloat7", "visbloat7" },
                UnitVisualNaming.CandidatesFor("bloat7", null));

            // A declared vclass wins over the convention.
            CollectionAssert.AreEqual(new[] { "visualBossNecr", "visualBossnecr", "visbossnecr" },
                UnitVisualNaming.CandidatesFor("bossnecr", "visualBossNecr"));

            // The controller-owned pair sits before the id derivation.
            CollectionAssert.AreEqual(
                new[] { "visualTraining", "visualTrain", "visualTrainArmor", "vistraining" },
                UnitVisualNaming.CandidatesFor("training", null));

            // A trap: the oracle's `vis` + id, then the shared fallback.
            CollectionAssert.AreEqual(new[] { "visualTrigplate", "vistrigplate", "vismtrap" },
                UnitVisualNaming.CandidatesFor("trigplate", null));

            // `mtrap` derives the shared symbol outright, so it appears once, not twice.
            CollectionAssert.AreEqual(new[] { "visualMtrap", "vismtrap" },
                UnitVisualNaming.CandidatesFor("mtrap", null));
        }

        /// <summary>
        /// <c>encl</c> is a trap-family <i>root</i>, not a trap: it composes to a variant before it ever
        /// spawns, so it must keep its unresolved state rather than borrow a bear trap's picture.
        /// </summary>
        [Test]
        public void TheEnclaveRoot_DoesNotBorrowTheTrapFallback()
        {
            CollectionAssert.AreEqual(new[] { "visualEncl", "visencl" },
                UnitVisualNaming.CandidatesFor("encl", null));

            Assert.IsFalse(TrapVisualNaming.UsesSharedTrapFallback("encl"),
                "a bear trap's anchor on the enclave root would hang it from the wrong edge.");
        }

        [Test]
        public void ADeclaredClassIsNotRepeatedWhenItMatchesTheConvention()
        {
            // `visualCaptive` is both the declared class and the derived name; one entry, not two.
            string[] candidates = UnitVisualNaming.CandidatesFor("captive", "visualCaptive");

            Assert.That(candidates[0], Is.EqualTo("visualCaptive"));
            Assert.That(System.Array.IndexOf(candidates, "visualCaptive", 1), Is.LessThan(0));
        }

        [Test]
        public void DegenerateInput_YieldsNoCandidatesRatherThanThrowing()
        {
            Assert.That(UnitVisualNaming.CandidatesFor(null, null), Is.Empty);
            Assert.That(UnitVisualNaming.CandidatesFor(string.Empty, null), Is.Empty);
            Assert.IsNull(UnitVisualNaming.VisualNameFor(null));
            Assert.IsNull(UnitVisualNaming.CodeAssignedVisualFor("notAUnit"));
        }

        // ── The end-to-end question: do the 21 gated units actually get an anchor? ────────────────

        /// <summary>
        /// The measured resting frame of every unit that declares <b>no</b> <c>visualClassName</c> and
        /// has no sheet — the 21 that <c>ApplyResolved</c> used to skip outright. Keyed by unit id with
        /// the exported frame size from <c>Art/Units/Visuals/*/f001.png</c>.
        /// </summary>
        static readonly (string Id, float Width, float Height)[] GatedUnits =
        {
            ("bloat7", 43f, 38f), ("bloat8", 64f, 58f), ("bloat9", 93f, 84f),
            ("captive", 89f, 159f), ("damexpl1", 45f, 40f), ("damgren", 30f, 44f),
            ("damshot", 40f, 47f), ("doctor", 227f, 317f), ("encl", 83f, 45f),
            ("mtrap", 40f, 20f), ("mwall", 40f, 150f), ("ponpon", 100f, 98f),
            ("scythe", 58f, 61f), ("spectre", 224f, 252f), ("training", 62f, 88f),
            ("transmitter", 40f, 40f), ("trigcans", 394f, 394f), ("triglaser", 30f, 45f),
            ("trigplate", 40f, 5f), ("trigridge", 11f, 25f), ("vendor", 228f, 323f),
        };

        /// <summary>
        /// Exactly what <c>UnitSpriteAnchor.ApplyResolved</c> now does: walk the candidates and take the
        /// first one the table can anchor at this frame's size. Twenty of the twenty-one answer; the
        /// twenty-first is a known crop mismatch, not a missing entry.
        /// </summary>
        [Test]
        public void EveryGatedUnitResolvesToAnAnchor_ExceptTheOneKnownCropMismatch()
        {
            var unresolved = new System.Collections.Generic.List<string>();

            foreach ((string id, float width, float height) in GatedUnits)
            {
                string[] candidates = UnitVisualNaming.CandidatesFor(id, null);
                bool anchored = false;
                string used = null;

                foreach (string candidate in candidates)
                {
                    if (VisualSpriteOrigins.TryGetFeetGap(candidate, width, height, out _))
                    {
                        anchored = true;
                        used = candidate;
                        break;
                    }
                }

                if (!anchored)
                {
                    unresolved.Add(id);
                }
                else
                {
                    Assert.That(used, Is.Not.Null);
                    // A unit that resolved to the shared trap fallback would be drawing someone else's
                    // art; only the trap family may, and none of those are in this list by accident.
                    if (used == TrapVisualNaming.SharedTrapSymbol)
                    {
                        Assert.That(TrapVisualNaming.UsesSharedTrapFallback(id), Is.True,
                            $"{id} resolved to {used} but is not in the trap family.");
                    }
                }
            }

            CollectionAssert.AreEqual(new[] { "scythe" }, unresolved,
                "Every gated unit must now reach a DisplayObject anchor except `scythe`, whose entry " +
                "was solved against a 47.8 px canvas while 58 px is exported — a genuine crop " +
                "mismatch that falls back to the bitmap rule on purpose. If this list grows, a " +
                "candidate name or a table entry went missing; if it shrinks, scythe's crop was fixed " +
                "and this expectation should be tightened.");
        }
    }

    /// <summary>
    /// Pins the two <b>call sites</b> the numbers above cannot reach: that the runtime asks
    /// <see cref="UnitVisualNaming"/> for the name instead of requiring a declared class, and that the
    /// importer has no second copy of the derivation left to drift from it.
    ///
    /// <para><b>Why a source lint.</b> <c>ApplyResolved</c> takes a <see cref="SpriteRenderer"/> and a
    /// <see cref="Sprite"/>, so every fixture that calls it dies on an <c>ECall</c> outside the editor.
    /// The arithmetic is covered above; the <i>wiring</i> — which is what was actually broken — is only
    /// observable in the source.</para>
    /// </summary>
    [TestFixture]
    public class VisualSpriteOriginsWiringLintTests
    {
        const string AnchorPath = "Entities/Units/UnitSpriteAnchor.cs";
        const string ImporterPath = "Editor/Importers/UnitSpriteImporter.cs";

        static string ApplyResolvedBody()
        {
            return SourceLint.MethodBody(
                SourceLint.ReadStripped(AnchorPath),
                "public static void ApplyResolved(SpriteRenderer visualRenderer, Sprite sprite,");
        }

        /// <summary>
        /// The bug: the table was consulted only when the unit declared its class, which excluded 21
        /// units that are named by convention or by <c>"vis" + id</c>.
        /// </summary>
        [Test]
        public void ApplyResolved_ResolvesTheName_InsteadOfRequiringADeclaredClass()
        {
            string body = ApplyResolvedBody();

            Assert.That(body, Does.Contain("UnitVisualNaming.CandidatesFor("),
                "ApplyResolved must ask UnitVisualNaming for the candidate names. Without this the " +
                "table is only reached by units that declare `visualClassName` — the 21 units this " +
                "fix is about are exactly the ones that do not.");

            Assert.That(body, Does.Not.Contain("string.IsNullOrEmpty(definition.visualClassName)"),
                "the declared-class gate is the bug: `visualClassName` is only written when the room " +
                "XML has a `<vis vclass=…/>`, so gating on it skips every derived name. It is still " +
                "read — as a candidate — but it must not decide whether the table is consulted.");
        }

        /// <summary>
        /// A sheet-blitted unit's sprite is a <i>cell</i>, and the bitmap rule plus the declared
        /// <c>sprDX</c>/<c>sprDY</c> is the oracle's answer for a cell. Anchoring a cell by a
        /// DisplayObject entry would be a new bug in the units that work today.
        /// </summary>
        [Test]
        public void ApplyResolved_ExcludesSheetBlittedUnits()
        {
            string body = ApplyResolvedBody();

            Assert.That(body, Does.Contain("string.IsNullOrEmpty(definition.spriteSheetId)"),
                "a unit drawn from a sheet must keep the bitmap rule; its `sprite.rect` is a cell, " +
                "not a DisplayObject frame, so no table entry describes it.");
        }

        /// <summary>
        /// The candidate loop must run <b>before</b> the fallback, or the fallback always wins and the
        /// resolution is dead code that still reads as correct.
        /// </summary>
        [Test]
        public void ApplyResolved_ResolvesBeforeFallingBackToTheBitmapRule()
        {
            string body = ApplyResolvedBody();

            int candidates = body.IndexOf("UnitVisualNaming.CandidatesFor(", System.StringComparison.Ordinal);
            int fallback = body.IndexOf("ApplyTo(", System.StringComparison.Ordinal);

            Assert.That(candidates, Is.GreaterThanOrEqualTo(0));
            Assert.That(fallback, Is.GreaterThan(candidates),
                "`ApplyTo` is the bitmap-rule fallback. If it comes first, every unit takes it and the " +
                "anchor table is never consulted — the same defect with more code in front of it.");
        }

        /// <summary>
        /// One derivation, not two. The importer decides which symbol to export and the runtime decides
        /// where to anchor it; if they derive the name separately they can disagree, which is a unit
        /// imported from one picture and anchored by another.
        /// </summary>
        [Test]
        public void TheImporter_UsesTheSharedDerivation_AndKeepsNoCopy()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ImporterPath),
                "static string[] ResolveVisualNames(UnitDefinition unit, Result result)");

            Assert.That(body, Does.Contain("UnitVisualNaming.VisualNameFor("),
                "the `visual{Id}` convention must come from UnitVisualNaming, so the importer and the " +
                "runtime cannot derive different names for the same unit.");

            Assert.That(body, Does.Contain("UnitVisualNaming.CodeAssignedVisualFor("),
                "the controller-owned table (`training`) moved to UnitVisualNaming; a second copy here " +
                "would drift from it.");

            Assert.That(body, Does.Not.Contain("ToUpperInvariant"),
                "an inlined `visual` + PascalCase(id) derivation is the copy this moved away from. " +
                "Pinning the call above is not enough on its own: a file can call the shared helper " +
                "and still build the name by hand somewhere else in the same method.");
        }
    }
}
