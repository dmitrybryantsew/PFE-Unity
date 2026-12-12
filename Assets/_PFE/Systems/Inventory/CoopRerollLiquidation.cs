using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Systems.Campaign;
using PFE.Systems.Items;

namespace PFE.Systems.Inventory
{
    /// <summary>
    /// Turns a lost character's gear into caps — the inventory half of the permadeath reroll
    /// (<see cref="CoopDeathRules.RerollLevel"/>).
    ///
    /// <para><b>The rule, and why it is the vendor's rule.</b> "Gear converts to two thirds of its
    /// value" needs one definition of <i>value</i>, and the game already has exactly one: the price the
    /// Sell page shows, which is the row's <c>@sell</c> through
    /// <see cref="ItemPriceRules.SellPrice"/>. Re-deriving a second valuation here would let the same
    /// item be worth two different numbers depending on which screen looked at it, so this walks the
    /// bag with the Sell page's own test — <b>positive sell price only</b>.</para>
    ///
    /// <para><b>What that leaves behind, deliberately.</b> Guns, implants, artefacts, schemes and quest
    /// rows carry no <c>@sell</c> (measured: 0 of 213 weapon rows), so they are <b>not</b> liquidated and
    /// <b>not</b> removed. That is not an oversight: a rerolled player is dropped back into the run at a
    /// checkpoint while the party keeps playing, and a character with no weapon and no implant cannot
    /// take a single step of that. "The character is gone" costs the levels, the skills, the perks and
    /// the caps-value of the stash — the kit on their back is what they rebuild with. A design that
    /// wants a truly naked reroll has to grant a starting kit in the same breath, which is a different
    /// feature (see <c>PlayerInventory.SeedStartingLoadout</c> for the kit that exists).</para>
    ///
    /// <para><b>Scheme weapons survive as schemes.</b> <see cref="GameInventory.RemoveWeapon"/> does not
    /// delete a weapon the player holds the <c>s_&lt;id&gt;</c> row for — it downgrades the instance to
    /// <c>SchemeOnly</c>, because a learned scheme is knowledge. Crediting caps for a weapon that is
    /// still in the bag would be free money, so those rows are skipped outright: no removal, no
    /// credit.</para>
    ///
    /// <para><b>Why a static that takes the inventory, not a method on it.</b> The same reason
    /// <c>ItemPriceRules</c> is a static: a client's bag is mirrored on the host
    /// (<c>PfePeerInventoryMirror</c>), so the liquidation has to be runnable against <i>any</i>
    /// <see cref="GameInventory"/>, not only the one this scene's player component owns. It also keeps
    /// the mutation order — snapshot the keys, then remove — in one readable place, which is the part a
    /// future edit is most likely to break.</para>
    /// </summary>
    public static class CoopRerollLiquidation
    {
        /// <summary>
        /// Sells every sellable row in <paramref name="inventory"/> and credits
        /// <see cref="CoopDeathRules.RerollCaps"/> of the proceeds.
        /// </summary>
        /// <param name="inventory">The bag to liquidate. Null is answered with 0 — a fixture without a
        /// bag is not an error.</param>
        /// <param name="rowAttrs">Resolves an item id to its XML row's attributes, i.e. the table the
        /// <c>@sell</c> attribute lives in. The scene layer passes
        /// <c>PlayerInventory.ItemRowAttrsOrNull</c>; null means "no table", and every row then falls
        /// back to its asset's <c>sellPrice</c>, which is what <see cref="ItemPriceRules.SellPrice"/>
        /// documents as the wrong-but-survivable answer.</param>
        /// <returns>The caps actually credited, after the two-thirds conversion.</returns>
        public static int Liquidate(GameInventory inventory, Func<string, string> rowAttrs)
        {
            if (inventory == null) return 0;

            int value = 0;

            // ── Snapshot first ───────────────────────────────────────────────────────────────────
            //
            // Every removal below mutates the dictionary it came from, so the keys are copied before
            // the first one. Walking a live dictionary and removing from it is the classic way this
            // kind of method throws InvalidOperationException on the third item in a real bag and
            // never in a fixture with one row.
            var itemIds = new List<string>(inventory.Items.Keys);
            var weaponIds = new List<string>(inventory.Weapons.Keys);
            var armorIds = new List<string>(inventory.Armors.Keys);

            // ── Item rows ───────────────────────────────────────────────────────────────────────
            foreach (string id in itemIds)
            {
                // The caps row IS the wallet (`GameInventory.Money` is `items["money"].kol`), so it is
                // neither valued nor removed — selling the wallet into itself would be a very
                // expensive way to keep exactly what you had.
                if (string.Equals(id, GameInventory.MoneyItemId, StringComparison.Ordinal)) continue;

                GameItemInstance item = inventory.GetItem(id);
                if (item == null || item.Quantity <= 0) continue;

                ItemDefinition definition = item.Definition;
                if (definition == null) continue;

                int sellPrice = ItemPriceRules.SellPrice(
                    rowAttrs?.Invoke(definition.itemId), definition.sellPrice);
                if (sellPrice <= 0) continue;

                value += sellPrice * item.Quantity;
                inventory.RemoveItem(id, item.Quantity);
            }

            // ── Weapons ─────────────────────────────────────────────────────────────────────────
            foreach (string id in weaponIds)
            {
                GameWeaponInstance weapon = inventory.GetWeapon(id);
                if (weapon == null) continue;

                // A scheme weapon cannot be removed (see the class note), so it is not sold either.
                if (inventory.HasItem("s_" + weapon.ItemId)) continue;

                // A weapon built from the weapon table has no ItemDefinition — the item row is
                // resolved by id, and it is the item row that carries `@sell`. Same resolution order
                // as the Sell page.
                ItemDefinition definition = weapon.Definition ??
                                            inventory.ItemDefinitionResolver?.Invoke(weapon.ItemId);
                if (definition == null) continue;

                int sellPrice = ItemPriceRules.SellPrice(
                    rowAttrs?.Invoke(definition.itemId), definition.sellPrice);
                if (sellPrice <= 0) continue;

                value += sellPrice;
                if (inventory.CurrentWeaponId == weapon.ItemId) inventory.CurrentWeaponId = string.Empty;
                inventory.RemoveWeapon(weapon.ItemId);
            }

            // ── Armour ──────────────────────────────────────────────────────────────────────────
            foreach (string id in armorIds)
            {
                GameArmorInstance armor = inventory.GetArmor(id);
                ItemDefinition definition = armor?.Definition;
                if (definition == null) continue;

                // The armour branch of the Sell page uses the asset's own price, not the row's — kept
                // identical here so the two cannot drift apart.
                if (definition.sellPrice <= 0) continue;

                value += definition.sellPrice;
                if (inventory.CurrentArmorId == id) inventory.CurrentArmorId = string.Empty;
                inventory.ExtractArmor(id);
            }

            if (value > 0) inventory.CalculateMass();

            int credit = CoopDeathRules.RerollCaps(value);
            if (credit > 0) inventory.AddMoney(credit);
            return credit;
        }
    }
}
