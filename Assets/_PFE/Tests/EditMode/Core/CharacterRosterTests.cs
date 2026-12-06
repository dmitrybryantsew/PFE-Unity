using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Character;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The two built-in test characters, asserted value for value.
    ///
    /// <para><b>Why this is an executable fixture and not a lint.</b> <see cref="CharacterSeedSpec"/>
    /// deliberately holds no UnityEngine type, so the offline harness compiles it from source and runs
    /// these assertions outside the editor. The preset a player picks in the menu is therefore the same
    /// object this file checks — not a hand-copied table that can drift from the one that ships.</para>
    ///
    /// <para><b>What it does not cover.</b> Applying the seed to a live <c>CharacterStats</c> /
    /// <c>GameInventory</c> needs a GameObject and is pinned by
    /// <c>CharacterSelectionWiringLintTests</c> instead. This file's job is "the data is what the brief
    /// said", which is the half that can actually be executed here.</para>
    /// </summary>
    [TestFixture]
    public class CharacterRosterTests
    {
        // ── identity ────────────────────────────────────────────────────────────────────────────

        [Test]
        public void Blackjack_IsTheHostPreset()
        {
            CharacterSeedSpec blackjack = BuiltInCharacterSpecs.Blackjack();

            Assert.AreEqual("anti", blackjack.WeaponId,
                "The host's test character carries the anti-materiel rifle, so a two-machine log can " +
                "tell the host's shots from the client's without reading a peer id.");
            Assert.AreEqual("p50mg", blackjack.AmmoId, "anti feeds on .50 MG.");

            // Literals, not the constants they were built from: `Level == TestLevel` compares a
            // symbol against itself and passes after TestLevel is edited to anything.
            Assert.AreEqual(17, blackjack.Level, "The brief said level 17.");
            Assert.AreEqual(5, blackjack.PerkPoints, "Five unspent perks, for the perk picker that is next.");
            Assert.AreEqual(50_000, blackjack.Caps);
            Assert.IsTrue(blackjack.Validate(out string error), error);
        }

        [Test]
        public void Glory_IsTheClientPreset()
        {
            CharacterSeedSpec glory = BuiltInCharacterSpecs.Glory();

            Assert.AreEqual("plar", glory.WeaponId,
                "The client's test character carries the plasma rifle: a different weapon, ammo type " +
                "and damage type from the host's, so an ammo bug cannot hide behind a shared feed.");
            Assert.AreEqual("energ", glory.AmmoId, "plar feeds on energy cells.");
            Assert.AreEqual(17, glory.Level, "Both test characters are level 17.");
            Assert.IsTrue(glory.Validate(out string error), error);
        }

        [Test]
        public void BothPresets_DifferOnlyInTheirWeapon()
        {
            CharacterSeedSpec blackjack = BuiltInCharacterSpecs.Blackjack();
            CharacterSeedSpec glory = BuiltInCharacterSpecs.Glory();

            Assert.AreEqual(blackjack.Level, glory.Level);
            Assert.AreEqual(blackjack.PerkPoints, glory.PerkPoints);
            Assert.AreEqual(blackjack.Caps, glory.Caps);
            Assert.AreEqual(blackjack.Skills.Count, glory.Skills.Count);
            Assert.AreEqual(blackjack.Items.Count, glory.Items.Count);
            Assert.AreEqual(blackjack.AmmoQuantity, glory.AmmoQuantity);
            Assert.AreNotEqual(blackjack.WeaponId, glory.WeaponId,
                "Two test characters with the same gun cannot tell a gear-replication bug from a " +
                "working one.");

            for (int i = 0; i < blackjack.Skills.Count; i++)
            {
                Assert.AreEqual(blackjack.Skills[i].Id, glory.Skills[i].Id);
                Assert.AreEqual(blackjack.Skills[i].Level, glory.Skills[i].Level);
            }

            for (int i = 0; i < blackjack.Items.Count; i++)
            {
                Assert.AreEqual(blackjack.Items[i].Id, glory.Items[i].Id);
                Assert.AreEqual(blackjack.Items[i].Quantity, glory.Items[i].Quantity);
            }
        }

        // ── the numbers from the brief ──────────────────────────────────────────────────────────

        [Test]
        public void EverySkill_IsAtTwenty()
        {
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();

            Assert.AreEqual(16, spec.Skills.Count,
                "CharacterStats ships 16 skill ids; a preset that lists 15 leaves a skill at zero and " +
                "the character is not 'all skills 20'.");
            Assert.AreEqual(20, spec.CommonSkillLevel(),
                "Every skill must share the level for the picker's 'all skills 20' line to be true.");
            Assert.AreEqual(20, BuiltInCharacterSpecs.TestSkillLevel);
        }

        [Test]
        public void EverySkillId_IsARealCharacterStatsSkill()
        {
            // The ids are duplicated here on purpose: this fixture compiles outside the assembly that
            // owns CharacterStats.AllSkillIds, so the only way to catch a typo is to state the list.
            var expected = new HashSet<string>
            {
                "tele", "melee", "smallguns", "energy", "explosives", "magic",
                "repair", "medic", "lockpick", "science", "sneak", "barter", "survival",
                "attack", "defense", "knowl",
            };

            var actual = new HashSet<string>();
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();
            for (int i = 0; i < spec.Skills.Count; i++)
            {
                actual.Add(spec.Skills[i].Id);
            }

            Assert.IsTrue(actual.SetEquals(expected),
                "Unknown skill id(s): " + string.Join(", ", Difference(actual, expected)));
        }

        [Test]
        public void EveryHealingAndBuffRow_IsGrantedFifty()
        {
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();

            int expectedKinds = BuiltInCharacterSpecs.HealingItemIds.Length +
                                BuiltInCharacterSpecs.BuffItemIds.Length;
            Assert.AreEqual(expectedKinds, spec.Items.Count);

            for (int i = 0; i < spec.Items.Count; i++)
            {
                Assert.AreEqual(50, spec.Items[i].Quantity,
                    "Item '" + spec.Items[i].Id + "' must be granted in a quantity of 50.");
            }

            Assert.AreEqual(expectedKinds * 50, spec.TotalItemUnits());
        }

        [Test]
        public void TheBag_CarriesCapsAndAmmoOnTopOfTheItemRows()
        {
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();

            Assert.AreEqual(50_000, spec.Caps, "Caps are a separate grant from the item rows.");
            Assert.Greater(spec.AmmoQuantity, 0, "The weapon needs rounds beyond its magazine.");

            // Describe() counts the ammo row as a kind, because it is one on the wire and in the bag.
            Assert.That(spec.Describe("Anti-materiel rifle"),
                Does.Contain("Lvl 17").And.Contain("all skills 20").And.Contain("50,000 caps"));
        }

        [Test]
        public void Describe_DoesNotClaimAllSkillsForAMixedSheet()
        {
            // "all skills N" is a claim about the sheet, and CommonSkillLevel() answers -1 for a sheet
            // whose skills differ. Interpolating it directly printed "all skills -1" — a line that
            // reads as a corrupt preset when the preset is merely varied.
            CharacterSeedSpec varied = BuiltInCharacterSpecs.Blackjack();
            varied.Skills[0].Level = BuiltInCharacterSpecs.TestSkillLevel - 1;

            string text = varied.Describe("Anti-materiel rifle");

            Assert.That(text, Does.Not.Contain("-1"),
                "A negative skill level in the summary line is never a true statement about a sheet.");
            Assert.That(text, Does.Contain("mixed"),
                "A sheet whose skills differ must say so rather than claim a level it does not have.");
            Assert.That(text, Does.Not.Contain("all skills"),
                "The claim is false the moment one skill differs, and the line is what the picker shows.");

            // Control: the uniform preset must still make the claim, or "mixed" is a constant.
            Assert.That(BuiltInCharacterSpecs.Blackjack().Describe("Anti-materiel rifle"),
                Does.Contain("all skills 20"));
        }

        [Test]
        public void Describe_AnEmptySheetSaysNoSkillsRatherThanMixed()
        {
            // "No skills" and "skills that differ" are two different facts, and the summary line is
            // the only place either is stated. The empty sheet is the one a brand-new character has.
            CharacterSeedSpec empty = BuiltInCharacterSpecs.Blackjack();
            empty.Skills.Clear();

            string text = empty.Describe("Anti-materiel rifle");

            Assert.That(text, Does.Contain("no skills"),
                "An empty skill list is not a mix; the line must say what the sheet actually holds.");
            Assert.That(text, Does.Not.Contain("mixed"));
            Assert.That(text, Does.Not.Contain("-1"));
        }

        [Test]
        public void NoGrantedItemIdAppearsTwice()
        {
            var seen = new HashSet<string>();
            foreach (string id in BuiltInCharacterSpecs.AllGrantedItemIds())
            {
                Assert.IsTrue(seen.Add(id), "Item id '" + id + "' is listed twice.");
            }

            Assert.AreEqual(seen.Count, BuiltInCharacterSpecs.HealingItemIds.Length +
                                        BuiltInCharacterSpecs.BuffItemIds.Length,
                "Healing and buff lists overlap.");
        }

        [Test]
        public void TheItemSet_IsTheNamedHealingAndBuffRows()
        {
            // Pinned as literals. Every other assertion in this file derives its expected count from
            // the arrays themselves, so deleting a row from the preset would keep them all green while
            // the character silently lost a healing item.
            var expected = new HashSet<string>
            {
                "medic", "firstaid", "hydra", "radx", "antiradin", "antidote",
                "bloodpak", "potHP", "potMP", "radcola", "tmed",
                "potion_might", "potion_speed", "potion_prec", "potion_mage", "potion_shadow",
                "potion_immun", "potion_stim", "potion_elements", "potion_crit", "potion_dexter",
                "potion_chance", "potion_infra", "potion_purif", "potion_rat", "potion_swim",
                "potion_fly", "potion_dskel", "potion_consc", "potion_pink",
            };

            var actual = new HashSet<string>();
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();
            for (int i = 0; i < spec.Items.Count; i++)
            {
                actual.Add(spec.Items[i].Id);
            }

            Assert.IsTrue(actual.SetEquals(expected),
                "Item set differs. Unknown: " + string.Join(", ", Difference(actual, expected)));
        }

        // ── content existence: a typo must fail here, not at spawn ──────────────────────────────

        [Test]
        public void EveryGrantedItemId_ExistsAsAShippedAsset()
        {
            string itemsDirectory = Path.Combine(ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Items");
            Assert.IsTrue(Directory.Exists(itemsDirectory), "Item asset directory missing: " + itemsDirectory);

            var missing = new List<string>();
            foreach (string id in BuiltInCharacterSpecs.AllGrantedItemIds())
            {
                if (!File.Exists(Path.Combine(itemsDirectory, id + ".asset")))
                {
                    missing.Add(id);
                }
            }

            Assert.IsEmpty(missing,
                "These preset item ids have no shipped asset, so the character would start without " +
                "them and the only symptom would be a runtime warning: " + string.Join(", ", missing));
        }

        [Test]
        public void EveryPresetWeapon_ExistsAsAShippedAsset()
        {
            string weaponsDirectory = Path.Combine(ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Weapons");
            Assert.IsTrue(Directory.Exists(weaponsDirectory), "Weapon asset directory missing: " + weaponsDirectory);

            string[] ids = { BuiltInCharacterSpecs.Blackjack().WeaponId, BuiltInCharacterSpecs.Glory().WeaponId };
            for (int i = 0; i < ids.Length; i++)
            {
                Assert.IsTrue(File.Exists(Path.Combine(weaponsDirectory, ids[i] + ".asset")),
                    "Preset weapon '" + ids[i] + "' has no shipped asset.");
            }
        }

        [Test]
        public void EveryPresetAmmoRow_ExistsAsAShippedItemAsset()
        {
            string itemsDirectory = Path.Combine(ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Items");

            string[] ids = { BuiltInCharacterSpecs.Blackjack().AmmoId, BuiltInCharacterSpecs.Glory().AmmoId };
            for (int i = 0; i < ids.Length; i++)
            {
                Assert.IsTrue(File.Exists(Path.Combine(itemsDirectory, ids[i] + ".asset")),
                    "Preset ammo '" + ids[i] + "' has no shipped item asset, so the gun spawns empty " +
                    "and cannot be reloaded.");
            }
        }

        // ── validation: refusals, each one a real way to author a broken preset ─────────────────

        [Test]
        public void Validate_RefusesAnImpossibleSheet()
        {
            AssertRefused(spec => spec.Level = 0, "level 0");
            AssertRefused(spec => spec.Level = 101, "level 101");
            AssertRefused(spec => spec.Caps = -1, "negative caps");
            AssertRefused(spec => spec.PerkPoints = -1, "negative perk points");
            AssertRefused(spec => spec.WeaponId = string.Empty, "no weapon");
            AssertRefused(spec => spec.Skills[0].Level = 101, "skill above 100");
            AssertRefused(spec => spec.Skills[1].Id = spec.Skills[0].Id, "duplicate skill");
            AssertRefused(spec => spec.Items[1].Id = spec.Items[0].Id, "duplicate item");
            AssertRefused(spec => spec.Items[0].Quantity = 0, "zero-quantity item");
            AssertRefused(spec => spec.AmmoId = spec.Items[0].Id, "ammo row duplicated as an item");
        }

        [Test]
        public void Validate_AcceptsTheUnmodifiedPreset()
        {
            // The control for the refusals above: if Validate refused everything, every negative case
            // would pass for the wrong reason.
            Assert.IsTrue(BuiltInCharacterSpecs.Blackjack().Validate(out string blackjackError), blackjackError);
            Assert.IsTrue(BuiltInCharacterSpecs.Glory().Validate(out string gloryError), gloryError);
        }

        [Test]
        public void Clone_IsDeep()
        {
            CharacterSeedSpec original = BuiltInCharacterSpecs.Blackjack();
            CharacterSeedSpec copy = original.Clone();

            copy.Skills[0].Level = 1;
            copy.Items[0].Quantity = 1;
            copy.Caps = 1;

            Assert.AreEqual(20, original.Skills[0].Level, "Clone shares the skill rows.");
            Assert.AreEqual(50, original.Items[0].Quantity, "Clone shares the item rows.");
            Assert.AreEqual(50_000, original.Caps);
        }

        // ── helpers ────────────────────────────────────────────────────────────────────────────

        private static void AssertRefused(System.Action<CharacterSeedSpec> mutate, string what)
        {
            CharacterSeedSpec spec = BuiltInCharacterSpecs.Blackjack();
            mutate(spec);

            Assert.IsFalse(spec.Validate(out string error), "Validate accepted " + what + ".");
            Assert.IsFalse(string.IsNullOrEmpty(error), "Validate refused " + what + " without a reason.");
        }

        private static IEnumerable<string> Difference(HashSet<string> actual, HashSet<string> expected)
        {
            var result = new List<string>();
            foreach (string id in actual)
            {
                if (!expected.Contains(id)) result.Add("+" + id);
            }

            foreach (string id in expected)
            {
                if (!actual.Contains(id)) result.Add("-" + id);
            }

            return result;
        }

        /// <summary>
        /// The Unity project root: the nearest ancestor of the working directory that holds
        /// <c>Assets</c>. Works both under <c>dotnet run</c> from the repo root and under the editor.
        /// </summary>
        private static string ProjectRoot()
        {
            DirectoryInfo directory = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (directory != null)
            {
                if (Directory.Exists(Path.Combine(directory.FullName, "Assets")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            Assert.Fail("No 'Assets' directory above " + Directory.GetCurrentDirectory());
            return null;
        }
    }
}
