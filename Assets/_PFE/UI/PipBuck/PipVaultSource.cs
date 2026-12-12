using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// Where the vault page's entries come from — the vault-page counterpart of
    /// <see cref="IPipInventorySource"/>. It returns everything the bag and the box hold, unfiltered;
    /// the sub-page filter, empty-row gate and sort live in <see cref="PipVaultList"/>, the pure half.
    /// </summary>
    public interface IPipVaultSource
    {
        /// <summary>Every entry the bag and the vault hold. Never null; may be empty.</summary>
        IReadOnlyList<PipVaultEntry> Read();

        /// <summary>
        /// One probe per carried weapon — the input <c>sbrosHlam</c>'s <c>checkAmmo</c> test reads.
        /// Never null; may be empty (no player, or no weapons).
        /// </summary>
        IReadOnlyList<PipVaultWeaponProbe> Probes();
    }

    /// <summary>
    /// Reads the vault page's entries out of the live <see cref="GameInventory"/> and
    /// <see cref="VaultStorage"/> — the port of the walk in <c>PipPageVault.setSubPages</c>
    /// (<c>PipPageVault.as:59-108</c>), extended with the weapon and armour rows the goal's transfer
    /// page adds.
    ///
    /// <para><b>Both owners arrive as <c>Func</c>s, and that is deliberate.</b> The player (and its
    /// inventory) is assembled by <c>PlayerController.Awake</c>, which Unity does not order against
    /// the PipBuck bootstrapper's <c>Start</c> — see <see cref="PlayerPipInventorySource"/> for the
    /// full argument. The box is owned by <c>SaveManager</c>, which is adopted by the game scene and
    /// may legitimately be absent in a fixture; resolving per read means a late-arriving save host
    /// simply appears.</para>
    ///
    /// <para><b>The three reader-side gates, named</b> (they need state the entry does not carry, so
    /// they cannot move into <see cref="PipVaultList"/>): the tip exclusions
    /// (<c>money, paint, spell, spec, key, instr, impl, art, scheme</c> — <c>PipPageVault.as:66</c>),
    /// the <c>invis</c> flag (the importer's <see cref="ItemDefinition.isHidden"/>), and the scheme-only
    /// weapon skip (<c>respect == 3</c>, the same rule page 2 follows).</para>
    /// </summary>
    public sealed class PlayerPipVaultSource : IPipVaultSource
    {
        private readonly Func<GameInventory> _inventory;
        private readonly Func<VaultStorage> _vault;

        private readonly List<PipVaultEntry> _entries = new List<PipVaultEntry>();
        private readonly List<PipVaultWeaponProbe> _probes = new List<PipVaultWeaponProbe>();

        /// <summary>
        /// The Oracle's tip exclusions (<c>PipPageVault.as:66</c>) — rows the vault page never lists,
        /// whatever category they would otherwise land in. <c>money</c> leads the list because the
        /// caps row is the one a player would notice first.
        /// </summary>
        private static readonly string[] ExcludedTips =
        {
            "money", "paint", "spell", "spec", "key", "instr", "impl", "art", "scheme",
        };

        public PlayerPipVaultSource(Func<GameInventory> inventory, Func<VaultStorage> vault)
        {
            _inventory = inventory;
            _vault = vault;
        }

        /// <summary><c>World.w.hardInv</c> — gates the mass columns the same way it gates page 2's
        /// (<c>PipPageVault.as:158-159</c>): with it off every entry's <see cref="PipVaultEntry.Mass"/>
        /// is zeroed and the columns render blank, which is the Oracle's output, not a missing value.</summary>
        public Func<bool> HardInventoryProvider { get; set; }

        /// <summary>The localisation document every name is read out of — see
        /// <see cref="PlayerPipInventorySource.TextTable"/> for why the source needs the document and
        /// not the definitions' own display names. Defaults to <see cref="PipTextTable.Empty"/>.</summary>
        public PipTextTable TextTable { get; set; } = PipTextTable.Empty;

        public IReadOnlyList<PipVaultEntry> Read()
        {
            _entries.Clear();

            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null) return _entries;

            bool hardInventory = HardInventoryProvider != null && HardInventoryProvider();

            AddWeapons(inventory);
            AddArmors(inventory);
            AddItems(inventory, hardInventory);

            return _entries;
        }

        public IReadOnlyList<PipVaultWeaponProbe> Probes()
        {
            _probes.Clear();

            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null) return _probes;

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                if (pair.Value != null)
                {
                    _probes.Add(PipVaultWeaponProbe.FromInstance(pair.Value));
                }
            }

            return _probes;
        }

        // ── Weapons and armour: the port's extension ──────────────────────────
        //
        // The Oracle's vault page walks inv.items only, so weapons and armour never appear on it.
        // The goal's transfer page moves them as instances, so both halves (bag and box) list here,
        // on the Equipment sub-page, one row per id with Carried/Stored as the 1/0 split.

        private void AddWeapons(GameInventory inventory)
        {
            string currentWeaponId = inventory.CurrentWeaponId;

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                if (weapon == null) continue;

                // Same rule as page 2 (PipPageInv.as:79-80): a scheme-only weapon is not listed.
                if (weapon.Respect == WeaponRespect.SchemeOnly) continue;

                string id = weapon.ItemId;
                if (string.IsNullOrEmpty(id)) continue;

                AddWeaponEntry(weapon, id, carried: true, stored: false, currentWeaponId);
            }

            VaultStorage vault = _vault?.Invoke();
            if (vault == null) return;

            foreach (KeyValuePair<string, GameWeaponInstance> pair in vault.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                if (weapon == null) continue;

                string id = weapon.ItemId;
                if (string.IsNullOrEmpty(id)) continue;

                AddWeaponEntry(weapon, id, carried: false, stored: true, currentWeaponId);
            }
        }

        private void AddWeaponEntry(GameWeaponInstance weapon, string id, bool carried, bool stored,
            string currentWeaponId)
        {
            bool hidden = weapon.Respect == WeaponRespect.Hidden;
            WeaponDefinition definition = weapon.WeaponDefinition;

            // The rank mirrors page 2 (PipPageInv.as:120-128): usable first, then unusable, hidden last.
            int sort1 = weapon.IsAvailable ? 1 : 2;
            if (hidden) sort1 = 3;

            _entries.Add(new PipVaultEntry
            {
                Id = id,
                Name = PipItemNames.Weapon(TextTable, id, weapon.Variant, weapon.Definition?.displayName),
                Kind = PipInventoryKind.Weapon,
                SubPage = PipVaultList.EquipmentSubPage,

                // Same icon key and sort slots the inventory page uses.
                CategoryKey = "w" + (definition != null && definition.skillLevel == 7
                    ? 6
                    : (definition != null ? definition.skillLevel : 0)),
                Sort1 = sort1,
                Sort2 = definition != null ? definition.skillLevel : 0,
                Sort3 = definition != null ? definition.weaponLevel : 0,

                Carried = carried ? 1 : 0,
                Stored = stored ? 1 : 0,

                Value = weapon.HealthPercent,
                ValueIsPercent = true,

                Available = weapon.IsAvailable,
                Hidden = hidden,
                Equipped = !string.IsNullOrEmpty(currentWeaponId) && currentWeaponId == id,

                // Not dumpable (DumpIds is items-only) — the raw tip stays empty.
                RawTip = string.Empty,
            });
        }

        private void AddArmors(GameInventory inventory)
        {
            string currentArmorId = inventory.CurrentArmorId;

            foreach (KeyValuePair<string, GameArmorInstance> pair in inventory.Armors)
            {
                AddArmorEntry(pair.Value, carried: true, stored: false, currentArmorId);
            }

            VaultStorage vault = _vault?.Invoke();
            if (vault == null) return;

            foreach (KeyValuePair<string, GameArmorInstance> pair in vault.Armors)
            {
                AddArmorEntry(pair.Value, carried: false, stored: true, currentArmorId);
            }
        }

        private void AddArmorEntry(GameArmorInstance armor, bool carried, bool stored, string currentArmorId)
        {
            if (armor == null || armor.Definition == null) return;

            // PipPageInv.as:191 — a negative level means not owned in a listable state.
            if (armor.Level < 0) return;

            string id = armor.Definition.itemId;

            _entries.Add(new PipVaultEntry
            {
                Id = id,
                Name = PipItemNames.Armor(TextTable, id, armor.Definition.displayName),
                Kind = PipInventoryKind.Armor,
                SubPage = PipVaultList.EquipmentSubPage,

                CategoryKey = "armor" + armor.Definition.armorTip,
                Sort1 = armor.Definition.sortOrder,
                Sort2 = 0,
                Sort3 = 0,

                Carried = carried ? 1 : 0,
                Stored = stored ? 1 : 0,

                Value = armor.HealthPercent,
                ValueIsPercent = true,

                Available = true,
                Hidden = false,
                Equipped = !string.IsNullOrEmpty(currentArmorId) && currentArmorId == id,

                RawTip = string.Empty,
            });
        }

        // ── Stackables: the Oracle's inv.items walk ───────────────────────────

        private void AddItems(GameInventory inventory, bool hardInventory)
        {
            foreach (KeyValuePair<string, GameItemInstance> pair in inventory.Items)
            {
                GameItemInstance item = pair.Value;
                ItemDefinition definition = item?.Definition;
                if (definition == null) continue;

                // PipPageVault.as:61 — an empty row (bag and vault both hold none) is not listed.
                if (item.Quantity <= 0 && item.VaultQuantity <= 0) continue;

                // The Oracle's `invis` gate (:61) — the importer's read of that flag.
                if (definition.isHidden) continue;

                string rawTip = definition.legacyTip ?? string.Empty;

                // PipPageVault.as:66 — these tips never reach the vault page.
                if (IsExcludedTip(rawTip)) continue;

                int subPage = SubPageFor(definition);

                _entries.Add(new PipVaultEntry
                {
                    Id = definition.itemId,
                    Name = PipItemNames.Item(TextTable, definition.itemId, definition.legacyTip,
                        definition.baseItemId, definition.modifierType, definition.workStation,
                        definition.displayName),
                    Kind = PipInventoryKind.Item,
                    SubPage = subPage,

                    CategoryKey = rawTip,
                    Sort1 = definition.sortOrder,
                    Sort2 = 0,
                    Sort3 = 0,

                    // The Oracle's two counts on the one row — kol and vault.
                    Carried = item.Quantity,
                    Stored = item.VaultQuantity,

                    Mass = hardInventory ? definition.weight : 0f,

                    Available = true,
                    Hidden = false,
                    Equipped = false,

                    RawTip = rawTip,
                    BaseId = definition.baseItemId ?? string.Empty,
                    HasBase = !string.IsNullOrEmpty(definition.baseItemId),

                    // @keep is not imported (named gap, recorded on PipVaultLogic.KeepsInBagOnDump).
                    Keep = false,
                });
            }
        }

        /// <summary>The vault sub-page for an item — AS3's <c>invCat == page2</c> match
        /// (<c>PipPageVault.as:68</c>), resolved through <see cref="InventoryCategoryRules"/>, the one
        /// definition of the storage category the mass code already uses. Category 0 (never assigned
        /// by the derivation) clamps to Equipment, matching <see cref="GameInventory.GetCategoryMass"/>'s
        /// refusal to throw on an out-of-range read.</summary>
        private static int SubPageFor(ItemDefinition definition)
        {
            int category = InventoryCategoryRules.ForItem(definition);
            if (category < PipVaultList.EquipmentSubPage) return PipVaultList.EquipmentSubPage;
            if (category > PipVaultList.StuffSubPage) return PipVaultList.StuffSubPage;
            return category;
        }

        private static bool IsExcludedTip(string rawTip)
        {
            for (int i = 0; i < ExcludedTips.Length; i++)
            {
                if (ExcludedTips[i] == rawTip) return true;
            }
            return false;
        }
    }
}
