using System;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Character
{
    /// <summary>
    /// Turns a <see cref="CharacterSeedSpec"/> into a live character: level and skills on
    /// <c>CharacterStats</c>, items and caps in <c>GameInventory</c>, the weapon in the loadout.
    ///
    /// <para><b>Why one place.</b> Every field here has a second writer already — the save loader, the
    /// debug console, the vendor. A seed that wrote them its own way would be a fourth dialect, and the
    /// first symptom would be a preset character whose caps were real but whose ammo was not. This
    /// calls the same public setters those paths call.</para>
    ///
    /// <para><b>Order is load-bearing.</b> Level first (it decides the HP curve), then skills, then
    /// perk points last — <c>SetSkillLevel("knowl", n)</c> grants bonus perk points as a side effect, so
    /// writing the authored count first would let it grow by the knowl tiers. Then the bag, then caps,
    /// then the weapon (which reads the bag for its magazine).</para>
    ///
    /// <para><b>Unresolved ids are counted, not swallowed.</b> A preset naming an item that no longer
    /// exists is a content defect; the character still spawns, but the report carries the count and the
    /// ids are logged, so "I only got 29 kinds" is traceable to the row that failed instead of looking
    /// like a missing stack.</para>
    /// </summary>
    public static class CharacterSeedApplier
    {
        /// <summary>What happened, in the terms a log line and a test both want.</summary>
        public struct Report
        {
            public bool Applied;
            public int Level;
            public int SkillsApplied;
            public int ItemKindsGranted;
            public int ItemUnitsGranted;
            public int Caps;
            public string WeaponId;
            public bool WeaponEquipped;
            public int UnresolvedIds;
            public string Error;

            public override string ToString()
            {
                if (!Applied)
                {
                    return "seed refused: " + Error;
                }

                return "level " + Level + ", " + SkillsApplied + " skills, " + ItemKindsGranted +
                       " item kinds (" + ItemUnitsGranted + " units), " + Caps + " caps, " +
                       (WeaponEquipped ? "equipped " : "could not equip ") + WeaponId +
                       (UnresolvedIds > 0 ? ", " + UnresolvedIds + " unresolved id(s)" : string.Empty);
            }
        }

        /// <summary>
        /// Apply <paramref name="spec"/> to a spawned player. Safe to call once per body; the caller is
        /// responsible for not calling it twice (<c>PlayerController.TryMarkCharacterSeeded</c>), because
        /// <c>AddItem</c> stacks and a second call would double every stack.
        /// </summary>
        public static Report Apply(
            CharacterSeedSpec spec,
            CharacterStats stats,
            GameInventory inventory,
            PlayerWeaponLoadout loadout = null)
        {
            var report = new Report();

            if (spec == null)
            {
                report.Error = "no spec";
                return report;
            }

            if (!spec.Validate(out string reason))
            {
                report.Error = reason;
                return report;
            }

            if (stats == null)
            {
                report.Error = "no CharacterStats on the player";
                return report;
            }

            if (inventory == null)
            {
                report.Error = "no GameInventory on the player";
                return report;
            }

            // 1. Level. RecalculateStats rebuilds max HP from the difficulty table and preserves the
            //    organ/HP fill ratios, so a body that spawned full stays full at the new ceiling.
            stats.SetLevel(spec.Level);
            report.Level = spec.Level;

            // 2. Skills.
            for (int i = 0; i < spec.Skills.Count; i++)
            {
                SkillSeed skill = spec.Skills[i];
                stats.SetSkillLevel(skill.Id, skill.Level);
                report.SkillsApplied++;
            }

            // 3. Points, after the skills (see the class remarks about knowl).
            stats.SetSkillPoints(spec.SkillPoints);
            stats.SetPerkPoints(spec.PerkPoints);

            // 4. The bag. Ammo is an ordinary item row in the oracle, so it is granted the same way.
            for (int i = 0; i < spec.Items.Count; i++)
            {
                ItemSeed row = spec.Items[i];
                ItemDefinition definition = ResolveItem(inventory, row.Id);
                if (definition == null)
                {
                    report.UnresolvedIds++;
                    Debug.LogWarning(
                        "[CharacterSeedApplier] Item '" + row.Id + "' is not in the item table; the " +
                        "character starts without it. Fix the preset id or the content row.");
                    continue;
                }

                if (inventory.AddItem(definition, row.Quantity))
                {
                    report.ItemKindsGranted++;
                    report.ItemUnitsGranted += row.Quantity;
                }
                else
                {
                    report.UnresolvedIds++;
                    Debug.LogWarning(
                        "[CharacterSeedApplier] Item '" + row.Id + "' resolved but the inventory " +
                        "refused " + row.Quantity + " of it.");
                }
            }

            // 5. Caps. `Money` is a facade over the `money` item row, which the resolver creates on
            //    first write — so this must come after the item resolver is known to exist.
            inventory.Money = spec.Caps;
            report.Caps = inventory.Money;

            // 6. The weapon: grant it, then equip it through the loadout so the mount and the HUD agree.
            WeaponDefinition weapon = ResolveWeapon(inventory, spec.WeaponId);
            if (weapon == null)
            {
                report.UnresolvedIds++;
                Debug.LogWarning(
                    "[CharacterSeedApplier] Weapon '" + spec.WeaponId + "' is not in the weapon table; " +
                    "the character starts unarmed. Fix the preset id or the content row.");
            }
            else
            {
                report.WeaponId = weapon.weaponId;

                // A loaded magazine, so the first shot does not need a reload; the bag's ammo covers
                // every reload after that.
                int magazine = Mathf.Max(0, weapon.magazineSize);
                if (inventory.AddWeapon(weapon.weaponId, ammo: magazine) == null)
                {
                    Debug.LogWarning(
                        "[CharacterSeedApplier] The inventory refused weapon '" + weapon.weaponId + "'.");
                }

                if (loadout != null)
                {
                    try
                    {
                        loadout.Equip(weapon);
                        report.WeaponEquipped = true;
                    }
                    catch (Exception exception)
                    {
                        // A loadout that has not been constructed yet is a wiring order problem, not a
                        // seed problem: report it and leave the weapon in the bag.
                        Debug.LogWarning(
                            "[CharacterSeedApplier] Equipping '" + weapon.weaponId + "' failed: " +
                            exception.Message + ". The weapon stays in the bag.");
                    }
                }
            }

            // 7. The ammo row, after the weapon — and only when the weapon was actually granted.
            //
            //    The ordering alone was not enough: with no guard the block still ran for a preset
            //    whose weapon id did not resolve, leaving a bag of rounds for a gun the character does
            //    not have. Guarding on the grant is what the ordering was always claimed to do.
            if (weapon != null && !string.IsNullOrWhiteSpace(spec.AmmoId) && spec.AmmoQuantity > 0)
            {
                ItemDefinition ammo = ResolveItem(inventory, spec.AmmoId);
                if (ammo == null)
                {
                    report.UnresolvedIds++;
                    Debug.LogWarning(
                        "[CharacterSeedApplier] Ammo '" + spec.AmmoId + "' is not in the item table; " +
                        "the character starts with an empty magazine and nothing to reload with.");
                }
                else if (inventory.AddItem(ammo, spec.AmmoQuantity))
                {
                    report.ItemKindsGranted++;
                    report.ItemUnitsGranted += spec.AmmoQuantity;
                }
                else
                {
                    // A refused AddItem — a full bag, a stack ceiling — is the same "the preset
                    // promised something this body did not get" as a missing id. Leaving it uncounted
                    // made a silently short bag read as a clean seed, which is the one thing a
                    // report is for.
                    report.UnresolvedIds++;
                    Debug.LogWarning(
                        "[CharacterSeedApplier] The inventory refused " + spec.AmmoQuantity + " of '" +
                        spec.AmmoId + "'; the character starts short of rounds.");
                }
            }

            report.Applied = true;
            return report;
        }

        private static ItemDefinition ResolveItem(GameInventory inventory, string id)
        {
            if (inventory == null || inventory.ItemDefinitionResolver == null || string.IsNullOrEmpty(id))
            {
                return null;
            }

            return inventory.ItemDefinitionResolver(id);
        }

        private static WeaponDefinition ResolveWeapon(GameInventory inventory, string id)
        {
            if (inventory == null || inventory.WeaponDefinitionResolver == null || string.IsNullOrEmpty(id))
            {
                return null;
            }

            return inventory.WeaponDefinitionResolver(id);
        }
    }
}
