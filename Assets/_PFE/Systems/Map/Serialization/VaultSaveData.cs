using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>
    /// The vault block of a save — the weapon and armour instances the box holds, as saved.
    ///
    /// <para><b><c>null</c> means "this save carries no vault block", not "the box was empty".</b>
    /// The file is <c>JsonUtility</c>, which leaves an absent key at its type default, so a save
    /// written before the vault existed loads with <c>vault == null</c> — and the loader must leave
    /// the live box alone rather than rebuild it, exactly the discipline
    /// <see cref="PlayerRuntimeSaveData"/> documents for the runtime block. An <i>empty</i> block is
    /// the "feature present, nothing stored" answer; because the save path writes null for an empty
    /// box (<see cref="VaultSaveCodec.IsEmpty"/>), the two never collide on disk.</para>
    ///
    /// <para><b>What is NOT here: stackable counts.</b> AS3's vault is a per-item count riding the
    /// item row (<c>Invent.as:81</c>), so those counts persist inside the inventory snapshot
    /// (<c>GameItemSaveData.vaultQuantity</c>) and this block carries only the instances the row
    /// model cannot — weapons and armour. The two halves restore independently and meet in the same
    /// page 9.</para>
    ///
    /// <para><b>No <c>SaveMigrationChain</c> bump.</b> Same argument as
    /// <see cref="PlayerRuntimeSaveData"/>: an older file loads with the field null, which is
    /// precisely the "this save knows no vault" answer a do-nothing migrator would produce, and an
    /// unregistered bump makes <c>SaveMigrationChain.Migrate</c> throw on every existing save.</para>
    /// </summary>
    [Serializable]
    public class VaultSaveData
    {
        public List<GameWeaponSaveData> weapons = new List<GameWeaponSaveData>();
        public List<GameArmorSaveData> armors = new List<GameArmorSaveData>();
    }

    /// <summary>
    /// The transforms between <see cref="VaultStorage"/> and <see cref="VaultSaveData"/> — the vault
    /// half of the save/load contract.
    ///
    /// <para><b>Why the arithmetic lives here and not in <c>SaveManager</c></b> — the same reason
    /// <see cref="PlayerRuntimeSaveCodec"/> and <c>VendorSaveTable</c> exist: <c>SaveManager</c> is a
    /// <c>MonoBehaviour</c> reachable only through a live scene, and <c>JsonUtility</c> is an ECall
    /// outside the editor, so a transform buried in it can never be executed by the offline harness.
    /// These are plain statics over plain values; the whole round trip runs from a shell fixture,
    /// including the legacy "no block" case.</para>
    /// </summary>
    public static class VaultSaveCodec
    {
        /// <summary>
        /// The box as save rows, in dictionary order. Lists are always non-null here — the
        /// "absent" answer is produced by the caller via <see cref="IsEmpty"/>, the same split
        /// <c>PlayerRuntimeSaveCodec.CaptureEffects</c> keeps between an empty set and no block.
        /// </summary>
        public static VaultSaveData Capture(VaultStorage vault)
        {
            var data = new VaultSaveData();

            if (vault == null) return data;

            foreach (KeyValuePair<string, GameWeaponInstance> pair in vault.Weapons)
            {
                if (pair.Value != null)
                {
                    data.weapons.Add(pair.Value.GetSaveData());
                }
            }

            foreach (KeyValuePair<string, GameArmorInstance> pair in vault.Armors)
            {
                if (pair.Value != null)
                {
                    data.armors.Add(pair.Value.GetSaveData());
                }
            }

            return data;
        }

        /// <summary>
        /// Whether the block carries anything worth writing. The save path writes null for an empty
        /// box so the "no vault block" signal keeps meaning "pre-feature save" rather than "every save
        /// since the feature landed" — <see cref="PlayerRuntimeSaveCodec.IsEmpty"/> is the precedent.
        /// </summary>
        public static bool IsEmpty(VaultSaveData data)
        {
            if (data == null) return true;
            return (data.weapons == null || data.weapons.Count == 0)
                   && (data.armors == null || data.armors.Count == 0);
        }

        /// <summary>
        /// Rebuild the box from a save block. The box is CLEARED first — a restore is an overwrite,
        /// not a merge, or a weapon the player stashed after the save would survive the load.
        ///
        /// <para><b>A <c>null</c> block is a no-op.</b> It means the save predates the vault, and the
        /// live box is left exactly as the boot path left it — the loader must not treat "no block"
        /// as "empty box", which would silently delete a stash loaded over a pre-feature save.</para>
        ///
        /// <para><b>A row whose definition cannot resolve is skipped, not materialised</b> — the
        /// "save made with a mod, loaded without it" case, same rule as
        /// <c>PlayerRuntimeSaveCodec.RestoreEffects</c>. The returned count is what actually came
        /// back, so the caller can report the gap.</para>
        /// </summary>
        public static int Restore(VaultStorage vault, VaultSaveData data,
            Func<string, WeaponDefinition> weaponResolver,
            Func<string, ItemDefinition> armorResolver)
        {
            if (vault == null || data == null) return 0;

            vault.Clear();
            int restored = 0;

            if (data.weapons != null)
            {
                for (int i = 0; i < data.weapons.Count; i++)
                {
                    GameWeaponSaveData row = data.weapons[i];
                    if (row == null || string.IsNullOrEmpty(row.weaponId)) continue;

                    // The oracle's addLoad rebuilds through AllData.d.weapon (Invent.as:1746-1751);
                    // the resolver IS that table. A miss leaves the row unbuilt rather than building a
                    // phantom with no stats.
                    WeaponDefinition definition = weaponResolver?.Invoke(row.weaponId);
                    if (definition == null) continue;

                    if (vault.AddWeaponDirect(new GameWeaponInstance(definition, row)))
                    {
                        restored++;
                    }
                }
            }

            if (data.armors != null)
            {
                for (int i = 0; i < data.armors.Count; i++)
                {
                    GameArmorSaveData row = data.armors[i];
                    if (row == null || string.IsNullOrEmpty(row.armorId)) continue;

                    ItemDefinition definition = armorResolver?.Invoke(row.armorId);
                    if (definition == null) continue;

                    if (vault.AddArmorDirect(new GameArmorInstance(definition, row)))
                    {
                        restored++;
                    }
                }
            }

            return restored;
        }
    }
}
