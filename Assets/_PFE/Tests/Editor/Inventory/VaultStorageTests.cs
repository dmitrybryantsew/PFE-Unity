using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;

namespace PFE.Tests.Editor.Inventory
{
    /// <summary>
    /// Pins <see cref="VaultStorage"/>'s moves against a real <see cref="GameInventory"/> — the
    /// instance-level half of the vault page's transfer rules.
    ///
    /// <para><b>The defect class this guards.</b> A stash must be a MOVE, not a rebuild: the weapon
    /// that goes into the box is the same object that comes back, with its condition, loaded round,
    /// respect and variant intact — a rebuilt instance would come back repaired, which is a stash
    /// that is also a free repair. The equipped guard is the other half: the gun in the hand and the
    /// plate on the body must refuse to stash, or the loadout and the bag would disagree about what
    /// is worn.</para>
    /// </summary>
    [TestFixture]
    public class VaultStorageTests
    {
        private ItemDefinition _ammo;
        private ItemDefinition _armorDef;
        private WeaponDefinition _weaponDef;

        [SetUp]
        public void Setup()
        {
            _ammo = ScriptableObject.CreateInstance<ItemDefinition>();
            _ammo.itemId = "w10_p";
            _ammo.type = ItemType.Ammo;
            _ammo.inventoryCategory = InventoryCategory.Ammo;
            _ammo.weight = 0.5f;
            _ammo.legacyTip = "a";

            _armorDef = ScriptableObject.CreateInstance<ItemDefinition>();
            _armorDef.itemId = "battlesaddle";
            _armorDef.type = ItemType.Equipment;
            _armorDef.inventoryCategory = InventoryCategory.Apparel;
            _armorDef.weight = 8f;

            _weaponDef = ScriptableObject.CreateInstance<WeaponDefinition>();
            _weaponDef.weaponId = "pistol10";
            _weaponDef.weaponType = WeaponType.Guns;
            _weaponDef.ammoType = "w10";
            _weaponDef.skillLevel = 2;
            _weaponDef.maxDurability = 100;
        }

        [TearDown]
        public void Teardown()
        {
            Object.DestroyImmediate(_ammo);
            Object.DestroyImmediate(_armorDef);
            Object.DestroyImmediate(_weaponDef);
        }

        // ── Weapons ──────────────────────────────────────────────────────────

        [Test]
        public void PutWeapon_MovesTheInstance_OutOfTheBag()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            GameWeaponInstance weapon = bag.AddWeapon("pistol10", health: 80f, ammo: 7,
                respect: WeaponRespect.Favorited);
            weapon.SetLoadedAmmo("w10");

            var vault = new VaultStorage();

            Assert.IsTrue(vault.PutWeapon(bag, "pistol10"));
            Assert.IsNull(bag.GetWeapon("pistol10"), "the bag must no longer hold the stashed weapon");
            Assert.IsTrue(vault.Weapons.ContainsKey("pistol10"));

            // And the take back is THE SAME INSTANCE — condition, rounds and respect survive.
            Assert.IsTrue(vault.TakeWeapon(bag, "pistol10"));
            Assert.AreSame(weapon, bag.GetWeapon("pistol10"));
            Assert.AreEqual(80f, bag.GetWeapon("pistol10").CurrentHealth);
            Assert.AreEqual(7, bag.GetWeapon("pistol10").CurrentAmmo);
            Assert.AreEqual("w10", bag.GetWeapon("pistol10").LoadedAmmoType);
            Assert.AreEqual(WeaponRespect.Favorited, bag.GetWeapon("pistol10").Respect);
            Assert.IsTrue(vault.IsEmpty);
        }

        [Test]
        public void PutWeapon_EquippedWeapon_RefusesAndTouchesNothing()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            bag.AddWeapon("pistol10");
            bag.CurrentWeaponId = "pistol10";

            var vault = new VaultStorage();

