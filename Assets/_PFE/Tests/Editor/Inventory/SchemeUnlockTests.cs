using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Crafting;
using PFE.Systems.Inventory;

namespace PFE.Tests.Editor.Inventory
{
    /// <summary>
    /// Pins AS3 <c>Invent.take</c>'s <c>L_SCHEME</c> branch (<c>Invent.as:1139-1146</c>): a looted
    /// <c>s_&lt;id&gt;</c> scheme creates the scheme-only weapon (<c>respect = 3</c>) or the unbuilt
    /// armour (<c>lvl = -1</c>) so the workbench can list its recipe, and schemes/spells never stack
    /// past one (<c>Invent.plus</c>, <c>:1345-1348</c>).
    /// </summary>
    [TestFixture]
    public class SchemeUnlockTests
    {
        private ItemDefinition _weaponScheme;
        private ItemDefinition _armorScheme;
        private ItemDefinition _soupScheme;
        private ItemDefinition _spell;
        private WeaponDefinition _weapon;
        private ItemDefinition _armor;

        [SetUp]
        public void Setup()
        {
            _weaponScheme = ScriptableObject.CreateInstance<ItemDefinition>();
            _weaponScheme.itemId = "s_hsword";
            _weaponScheme.legacyTip = "scheme";
            _weaponScheme.type = ItemType.Misc;

            _armorScheme = ScriptableObject.CreateInstance<ItemDefinition>();
            _armorScheme.itemId = "s_chitin";
            _armorScheme.legacyTip = "scheme";
            _armorScheme.type = ItemType.Misc;

            _soupScheme = ScriptableObject.CreateInstance<ItemDefinition>();
            _soupScheme.itemId = "s_soup";
            _soupScheme.legacyTip = "scheme";
            _soupScheme.type = ItemType.Misc;

            _spell = ScriptableObject.CreateInstance<ItemDefinition>();
            _spell.itemId = "sp_blast";
            _spell.legacyTip = "spell";
            _spell.type = ItemType.Spell;

            _weapon = ScriptableObject.CreateInstance<WeaponDefinition>();
            _weapon.weaponId = "hsword";
            _weapon.maxDurability = 200;

            _armor = ScriptableObject.CreateInstance<ItemDefinition>();
            _armor.itemId = "chitin";
            _armor.type = ItemType.Equipment;
            _armor.armorHP = 100;
            _armor.armourLevels = new[] { new EquipmentData() };
        }

        [TearDown]
        public void Teardown()
        {
            Object.DestroyImmediate(_weaponScheme);
            Object.DestroyImmediate(_armorScheme);
            Object.DestroyImmediate(_soupScheme);
            Object.DestroyImmediate(_spell);
            Object.DestroyImmediate(_weapon);
            Object.DestroyImmediate(_armor);
        }

        private static GameInventory BagWith(WeaponDefinition weapon, ItemDefinition armor)
        {
            return new GameInventory
            {
                WeaponDefinitionResolver = id => id == "hsword" ? weapon : null,
                ArmorDefinitionResolver = id => id == "chitin" ? armor : null,
            };
        }

        [Test]
        public void LootedWeaponScheme_CreatesSchemeOnlyWeaponAtFullCondition()
        {
            GameInventory bag = BagWith(_weapon, _armor);

            Assert.IsTrue(bag.AddItem(_weaponScheme, 1));

            GameWeaponInstance weapon = bag.GetWeapon("hsword");
            Assert.IsNotNull(weapon, "s_hsword must create the hsword weapon row");
            Assert.AreEqual(WeaponRespect.SchemeOnly, weapon.Respect, "AS3 addWeapon(..., respect = 3)");
            Assert.AreEqual(200f, weapon.CurrentHealth, "16777215 clamps to the weapon's max hp");
            Assert.AreEqual(200f, weapon.MaxHealth);

            var recipe = new CraftingRecipe("s_hsword", "hsword", "work", "repair", 1, 1, "",
                new PFE.Systems.Items.CraftMaterialRow[0]);
            var facts = new CraftTargetFacts(true, false, 1, weapon.Respect, 0, "", false, 0);
            Assert.IsNotNull(CraftingRules.Admit(recipe, facts, 5),
                "the workbench lists a weapon recipe only while respect == 3");
        }

        [Test]
        public void LootedArmorScheme_CreatesUnbuiltArmorAtLevelMinusOne()
        {
            GameInventory bag = BagWith(_weapon, _armor);

            Assert.IsTrue(bag.AddItem(_armorScheme, 1));

            GameArmorInstance armor = bag.GetArmor("chitin");
            Assert.IsNotNull(armor, "s_chitin must create the chitin armour row");
            Assert.AreEqual(-1, armor.Level, "AS3 addArmor(..., -1) marks the armour known-but-unbuilt");
            Assert.AreSame(_armor, armor.Definition);

            var recipe = new CraftingRecipe("s_chitin", "chitin", "work", "repair", 3, 1, "",
                new PFE.Systems.Items.CraftMaterialRow[0]);
            var facts = new CraftTargetFacts(false, true, -1, WeaponRespect.Active, armor.Level, "", false, 0);
            Assert.IsNotNull(CraftingRules.Admit(recipe, facts, 5),
                "the workbench lists an armour recipe only while lvl < 0");
        }

        [Test]
        public void SchemePickup_DoesNotRecreateOwnedWeaponOrArmor()
        {
            GameInventory bag = BagWith(_weapon, _armor);
            bag.AddWeapon("hsword", 200f, 0, WeaponRespect.Active);
            bag.AddArmor("chitin", 100f, 0);

            bag.AddItem(_weaponScheme, 1);
            bag.AddItem(_armorScheme, 1);

            Assert.AreEqual(WeaponRespect.Active, bag.GetWeapon("hsword").Respect,
                "AS3 guards on weapons[id] == null so an owned weapon keeps its state");
            Assert.AreEqual(0, bag.GetArmor("chitin").Level,
                "AS3 guards on armors[id] == null so a built armour stays built");
        }

        [Test]
        public void SchemeAndSpellStacks_ClampToOne()
        {
            GameInventory bag = BagWith(_weapon, _armor);

            Assert.IsTrue(bag.AddItem(_soupScheme, 5));
            Assert.AreEqual(1, bag.GetItem("s_soup").Quantity, "Invent.plus clamps scheme stacks to 1");
            bag.AddItem(_soupScheme, 3);
            Assert.AreEqual(1, bag.GetItem("s_soup").Quantity);

            Assert.IsTrue(bag.AddItem(_spell, 4));
            Assert.AreEqual(1, bag.GetItem("sp_blast").Quantity, "Invent.plus clamps spell stacks to 1");
            bag.AddItem(_spell, 2);
            Assert.AreEqual(1, bag.GetItem("sp_blast").Quantity);
        }

        [Test]
        public void SchemeWithoutMatchingProduct_CreatesNoWeaponOrArmor()
        {
            GameInventory bag = BagWith(_weapon, _armor);

            Assert.IsTrue(bag.AddItem(_soupScheme, 1));

            Assert.IsNull(bag.GetWeapon("soup"));
            Assert.IsNull(bag.GetArmor("soup"));
            Assert.IsNull(bag.GetWeapon("hsword"));
            Assert.IsNull(bag.GetArmor("chitin"));
        }
    }
}
