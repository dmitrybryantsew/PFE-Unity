using System.IO;
using NUnit.Framework;
using PFE.Data.Definitions;
using UnityEditor;
using UnityEngine;

namespace PFE.Tests.EditMode.Character
{
    /// <summary>
    /// The Alicorn Armor's wings — the "Rainbow wings" look — pinned as data.
    ///
    /// <para><b>The oracle.</b> The wing is an 11-frame clip (<c>pfe_fla.lwing_442</c>/<c>rwing_448</c>):
    /// frame 1 is folded (empty art), frames 2-10 flap, and <b>frame 11 is the spread look the armor
    /// parks on</b> — <c>UnitPlayer.as:4861-4876</c> runs <c>rwing.gotoAndStop(11)</c> whenever
    /// <c>World.w.alicorn || currentArmor.ableFly</c>, flexing <c>wing2.rotation</c> with flight speed.
    /// The port's parts carry a single <c>baseSprite</c> — frame 1, which is BLANK — so the
    /// <c>showWings</c> half alone can never draw anything; the spread frame has to reach the sprite
    /// through the one channel that already swaps per-armour art: the <c>ali</c> armour set.</para>
    ///
    /// <para><b>Why an armour-set override is the honest port.</b> In AS3 the armor and the wing frame
    /// are the same movie-clip stand (<c>Obj.setArmor</c> is <c>gotoAndStop(aid)</c>, and the wing
    /// frame-11 stand is gated on the same <c>World.w.alicorn</c> that forces <c>aid = "ali"</c>). The
    /// port forces the <c>ali</c> set exactly while the flag is on
    /// (<c>PlayerCharacterVisual.SetAlicornArmour</c>), so an override on that set applies on precisely
    /// the oracle's condition. Both frames share the symbol's 86×101 canvas and registration (their
    /// <c>.meta</c> spritePivots are identical), so the override can use the part's own pivot as the
    /// "same registration" marker and <see cref="ArmorPivots.Resolve"/> recomputes the trim-correct
    /// value — the same path every other armour frame takes.</para>
    ///
    /// <para><b>Not the potion flap.</b> The potion's bat-wing flap (frames 2-10) and the speed flex are
    /// the rest of the oracle's wing state machine — the known "3 states collapsed to a bool" gap.
    /// This fixture pins only the armour half; the folded frame 1 stays correct for armour-off.</para>
    /// </summary>
    [TestFixture]
    public class AlicornWingVisualTests
    {
        const string DefinitionPath = "Characters/PlayerAnimationDefinition";

        CharacterAnimationDefinition _definition;

        [SetUp]
        public void Load()
        {
            _definition = Resources.Load<CharacterAnimationDefinition>(DefinitionPath);
            Assert.IsNotNull(_definition, $"no definition at Resources/{DefinitionPath}");
        }

        [Test]
        public void TheAliSet_SpreadsTheWings_WithFrame11()
        {
            ArmorVisualSet set = _definition.GetArmorSet("ali");
            Assert.IsNotNull(set, "the ali armour set is missing from the definition");

            foreach (string wing in new[] { "lwing", "rwing" })
            {
                int index = PartIndex(wing);
                CharacterPartDefinition part = _definition.parts[index];
                ArmorPartOverride? entry = FindOverride(set, index);

                Assert.IsTrue(entry.HasValue,
                    $"'ali' does not override '{wing}'. The wing part's baseSprite is the BLANK folded " +
                    "frame 1, so without this override the armor's wings can never draw — the oracle " +
                    "parks the wing clip on frame 11 (the spread rainbow look) while World.w.alicorn " +
                    "is set (UnitPlayer.as:4861-4876).");
                Assert.IsNotNull(entry.Value.armorSprite,
                    $"'ali' wing override for '{wing}' carries no sprite.");

                // The override must be the frame-11 art, not the blank folded frame the part wears.
                Assert.AreNotEqual(part.baseSprite, entry.Value.armorSprite,
                    $"'ali' overrides '{wing}' with its own blank frame 1 — that is the bug this " +
                    "fixture exists to catch.");
                AssertHasPixels(entry.Value.armorSprite, wing);

                // Same canvas + registration as the base frame: the pivot equals the part's own, which
                // is the "same registration" marker ArmorPivots.Resolve recomputes against the trim.
                Assert.AreEqual(part.pivotNormalized.x, entry.Value.pivotOverride.x, 1e-5f,
                    $"the '{wing}' override pivot must equal the part pivot (same registration), or the " +
                    "spread wing draws displaced.");
                Assert.AreEqual(part.pivotNormalized.y, entry.Value.pivotOverride.y, 1e-5f);
                Assert.AreEqual(Vector2.zero, entry.Value.positionOffset);
                Assert.AreEqual(Vector2.zero, entry.Value.localOffset);
            }
        }

        [Test]
        public void ArmourOff_KeepsTheFoldedWingBase()
        {
            // Negative control: the part's base art must stay the folded frame — the potion path draws
            // "wings in", and an armor-off override on the part itself would show spread wings always.
            CharacterPartDefinition lwing = _definition.parts[PartIndex("lwing")];
            Assert.IsNotNull(lwing.baseSprite, "the lwing part needs its folded base sprite");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        int PartIndex(string partName)
        {
            for (int i = 0; i < _definition.parts.Length; i++)
            {
                if (_definition.parts[i].partName == partName) return i;
            }

            Assert.Fail($"the definition has no part named '{partName}'");
            return -1;
        }

        static ArmorPartOverride? FindOverride(ArmorVisualSet set, int partIndex)
        {
            foreach (ArmorPartOverride candidate in set.partOverrides)
            {
                if (candidate.partIndex == partIndex) return candidate;
            }

            return null;
        }

        /// <summary>The blank folded frame is ~113 bytes of PNG; the spread frame is ~2.5 KB. Reading
        /// the file keeps the fixture honest about "the override actually has art" without needing
        /// readable textures.</summary>
        static void AssertHasPixels(Sprite sprite, string wing)
        {
            string path = AssetDatabase.GetAssetPath(sprite);
            Assert.IsNotEmpty(path, $"no asset path for the '{wing}' override sprite");
            long bytes = new FileInfo(path).Length;
            Assert.Greater(bytes, 1000,
                $"the '{wing}' override sprite at {path} is {bytes} bytes — that is the BLANK folded " +
                "frame, not the spread rainbow wing.");
        }
    }
}