            Assert.IsFalse(vault.PutWeapon(bag, "pistol10"),
                "the equipped weapon must not stash — the hand and the bag would disagree");
            Assert.IsNotNull(bag.GetWeapon("pistol10"));
            Assert.IsTrue(vault.IsEmpty);
            Assert.AreEqual("pistol10", bag.CurrentWeaponId);
        }

        [Test]
        public void PutWeapon_NotInBag_OrAlreadyStashed_Refuses()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            var vault = new VaultStorage();

            Assert.IsFalse(vault.PutWeapon(bag, "pistol10"), "nothing to stash");

            bag.AddWeapon("pistol10");
            Assert.IsTrue(vault.PutWeapon(bag, "pistol10"));
            Assert.IsFalse(vault.PutWeapon(bag, "pistol10"), "already in the box");
            Assert.AreEqual(1, vault.Weapons.Count);
        }

        [Test]
        public void TakeWeapon_BagAlreadyHoldsTheId_Refuses()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            bag.AddWeapon("pistol10");
            var vault = new VaultStorage();
            Assert.IsFalse(vault.TakeWeapon(bag, "pistol10"), "the box does not hold it");

            GameWeaponInstance other = bag.AddWeapon("other");
            // Simulate the impossible-but-guarded state: an id on both sides.
            vault.AddWeaponDirect(other);
            Assert.IsFalse(vault.TakeWeapon(bag, "other"), "two live instances of one id cannot merge");
        }

        [Test]
        public void StashAndTakeBack_RecalculatesWeaponMass()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            bag.AddWeapon("pistol10");       // a Guns weapon carries Mass 1 (WeaponDefinition.Mass)
            var vault = new VaultStorage();

            float carried = bag.WeaponMass;
            Assert.AreEqual(1f, carried);

            vault.PutWeapon(bag, "pistol10");
            Assert.AreEqual(0f, bag.WeaponMass, "a stashed weapon stops counting toward the carried mass");

            vault.TakeWeapon(bag, "pistol10");
            Assert.AreEqual(carried, bag.WeaponMass);
        }

        // ── Armour ───────────────────────────────────────────────────────────

        [Test]
        public void PutArmor_MovesTheInstance_WithConditionAndLevelIntact()
        {
            var bag = new GameInventory();
            bag.ArmorDefinitionResolver = _ => _armorDef;
            GameArmorInstance armor = bag.AddArmor("battlesaddle", health: 40f, level: 2);

            var vault = new VaultStorage();

            Assert.IsTrue(vault.PutArmor(bag, "battlesaddle"));
            Assert.IsNull(bag.GetArmor("battlesaddle"));

            Assert.IsTrue(vault.TakeArmor(bag, "battlesaddle"));
            Assert.AreSame(armor, bag.GetArmor("battlesaddle"));
            Assert.AreEqual(40f, bag.GetArmor("battlesaddle").CurrentHealth);
            Assert.AreEqual(2, bag.GetArmor("battlesaddle").Level);
        }

        [Test]
        public void PutArmor_EquippedArmor_RefusesAndTouchesNothing()
        {
            var bag = new GameInventory();
            bag.ArmorDefinitionResolver = _ => _armorDef;
            bag.AddArmor("battlesaddle");
            bag.CurrentArmorId = "battlesaddle";

            var vault = new VaultStorage();

            Assert.IsFalse(vault.PutArmor(bag, "battlesaddle"));
            Assert.IsNotNull(bag.GetArmor("battlesaddle"));
            Assert.IsTrue(vault.IsEmpty);
        }

        // ── Stackables — the chKol port ──────────────────────────────────────

        [Test]
        public void PutItems_MovesTheRequestedSplit()
        {
            var bag = new GameInventory();
            bag.AddItem(_ammo, 30);
            var vault = new VaultStorage();

            Assert.AreEqual(7, vault.PutItems(bag, "w10_p", 7));
            Assert.AreEqual(23, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(7, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void PutItems_ClampedToWhatTheBagHolds()
        {
            // PipPageVault.as:179-181 — `if(param2 > kol) param2 = kol;`
            var bag = new GameInventory();
            bag.AddItem(_ammo, 5);
            var vault = new VaultStorage();

            Assert.AreEqual(5, vault.PutItems(bag, "w10_p", 500));
            Assert.AreEqual(0, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(5, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void TakeItems_ClampedToWhatTheVaultHolds()
        {
            // PipPageVault.as:183-185 — `if(param2 < -vault) param2 = -vault;`
            var bag = new GameInventory();
            bag.AddItem(_ammo, 30);
            bag.GetItem("w10_p").VaultQuantity = 4;
            var vault = new VaultStorage();

            Assert.AreEqual(4, vault.TakeItems(bag, "w10_p", 500));
            Assert.AreEqual(34, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(0, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void PutItems_AllIn_TakesEverythingCarried()
        {
            // The Oracle's itemClick passes int.MAX_VALUE (:229) — the whole stack, no overflow.
            var bag = new GameInventory();
            bag.AddItem(_ammo, 42);
            var vault = new VaultStorage();

            Assert.AreEqual(42, vault.PutItems(bag, "w10_p", int.MaxValue));
            Assert.AreEqual(0, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(42, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void TakeItems_AllOut_TakesEverythingStored()
        {
            // The Oracle's itemRightClick passes 0 (:239-243).
            var bag = new GameInventory();
            bag.AddItem(_ammo, 10);
            bag.GetItem("w10_p").VaultQuantity = 15;
            var vault = new VaultStorage();

            Assert.AreEqual(15, vault.TakeItems(bag, "w10_p", int.MaxValue));
            Assert.AreEqual(25, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(0, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void TakeItems_FromAnUnstashedRow_MovesNothing()
        {
            var bag = new GameInventory();
            bag.AddItem(_ammo, 10);
            var vault = new VaultStorage();

            Assert.AreEqual(0, vault.TakeItems(bag, "w10_p", 5));
            Assert.AreEqual(10, bag.GetItem("w10_p").Quantity);
        }

        [Test]
        public void PutItems_MissingRow_OrNonPositiveQuantity_MovesNothing()
        {
            var bag = new GameInventory();
            var vault = new VaultStorage();

            Assert.AreEqual(0, vault.PutItems(bag, "nope", 5));
            bag.AddItem(_ammo, 10);
            Assert.AreEqual(0, vault.PutItems(bag, "w10_p", 0));
            Assert.AreEqual(0, vault.PutItems(bag, "w10_p", -3));
            Assert.AreEqual(10, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(0, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void DumpItems_MovesTheWholeCarriedStack()
        {
            // sbrosHlam's per-row action (PipPageVault.as:293-296).
            var bag = new GameInventory();
            bag.AddItem(_ammo, 17);
            var vault = new VaultStorage();

            Assert.AreEqual(17, vault.DumpItems(bag, "w10_p"));
            Assert.AreEqual(0, bag.GetItem("w10_p").Quantity);
            Assert.AreEqual(17, bag.GetItem("w10_p").VaultQuantity);
        }

        [Test]
        public void Transfers_RecalculateTheCategoryMass()
        {
            // The Oracle's chKol tail — `inv.mass[invCat] -= delta * mass` (:191).
            var bag = new GameInventory();
            bag.AddItem(_ammo, 20);
            float carried = bag.GetCategoryMass(2);
            var vault = new VaultStorage();

            vault.PutItems(bag, "w10_p", 8);
            Assert.AreEqual(carried - 8 * _ammo.weight, bag.GetCategoryMass(2), 1e-4f);

            vault.TakeItems(bag, "w10_p", 3);
            Assert.AreEqual(carried - 5 * _ammo.weight, bag.GetCategoryMass(2), 1e-4f);
        }

        // ── Direct adds and clear — the save-restore path ────────────────────

        [Test]
        public void AddWeaponDirect_RefusesDuplicatesAndKeepsTheFirst()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            GameWeaponInstance weapon = bag.AddWeapon("pistol10");
            var vault = new VaultStorage();

            Assert.IsTrue(vault.AddWeaponDirect(weapon));
            Assert.IsFalse(vault.AddWeaponDirect(weapon));
            Assert.AreSame(weapon, vault.Weapons["pistol10"]);
        }

        [Test]
        public void Clear_EmptiesBothHalves()
        {
            var bag = new GameInventory();
            bag.WeaponDefinitionResolver = _ => _weaponDef;
            bag.ArmorDefinitionResolver = _ => _armorDef;
            var vault = new VaultStorage();

            vault.PutWeapon(bag, bag.AddWeapon("pistol10").ItemId);
            bag.AddArmor("battlesaddle");
            vault.PutArmor(bag, "battlesaddle");

            Assert.IsFalse(vault.IsEmpty);
            vault.Clear();
            Assert.IsTrue(vault.IsEmpty);
            Assert.AreEqual(0, vault.Weapons.Count);
            Assert.AreEqual(0, vault.Armors.Count);
        }
    }
}
