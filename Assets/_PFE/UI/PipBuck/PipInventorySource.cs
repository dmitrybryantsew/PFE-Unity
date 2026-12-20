using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// Where the inventory page's entries come from. An interface so the page can be built and its
    /// list rules exercised against a hand-made source, with no player and no
    /// <c>ScriptableObject</c>.
    ///
    /// <para><b>It returns everything the player holds, unfiltered.</b> The page's sub-page filter,
    /// hidden-weapon gate and sort all live in <see cref="PipInventoryList"/>, which is the pure half.
    /// A source that pre-filtered would move those rules out of the part that can be run offline,
    /// which is the whole reason the split exists.</para>
    /// </summary>
    public interface IPipInventorySource
    {
        /// <summary>Every entry the player holds. Never null; may be empty.</summary>
        IReadOnlyList<PipInventoryEntry> Read();
    }

    /// <summary>
    /// Reads the inventory page's entries out of the live <c>GameInventory</c> — the port of the three
    /// loops in <c>PipPageInv.setSubPages</c> that walk <c>inv.weapons</c>, <c>inv.armors</c> and
    /// <c>inv.items</c>.
    ///
    /// <para><b>The inventory arrives as a <c>Func</c>, and that is deliberate.</b> The player is
    /// assembled by <c>PlayerController.Awake</c>, and its <c>PlayerInventory</c> builds the
    /// <c>GameInventory</c> inside its own <c>Construct</c> — which Unity does not order against the
    /// PipBuck bootstrapper's <c>Start</c>. A constructor that captured the instance would bind null
    /// once and then show an empty bag forever, which is the exact failure
    /// <c>HudBootstrapper</c> documents. Resolving per read means a player who appears a second later
    /// simply appears in the list.</para>
    ///
    /// <para><b>The page partition is <see cref="InventoryPageRules"/>, not the Oracle's
    /// <c>tips</c> table.</b> AS3 derives an item's kind from its XML and matches it against the
    /// active sub-page (<c>PipPageInv.as:244-253</c>), and its pages <i>overlap</i> — <c>equip</c>
    /// and <c>food</c> each appear on two tabs. The port's rule is a partition, documented and
    /// deliberate (see <c>InventoryPages.cs</c>). Using it here rather than re-deriving the Oracle's
    /// overlapping sets keeps one definition of "which page is this item on" in the codebase.</para>
    /// </summary>
    public sealed class PlayerPipInventorySource : IPipInventorySource
    {
        private readonly Func<GameInventory> _inventory;

        /// <summary>
        /// Cached across reads so the page does not allocate a fresh list per rebuild. Cleared at the
        /// start of every <see cref="Read"/> rather than appended to — a stale entry would show an item
        /// the player no longer holds.
        /// </summary>
        private readonly List<PipInventoryEntry> _entries = new List<PipInventoryEntry>();

        public PlayerPipInventorySource(Func<GameInventory> inventory)
        {
            _inventory = inventory;
        }

        /// <summary>
        /// The equipped weapon's id, for the selection frame (<c>ramka</c>,
        /// <c>PipPageInv.as:391-395</c>). Null hides the frame.
        /// </summary>
        public Func<string> CurrentWeaponIdProvider { get; set; }

        /// <summary>
        /// The equipped weapon's loaded ammo base, for the ammo page's "loaded round sorts first"
        /// nudge (<c>PipPageInv.as:285-288</c>). Null disables the nudge.
        /// </summary>
        public Func<string> LoadedAmmoBaseProvider { get; set; }

        /// <summary>
        /// <c>World.w.hardInv</c>. Gates the mass column: the Oracle writes <c>item.mass</c> only
        /// when hard mode is on (<c>PipPageInv.as:462-465</c>), so with it off every entry's
        /// <see cref="PipInventoryEntry.Mass"/> is zeroed and the column renders empty — which is
        /// exactly the Oracle's output, not a missing value.
        /// </summary>
        public Func<bool> HardInventoryProvider { get; set; }

        /// <summary>
        /// The localisation document every name is read out of.
        ///
        /// <para><b>Why the source needs the document and not just the definitions.</b> The Oracle's
        /// rows have <i>no</i> name field — <c>Item.nazv</c> is <b>assigned</b> from
        /// <c>Res.txt</c> by the rule in <see cref="PipItemNames"/> (<c>Item.as:206-267</c>). The port's
        /// <see cref="PFE.Data.Definitions.ItemDefinition.displayName"/> is a different field that ships
        /// as the literal <c>"Item Name"</c> on all 500 item assets, because the importer never writes
        /// it. Reading the definition alone therefore prints the placeholder on every row — the
        /// play-test's "items have no name". The document is the only thing that can name them.</para>
        ///
        /// <para>Defaults to <see cref="PipTextTable.Empty"/>, which makes every lookup miss and
        /// degrades to the definition's own name and then the raw id — see
        /// <see cref="PipItemNames"/>. A source built without one still lists, which is what the
        /// fixtures rely on.</para>
        /// </summary>
        public PipTextTable TextTable { get; set; } = PipTextTable.Empty;

        public IReadOnlyList<PipInventoryEntry> Read()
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

        // ── Page 1: weapons (PipPageInv.as:64-177) ────────────────────────────

        private void AddWeapons(GameInventory inventory)
        {
            string currentWeaponId = CurrentWeaponIdProvider?.Invoke();

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                if (weapon == null) continue;

                // PipPageInv.as:79-80 — `if(_loc2_.respect != 3)`. A scheme-only weapon is not listed.
                if (weapon.Respect == WeaponRespect.SchemeOnly) continue;

                // **ItemId, not Definition.itemId.** `Definition` is the *ItemDefinition* field and is
                // null on every weapon built from a `<weapon>` row — which is every weapon the player
                // can own, because the weapon and item tables are disjoint (see GameWeaponInstance's
                // remarks). The guard that used to stand here tested `weapon.Definition == null` and so
                // skipped the entire dictionary: the Weapons page stayed empty while the player was
                // visibly holding a minigun. `ItemId` is the accessor that reads whichever of the two
                // definition fields is actually set.
                string id = weapon.ItemId;
                if (string.IsNullOrEmpty(id)) continue;

                bool hidden = weapon.Respect == WeaponRespect.Hidden;

                // PipPageInv.as:120-128 — the primary key is 1 when usable, 2 when not, and 3 for a
                // stored weapon. The order matters: a hidden weapon sorts after an unusable one, and
                // 3 is assigned last so it overrides both.
                int sort1 = weapon.IsAvailable ? 1 : 2;
                if (hidden) sort1 = 3;

                // **The definition accessor is WeaponDefinition, not Definition.** `Definition` is the
                // *ItemDefinition* field and is null on every weapon built from a `<weapon>` row (see
                // the ItemId remark above); the weapon's own asset comes back from the
                // `WeaponDefinition` property. Reaching for the wrong one here is a compile error on
                // skillLevel — which is how it was caught.
                WeaponDefinition definition = weapon.WeaponDefinition;

                _entries.Add(new PipInventoryEntry
                {
                    Id = id,

                    // Item.as:206-220 — a weapon is named from the *weapon* table, never the item
                    // table, and a variant from `id^variant` or `name + " - II"`. See PipItemNames.
                    Name = PipItemNames.Weapon(TextTable, id, weapon.Variant, weapon.Definition?.displayName),
                    Kind = PipInventoryKind.Weapon,
                    SubPage = PipInventoryList.WeaponsSubPage,

                    // PipPageInv.as:118-121 — the row's icon key is `"w" + skill`, with `w7` rewritten
                    // to `w6` because the clip has no distinct frame for telekinesis. `skill` is
                    // `WeaponDefinition.skillLevel`, which is AllData's `@skill` — verified 0
                    // mismatches on all 213 weapons — so no AllData read is needed here.
                    //
                    // (This used to be `string.Empty`, and the Oracle's `skill`/`lvl` sort keys below
                    // used to be 0 with a note that GameWeaponInstance had neither. Both were wrong:
                    // the definition carries both, under the names skillLevel and weaponLevel.)
                    CategoryKey = "w" + (definition != null && definition.skillLevel == 7
                        ? 6
                        : (definition != null ? definition.skillLevel : 0)),

                    // PipPageInv.as:129-139 — the second and third sort keys are the weapon's `skill`
                    // and `lvl`. `lvl` is `WeaponDefinition.weaponLevel` (AllData's `@lvl`, verified 0
                    // mismatches). The Oracle's `tip == 5` and `spell` overrides that replace `sort3`
                    // with `perslvl` / `900 + perslvl` (:132-135) are NOT ported: the port's weapon
                    // model has no `tip` on the instance, so a magic weapon sorts on its `lvl`.
                    Sort1 = sort1,
                    Sort2 = definition != null ? definition.skillLevel : 0,
                    Sort3 = definition != null ? definition.weaponLevel : 0,

                    // PipPageInv.as:140-143 — `hp` is the condition percentage, and the Oracle only
                    // writes it for `tip < 4` (thrown and magic weapons have no condition). The port's
                    // weapon model carries no tip, and no thrown or magic weapon exists in its weapon
                    // dictionary yet, so the column is always written.
                    Value = weapon.HealthPercent,
                    ValueIsPercent = true,

                    Available = weapon.IsAvailable,
                    Hidden = hidden,
                    Equipped = !string.IsNullOrEmpty(currentWeaponId) && currentWeaponId == id,

                    // PipPageInv.as:144-155 — the `ammo` column is **the whole stock for this weapon**:
                    // the bag's total for the round family plus the rounds in the magazine, and the
                    // `ammotip` column is the *name* of the round it is loaded with. The Oracle reads
                    // that name off the round's row in the item bag (`inv.items[ammoBase].nazv`,
                    // :151). The port keeps only one id for a loaded round (`LoadedAmmoType`) where the
                    // Oracle splits a base from a per-round type, so the same bag lookup is done with
                    // that id; the raw id is shown when the bag has no row for it, which is the Oracle's
                    // own "loaded with a round you hold none of" case.
                    //
                    // **The count used to be `weapon.CurrentAmmo` alone** — the magazine — which is the
                    // reported "the weapon tab shows the loaded rounds instead of the total". See
                    // AmmoColumnText for the two-branch rule and why `hold` is not already inside the
                    // bag total.
                    Extra = AmmoColumnText(inventory, weapon.LoadedAmmoType, weapon.CurrentAmmo),
                    ExtraTip = definition != null && definition.weaponType == WeaponType.Thrown
                        ? string.Empty
                        : AmmoTip(inventory, weapon.LoadedAmmoType),

                    Favorite = FavoriteLabel(inventory, id),
                });
            }
        }

        // ── Page 2: armour (PipPageInv.as:178-214) ────────────────────────────

        private void AddArmors(GameInventory inventory)
        {
            string currentArmorId = CurrentArmorId(inventory);

            foreach (KeyValuePair<string, GameArmorInstance> pair in inventory.Armors)
            {
                GameArmorInstance armor = pair.Value;
                if (armor == null || armor.Definition == null) continue;

                // PipPageInv.as:191 — `if(_loc7_.lvl >= 0)`. A negative level means the armour is not
                // owned in a listable state.
                if (armor.Level < 0) continue;

                string id = armor.Definition.itemId;

                _entries.Add(new PipInventoryEntry
                {
                    Id = id,

                    // Item.as:229-231 — `Res.txt("a", id)`. Armour is a `<armor>` element and never an
                    // `<item>` row, so it is named from the armour table.
                    Name = PipItemNames.Armor(TextTable, id, armor.Definition.displayName),
                    Kind = PipInventoryKind.Armor,
                    SubPage = PipInventoryList.ArmorSubPage,

                    // PipPageInv.as:201,211 — the primary key is `trol`, i.e. "armor" + the equipment
                    // slot, so body armour and amulets group together. sortOrder is the second key.
                    CategoryKey = "armor" + armor.Definition.armorTip,
                    Sort1 = armor.Definition.sortOrder,
                    Sort2 = 0,
                    Sort3 = 0,

                    // PipPageInv.as:199 — same condition percentage as a weapon.
                    Value = armor.HealthPercent,
                    ValueIsPercent = true,

                    Available = true,
                    Hidden = false,
                    Equipped = !string.IsNullOrEmpty(currentArmorId) && currentArmorId == id,

                    Extra = string.Empty,
                    ExtraTip = string.Empty,
                    Favorite = FavoriteLabel(inventory, id),
                });
            }
        }

        // ── Pages 3/4/5: items (PipPageInv.as:215-306) ────────────────────────

        private void AddItems(GameInventory inventory, bool hardInventory)
        {
            string loadedAmmoBase = LoadedAmmoBaseProvider?.Invoke();

            foreach (KeyValuePair<string, GameItemInstance> pair in inventory.Items)
            {
                GameItemInstance item = pair.Value;
                ItemDefinition definition = item?.Definition;
                if (definition == null) continue;

                // PipPageInv.as:229 — an empty stack, a nameless row, or one flagged `invis` is not
                // listed. The port's `isHidden` is the importer's read of that flag.
                if (item.Quantity <= 0) continue;
                if (definition.isHidden) continue;

                string id = definition.itemId;
                InventoryPage page = InventoryPageRules.PageOf(definition.type, definition.legacyTip);
                int subPage = PipInventoryList.SubPageFor(page);

                // PipPageInv.as:283-288 — the primary key is the item's category, and on the ammo
                // page a round the equipped weapon is loaded with is prefixed so it sorts first.
                bool isLoadedAmmo = subPage == PipInventoryList.AmmoSubPage
                                    && !string.IsNullOrEmpty(loadedAmmoBase)
                                    && (loadedAmmoBase == id || loadedAmmoBase == definition.baseItemId);

                _entries.Add(new PipInventoryEntry
                {
                    Id = id,

                    // Item.as:240-267 — the `@base` variant branch, then the item table, then the
                    // schematic override. This is the only thing that names an item: the definition's
                    // own `displayName` ships as the literal "Item Name" on all 500 assets, so printing
                    // it is what made every row read "Item Name". See PipItemNames.
                    Name = PipItemNames.Item(TextTable, id, definition.legacyTip, definition.baseItemId,
                        definition.modifierType, definition.workStation, definition.displayName),
                    Kind = PipInventoryKind.Item,
                    SubPage = subPage,

                    // The Oracle sorts on the *localised* category string (`Res.pipText(@tip)`). The
                    // port sorts on the raw `@tip` instead: it is the same Oracle data without the
                    // un-extracted string table, and it is locale-independent, so a fixture can pin it.
                    CategoryKey = definition.legacyTip ?? string.Empty,
                    Sort1 = definition.sortOrder,
                    Sort2 = 0,
                    Sort3 = 0,

                    // PipPageInv.as:461 — the value column is the stack count.
                    Value = item.Quantity,
                    ValueIsPercent = false,

                    // PipPageInv.as:462-465 — gated on hard mode. See HardInventoryProvider.
                    Mass = hardInventory ? definition.weight : 0f,
                    Count = item.Quantity,

                    Available = true,
                    Hidden = false,
                    Equipped = false,
                    IsNew = item.NewStatus == NewItemStatus.New,
                    IsRecent = item.NewStatus == NewItemStatus.Recent,

                    // PipPageInv.as:273-276,466-469 — the price is shown for valuables only.
                    ShowPrice = definition.type == ItemType.Valuable,
                    Extra = definition.basePrice.ToString(),

                    // PipPageInv.as:485-492 — `obj.cat.substring(2)`, where `cat` is
                    // `Res.pipText(@tip)` with a `Res.pipText("stuff")` fallback. The rule lives in
                    // PipBuckReadoutFormat so it can be executed offline; the raw `@tip` used to be
                    // written here, which printed "a"/"e" in a column meant to read "ammunition".
                    ExtraTip = PipBuckReadoutFormat.CategoryLabel(definition.legacyTip, TextTable),

                    IsLoadedAmmo = isLoadedAmmo,

                    // PipPageInv.as:485-492 — the pending drop count. The port has no drop queue: the
                    // right-click drop path is a hook on the page (see PipPageInvView.OnRowActivated),
                    // so nothing can set this yet, and 0 is the honest value.
                    PendingDrop = 0,

                    Favorite = FavoriteLabel(inventory, id),
                });
            }
        }

        // ── Shared ────────────────────────────────────────────────────────────

        /// <summary>
        /// The weapons page's <c>ammo</c> column — the rounds the player owns for this weapon, which is
        /// <c>inv.ammos[ammoBase] + hold</c> (<c>PipPageInv.as:148</c>) with the Oracle's fallback to
        /// <c>inv.items[ammo].kol</c> (<c>:152</c>). The arithmetic and the branch are
        /// <see cref="PipInventoryList.AmmoColumn"/>; this method only gathers the two bag totals.
        ///
        /// <para><b>The bag total is a family total.</b> <c>Invent.getKolAmmos</c>
        /// (<c>Invent.as:1562-1575</c>) adds <c>item.kol</c> for every bag row with a non-empty
        /// <c>@base</c> under that base — so <c>p556</c> and its armour-piercing and modded variants
        /// share one number, which is what the Oracle prints. A base round declares <i>itself</i> as its
        /// base (<c>&lt;item base='p556' id='p556'&gt;</c>), so the family total includes it without a
        /// special case.</para>
        ///
        /// <para><b>Why the marker is set by any row, not by the loaded round.</b>
        /// <c>inv.ammos[ammoBase] != null</c> is a property of the <i>item table</i>, not of the bag. The
        /// port cannot see the table, so it marks the base when any bag row declares it. The two differ
        /// only when the player holds nothing of that family at all, where both branches answer
        /// <c>0 + hold</c> — so the difference is unobservable.</para>
        ///
        /// <para><b>The empty case is blank, not zero.</b> The Oracle gates the entire block on
        /// <c>_loc2_.ammo != ""</c> and writes both columns as <c>""</c> otherwise
        /// (<c>PipPageInv.as:144</c>, <c>:410-413</c>) — a knife has no rounds, and printing a bare
        /// <c>0</c> in a column headed "rounds" is a different string from the Oracle's.</para>
        /// </summary>
        private static string AmmoColumnText(GameInventory inventory, string ammoBase, int roundsInWeapon)
        {
            if (string.IsNullOrEmpty(ammoBase)) return string.Empty;

            int byBase = 0;
            int ofTheRound = 0;
            bool ammoBaseIsABase = false;

            foreach (KeyValuePair<string, GameItemInstance> pair in inventory.Items)
            {
                GameItemInstance item = pair.Value;
                ItemDefinition definition = item?.Definition;
                if (definition == null) continue;

                // Invent.as:1570-1574 — `if(_loc2_.base != "") this.ammos[_loc2_.base] += _loc2_.kol`.
                if (!string.IsNullOrEmpty(definition.baseItemId) && definition.baseItemId == ammoBase)
                {
                    ammoBaseIsABase = true;
                    byBase += item.Quantity;
                }

                // PipPageInv.as:152 — `inv.items[_loc2_.ammo].kol`, the one round's own stack.
                if (definition.itemId == ammoBase) ofTheRound += item.Quantity;
            }

            return PipInventoryList
                .AmmoColumn(byBase, ofTheRound, ammoBaseIsABase, roundsInWeapon)
                .ToString();
        }

        /// <summary>
        /// The loaded round's display name, or the raw id when the item bag has no row for it —
        /// <c>PipPageInv.as:151</c>, <c>inv.items[ammoBase].nazv</c>.
        ///
        /// <para>See the call site for why the port looks up <c>LoadedAmmoType</c> where the Oracle
        /// looks up <c>ammoBase</c>. The id is returned unchanged on a miss rather than blanked: the
        /// Oracle's `nazv` would be `undefined` there, and a column that silently empties reads as a
        /// layout fault, while an id reads as "this round has no row" — which is the truth.</para>
        /// </summary>
        private string AmmoTip(GameInventory inventory, string ammoId)
        {
            if (string.IsNullOrEmpty(ammoId)) return string.Empty;

            ItemDefinition definition = inventory.Items.TryGetValue(ammoId, out GameItemInstance item)
                ? item?.Definition
                : null;

            if (definition == null) return ammoId;

            return PipItemNames.Item(TextTable, definition.itemId, definition.legacyTip,
                definition.baseItemId, definition.modifierType, definition.workStation,
                definition.displayName);
        }

        /// <summary>
        /// The favourite column's text.
        ///
        /// <para><b>The Oracle shows the bound key's name; the port shows the slot number.</b>
        /// <c>PipPageInv.setStatItem</c> (<c>:354-380</c>) maps a favourite slot to a key name through
        /// <c>World.w.ctr.retKey("keyWeapon" + n)</c>, which resolves against the controller's
        /// keybinding table — a table the port's <c>InputReader</c> does not expose as names. The slot
        /// number is the same fact without the un-extracted name, so it is shown in brackets rather
        /// than omitted, and the gap is recorded here.</para>
        /// </summary>
        private static string FavoriteLabel(GameInventory inventory, string id)
        {
            if (inventory.FavoriteSlots == null) return string.Empty;
            return inventory.FavoriteSlots.TryGetValue(id, out int slot) ? "[" + slot + "]" : string.Empty;
        }

        /// <summary>
        /// The equipped armour id. Read from <c>GameInventory</c> rather than through a provider
        /// because the inventory itself is the owner of that field
        /// (<c>GameInventory.CurrentArmorId</c>), unlike the weapon id, which callers set through the
        /// loadout and which is therefore injectable for a test.
        /// </summary>
        private static string CurrentArmorId(GameInventory inventory) => inventory.CurrentArmorId;
    }
}
