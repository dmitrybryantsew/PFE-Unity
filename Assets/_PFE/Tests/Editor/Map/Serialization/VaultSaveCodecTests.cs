using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;
using PFE.Systems.Map.Serialization;

namespace PFE.Tests.Map.Serialization
{
    /// <summary>
    /// Pins the camp vault's save round trip — <see cref="VaultSaveCodec"/> — and its three null
    /// disciplines: a save written before the vault existed has no block, an empty box writes no
    /// block, and a restore is an overwrite, not a merge.
    ///
    /// <para><b>The defect class this guards.</b> The stackable half of the vault already rides the
    /// inventory snapshot (<c>GameItemSaveData.vaultQuantity</c>); this block is the instance half —
    /// the weapon and armour rows in the box. Losing them means a stash comes back from a reload
    /// with the box empty, which is the same silent-data-loss shape the runtime block fixed. Every
    /// test here fails if a field stops being captured or restored, and the legacy "no block" case
    /// is pinned so a regression cannot start clearing the live box on old saves.</para>
    /// </summary>
    [TestFixture]
    public class VaultSaveCodecTests
    {
        private ItemDefinition _armorDef;
        private WeaponDefinition _weaponDef;

        [SetUp]
        public void Setup()
        {
            _armorDef = ScriptableObject.CreateInstance<ItemDefinition>();
            _armorDef.itemId = "battlesaddle";
            _armorDef.type = ItemType.Equipment;
            _armorDef.inventoryCategory = InventoryCategory.Apparel;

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
            Object.DestroyImmediate(_armorDef);
            Object.DestroyImmediate(_weaponDef);
        }

        private VaultStorage BoxWithOneOfEach()
        {
            var vault = new VaultStorage();

            var weapon = new GameWeaponInstance(_weaponDef, health: 80f, ammo: 7,
                respectState: WeaponRespect.Favorited, variantLevel: 0);
            weapon.SetLoadedAmmo("w10");
            vault.AddWeaponDirect(weapon);

            vault.AddArmorDirect(new GameArmorInstance(_armorDef, health: 40f, armorLevel: 2));

            return vault;
        }

        // ── Capture ──────────────────────────────────────────────────────────

        [Test]
        public void Capture_NullVault_IsAnEmptyBlock()
        {
            VaultSaveData data = VaultSaveCodec.Capture(null);

            Assert.IsNotNull(data);
            Assert.IsTrue(VaultSaveCodec.IsEmpty(data));
        }

        [Test]
        public void Capture_WritesEveryRowWithItsInstanceData()
        {
            VaultSaveData data = VaultSaveCodec.Capture(BoxWithOneOfEach());

            Assert.AreEqual(1, data.weapons.Count);
            Assert.AreEqual(1, data.armors.Count);

            GameWeaponSaveData weapon = data.weapons[0];
            Assert.AreEqual("pistol10", weapon.weaponId);
            Assert.AreEqual(80f, weapon.currentHealth, 1e-4f);
            Assert.AreEqual(7, weapon.currentAmmo);
            Assert.AreEqual("w10", weapon.loadedAmmoType);
            Assert.AreEqual((int)WeaponRespect.Favorited, weapon.respect);

            GameArmorSaveData armor = data.armors[0];
            Assert.AreEqual("battlesaddle", armor.armorId);
            Assert.AreEqual(40f, armor.currentHealth, 1e-4f);
            Assert.AreEqual(2, armor.level);
        }

        // ── IsEmpty ──────────────────────────────────────────────────────────

        [Test]
        public void IsEmpty_NullOrEmptyLists_IsEmpty()
        {
            Assert.IsTrue(VaultSaveCodec.IsEmpty(null));
            Assert.IsTrue(VaultSaveCodec.IsEmpty(new VaultSaveData()));
            Assert.IsFalse(VaultSaveCodec.IsEmpty(VaultSaveCodec.Capture(BoxWithOneOfEach())));
        }

        // ── Restore ──────────────────────────────────────────────────────────

        [Test]
        public void Restore_RoundTripsEveryInstanceField()
        {
            VaultSaveData data = VaultSaveCodec.Capture(BoxWithOneOfEach());
            var restored = new VaultStorage();

            int count = VaultSaveCodec.Restore(restored, data,
                _ => _weaponDef, _ => _armorDef);

            Assert.AreEqual(2, count);
            Assert.IsFalse(restored.IsEmpty);

            GameWeaponInstance weapon = restored.Weapons["pistol10"];
            Assert.IsNotNull(weapon);
            Assert.AreEqual(80f, weapon.CurrentHealth, 1e-4f);
            Assert.AreEqual(7, weapon.CurrentAmmo);
            Assert.AreEqual("w10", weapon.LoadedAmmoType);
            Assert.AreEqual(WeaponRespect.Favorited, weapon.Respect);

            GameArmorInstance armor = restored.Armors["battlesaddle"];
            Assert.IsNotNull(armor);
            Assert.AreEqual(40f, armor.CurrentHealth, 1e-4f);
            Assert.AreEqual(2, armor.Level);
        }

        [Test]
        public void Restore_IsAnOverwrite_NotAMerge()
        {
            // A stash taken after the save must not survive the load.
            var restored = new VaultStorage();
            restored.AddWeaponDirect(new GameWeaponInstance(_weaponDef));

            VaultSaveCodec.Restore(restored, VaultSaveCodec.Capture(new VaultStorage()),
                _ => _weaponDef, _ => _armorDef);

            Assert.IsTrue(restored.IsEmpty,
                "restoring an empty block over a dirty box must clear it, or a load keeps another run's stash");
        }

        [Test]
        public void Restore_NullBlock_IsANoOp_LeavesTheLiveBoxAlone()
        {
            // The legacy-save contract: no block means the file predates the vault, and the live box
            // is left exactly as the boot path left it — "no block" is NOT "empty box".
            VaultStorage vault = BoxWithOneOfEach();

            int count = VaultSaveCodec.Restore(vault, null, _ => _weaponDef, _ => _armorDef);

            Assert.AreEqual(0, count);
            Assert.AreEqual(1, vault.Weapons.Count);
            Assert.AreEqual(1, vault.Armors.Count);
        }

        [Test]
        public void Restore_UnresolvableRows_AreSkippedNotMaterialised()
        {
            // The "save made with a mod, loaded without it" case: a row with no definition must not
            // come back as a phantom with no stats.
            VaultSaveData data = VaultSaveCodec.Capture(BoxWithOneOfEach());
            var restored = new VaultStorage();

            int count = VaultSaveCodec.Restore(restored, data,
                _ => null, _ => _armorDef);

            Assert.AreEqual(1, count, "only the armour resolves");
            Assert.AreEqual(0, restored.Weapons.Count);
            Assert.AreEqual(1, restored.Armors.Count);
        }

        [Test]
        public void Restore_NullResolvers_RestoresNothingButDoesNotThrow()
        {
            var restored = new VaultStorage();
            VaultSaveData data = VaultSaveCodec.Capture(BoxWithOneOfEach());

            Assert.AreEqual(0, VaultSaveCodec.Restore(restored, data, null, null));
            Assert.IsTrue(restored.IsEmpty);
        }
    }
}
