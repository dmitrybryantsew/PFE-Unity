using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;
using PFE.Systems.Trade;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.Tests.Editor.Trade
{
    /// <summary>
    /// Pins the row-price gates of <see cref="PlayerVendorPageSource"/>: armour sell and repair prices
    /// must come from the item row's <c>@sell</c> / <c>@price</c>, never the <c>ItemDefinition</c>
    /// placeholder (10 / 5), and weapon repair must use the row / weapon price plus the Oracle's
    /// repairability filters (<c>PipPageVend.as:327-360, :594</c>).
    /// </summary>
    [TestFixture]
    public sealed class PipVendorSourcePricingTests
    {
        private readonly List<Object> _cleanup = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
        }

        private ItemDefinition ArmorDefinition()
        {
            ItemDefinition definition = ScriptableObject.CreateInstance<ItemDefinition>();
            definition.itemId = "armor1";
            definition.basePrice = 10;   // asset placeholder
            definition.sellPrice = 5;    // asset placeholder
            definition.armorHP = 100;
            _cleanup.Add(definition);
            return definition;
        }

        private WeaponDefinition WeaponDefinition(WeaponType type = WeaponType.Guns)
        {
            WeaponDefinition definition = ScriptableObject.CreateInstance<WeaponDefinition>();
            definition.weaponId = "pistol";
            definition.weaponType = type;
            definition.comPrice = 100f;
            definition.maxDurability = 100;
            _cleanup.Add(definition);
            return definition;
        }

        [Test]
        public void SellRows_ArmourUsesRowSellPriceAndSkipsRowsWithoutSell()
        {
            ItemDefinition armor = ArmorDefinition();
            var bag = new GameInventory { ArmorDefinitionResolver = _ => armor };
            bag.AddArmor("armor1", health: 100f);

            var source = new PlayerVendorPageSource(() => bag, () => null,
                id => id == "armor1" ? armor : null)
            {
                ItemRowAttrsProvider = _ => " price='100' sell='25'"
            };

            List<VendorSellRow> rows = source.SellRows();
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual("armor1", rows[0].Id);
            Assert.AreEqual(25, rows[0].Price, "The row's @sell wins over the placeholder sellPrice: 5.");

            source.ItemRowAttrsProvider = _ => " price='100'";
            Assert.IsEmpty(source.SellRows(),
                "No @sell on the row means the armour is not sellable, even though the asset says 5.");
        }

        [Test]
        public void RepairRows_ArmourUsesRowPrice()
        {
            ItemDefinition armor = ArmorDefinition();
            var bag = new GameInventory { ArmorDefinitionResolver = _ => armor };
            bag.AddArmor("armor1", health: 50f);

            var source = new PlayerVendorPageSource(() => bag, () => null,
                id => id == "armor1" ? armor : null)
            {
                ItemRowAttrsProvider = _ => " price='200' sell='40'"
            };

            List<VendorRepairRow> rows = source.RepairRows(vendorMult: 1f, armorMult: 0.5f);
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual(50, rows[0].Price,
                "ceil(200 * 0.5 * 1 * 0.5) — the row price, not the placeholder basePrice 10.");
        }

        [Test]
        public void RepairRows_WeaponUsesComPriceAndOracleFilters()
        {
            WeaponDefinition weaponDef = WeaponDefinition();
            var bag = new GameInventory { WeaponDefinitionResolver = _ => weaponDef };
            GameWeaponInstance weapon = bag.AddWeapon("pistol", health: 50f);
            var source = new PlayerVendorPageSource(() => bag, () => null, _ => null);

            List<VendorRepairRow> rows = source.RepairRows(vendorMult: 1f, armorMult: 0.5f);
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual(50, rows[0].Price, "ceil(100 * 0.5 * 1 * 1) using comPrice.");

            weapon.Respect = WeaponRespect.Hidden;
            Assert.IsEmpty(source.RepairRows(1f, 0.5f), "PipPageVend.as:327 excludes respect == 1.");
            weapon.Respect = WeaponRespect.Active;

            weaponDef.weaponType = WeaponType.Internal;
            Assert.IsEmpty(source.RepairRows(1f, 0.5f), "PipPageVend.as:327 excludes weapon tip 0.");

            weaponDef.weaponType = WeaponType.Thrown;
            Assert.IsEmpty(source.RepairRows(1f, 0.5f), "PipPageVend.as:327 excludes weapon tip 4.");
        }
    }
}
