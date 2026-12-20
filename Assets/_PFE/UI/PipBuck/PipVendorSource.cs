using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.Systems.Trade;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// Where the trade page's rows and mutations come from — the port's seam for
    /// <c>PipPageVend</c>'s four readers (<c>vend.buys</c>, <c>inv.items</c>, <c>inv.weapons</c> /
    /// <c>inv.armors</c>, <c>vend.xml.task</c>) and its three writers (<c>inv.take</c>,
    /// <c>inv.money.kol</c>, <c>item.repair</c>).
    ///
    /// <para><b>Why an interface.</b> The page's list rules and its ledger are the part worth pinning,
    /// and pinning them means running them against a hand-made source — no player, no
    /// <c>ScriptableObject</c>, no campaign. The live reader
    /// (<see cref="PlayerVendorPageSource"/>) is the only class that knows about
    /// <c>GameInventory</c> and <c>CampaignManager</c>.</para>
    ///
    /// <para><b>The mutations are here and not on the page</b> for the same reason
    /// <c>PipPageInvView</c> hands row activations out: the bag has exactly one authoritative writer,
    /// and a view that reached into <c>GameInventory</c> would be a second one.</para>
    /// </summary>
    public interface IVendorPageSource : IVendorBuyFacts
    {
        /// <summary>Caps, level, barter, hard-inventory and the base flag.</summary>
        VendorPageContext Context { get; }

        /// <summary>
        /// AS3 <c>pers.barterMult</c> — pushed onto <c>vendor.multPrice</c> when the page opens
        /// (<c>PipBuck.as:414</c>). The port folds it into <c>CharacterStats.capsMult</c>
        /// (<c>VendorInventory.cs:106-110</c>), so this reads that field.
        /// </summary>
        float BarterMultiplier { get; }

        /// <summary>The item table row for an id, or <c>Exists = false</c>.</summary>
        /// <param name="variant">The shelf row's <c>^N</c> tier, 0 for a plain row — it selects the
        /// variant's name and its own <c>com[variant]@price</c>.</param>
        VendorItemFacts Item(string itemId, int variant = 0);

        /// <summary>How many of this id the player holds — the buy row's "you have".</summary>
        int PlayerStock(string itemId);

        /// <summary>The sell list — everything the player holds with an <c>@sell</c> price
        /// (<c>PipPageVend.as:236-275</c>).</summary>
        List<VendorSellRow> SellRows();

        /// <summary>The repair list — damaged weapons and armour (<c>PipPageVend.as:323-360</c>).</summary>
        /// <param name="vendorMult">The vendor's live <c>multPrice</c>.</param>
        /// <param name="armorMult">AS3 <c>pers.priceRepArmor</c> — the armour-only extra factor
        /// (<c>PipPageVend.as:829-850</c>).</param>
        List<VendorRepairRow> RepairRows(float vendorMult, float armorMult);

        /// <summary>The quest's state in the Oracle's numbering: 0 absent/not started, 1 in progress,
        /// 2 done, 3 reportable, 4 giveable.</summary>
        int QuestState(string questId, string npcId = "");

        /// <summary>The quest's display name, or null to fall back to the id.</summary>
        string QuestName(string questId);

        /// <summary>Player level for the vendor task land gate (<c>pers.level</c>).</summary>
        int PlayerLevel { get; }

        /// <summary>Land facts for the vendor task land gate, or null for an unknown land.</summary>
        PipTaskLandFacts Land(string landId);

        /// <summary>Authored quest facts, or null when the campaign does not know the quest.</summary>
        QuestFacts QuestFacts(string questId);

        /// <summary>Live quest runtime state, or null when the quest is not in the journal.</summary>
        QuestRuntimeState QuestRuntime(string questId);

        /// <summary>
        /// A skill's level, for the quest board's <c>skill</c>/<c>skilln</c> gate
        /// (<c>PipPageVend.as:382-396</c>). <b>Not</b> the same value as
        /// <see cref="VendorPageContext.BarterLevel"/>: the vendor's row gates read
        /// <c>pers.barterLvl</c>, the task gates read the <i>skill</i> table.
        /// </summary>
        int SkillLevel(string skillId);

        // ── mutations ─────────────────────────────────────────────────────────

        /// <summary><c>inv.take(item, 1)</c> — land a purchased row in the bag.</summary>
        /// <param name="variant">
        /// The shelf row's <c>^N</c> tier — <c>VendorStock.Variant</c>. AS3's <c>Item</c> carries it and
        /// <c>Invent.take</c> hands it to <c>addWeapon</c>, so buying the unique gives the unique. Dropping
        /// it here bought a <c>ice^1</c> and delivered a plain <c>ice</c> — at the unique's price.
        /// </param>
        bool AddPurchased(string itemId, int count, int variant = 0);

        /// <summary><c>inv.items[key] -= bou</c> — remove a sold row from the bag.</summary>
        bool RemoveSold(string itemId, int count);

        /// <summary><c>inv.money.kol -= ceil(kolBou)</c>. False when the player cannot pay.</summary>
        bool SpendCaps(int amount);

        /// <summary><c>inv.money.kol += floor(kolSell)</c>.</summary>
        void ReceiveCaps(int amount);

        /// <summary>Restore durability on the item a repair row names.</summary>
        bool RepairItem(string rid, float amount);

        /// <summary>The quest row's click — <c>addQuest</c> for a new task, the give/report pair for
        /// one already in the journal (<c>PipPageVend.as:861-880</c>).</summary>
        void ActivateQuest(string questId, int state, string npcId = "");
    }

    /// <summary>
    /// Reads the trade page out of the live player and campaign — the port of the four loops in
    /// <c>PipPageVend.setSubPages</c>.
    ///
    /// <para><b>Everything is resolved through a <c>Func</c>, for the reason
    /// <see cref="PlayerPipInventorySource"/> documents:</b> the player is assembled in
    /// <c>PlayerController.Awake</c> and the PipBuck in a later <c>Start</c>, so a constructor that
    /// captured the instance would bind null once and show an empty shelf forever.</para>
    /// </summary>
    public sealed class PlayerVendorPageSource : IVendorPageSource
    {
        private readonly Func<GameInventory> _inventory;
        private readonly Func<CharacterStats> _stats;
        private readonly Func<string, ItemDefinition> _resolveItem;

        private readonly List<VendorSellRow> _sellRows = new List<VendorSellRow>();
        private readonly List<VendorRepairRow> _repairRows = new List<VendorRepairRow>();

        /// <param name="inventory">The live bag. Resolved per read — see the class summary.</param>
        /// <param name="stats">The live player stats, for level / barter / caps multiplier.</param>
        /// <param name="resolveItem">Id → item row. <c>GameInventory</c> has no item resolver of its
        /// own (only <c>PlayerInventory</c> does), so it is passed in rather than reached for.</param>
        public PlayerVendorPageSource(Func<GameInventory> inventory, Func<CharacterStats> stats,
            Func<string, ItemDefinition> resolveItem)
        {
            _inventory = inventory;
            _stats = stats;
            _resolveItem = resolveItem;
        }

        /// <summary><c>World.w.hardInv</c>. Gates <c>hardinv</c> rows (<c>PipPageVend.as:149</c>).</summary>
        public Func<bool> HardInventoryProvider { get; set; }

        /// <summary><c>World.w.loc.base</c>. Gates the sell-side purse test (<c>:962-966</c>).</summary>
        public Func<bool> InBaseProvider { get; set; }

        /// <summary><c>World.w.game.triggers</c>, for the <c>trigger</c> gate (<c>:147</c>).</summary>
        public Func<string, bool> TriggerIsOneProvider { get; set; }

        /// <summary>
        /// The live campaign — thread E's replacement for reading <c>CampaignManager.Current</c>
        /// inside this source. Set by the PipBuck bootstrapper (injected there); when unset, the
        /// sites below fall back to the tracked static, which serves the containerless paths.
        /// </summary>
        public Func<CampaignManager> CampaignProvider { get; set; }

        /// <summary>AS3 <c>pers.priceRepArmor</c> (<c>Pers.as:105</c>, default 0.5).</summary>
        public Func<float> RepairArmorMultiplierProvider { get; set; }

        /// <summary>The player's companion — the owl repair row (<c>PipPageVend.as:308-320</c>).</summary>
        public Func<PFE.Entities.Pets.PetCompanion> PetProvider { get; set; }

        /// <summary>
        /// Id → weapon row — <c>AllData.d.weapon</c>, the table the item resolver <b>cannot</b> answer
        /// for (<c>Item.as:157-160</c>: a weapon id is looked up in <c>d.weapon</c>, never <c>d.item</c>).
        ///
        /// <para><b>Without this the weapon vendor sold unnamed, priceless rows.</b> The shelf's name
        /// and price both come from <see cref="Item"/>, which only asked the item table, so every
        /// weapon on <c>vendor_weapon</c>'s 20-odd rows fell back to its raw id ("p10s", "shotgun^1")
        /// and to a price of <c>0</c> — which reads as "the weapon vendor doesn't sell weapons". The
        /// price is real: a weapon's trader price is <c>&lt;com&gt;@price</c>, not a root attribute
        /// (<c>Item.as:354-356</c>), which is why the item table never had it.</para>
        /// </summary>
        public Func<string, WeaponDefinition> WeaponResolver { get; set; }

        /// <summary>
        /// Id → the <c>&lt;item&gt;</c> row's attribute run, or <b>null</b> when there is no row —
        /// <c>AllData.d.item.(@id == id)</c>, the element <c>new Item(...)</c> keeps as <c>xml</c>
        /// (<c>Item.as:159-289</c>).
        ///
        /// <para><b>Without this the whole item shelf is priced at the asset placeholder.</b> Every one
        /// of the 500 <c>ItemDefinition</c> assets carries <c>basePrice: 10</c> / <c>sellPrice: 5</c>
        /// (491 of 500 are exactly 10; the other nine are the spells, imported by hand) because the item
        /// importer that would fill them is owner-only here. So <c>vendor_medic</c> sold
        /// <c>impl_skin</c> — a 10 000-cap implant — for 10 caps, and every implant was also
        /// <i>sellable</i> at 5 because the placeholder <c>@sell</c> was positive. See
        /// <see cref="PFE.Systems.Items.ItemPriceRules"/>, which is what reads this.</para>
        /// </summary>
        public Func<string, string> ItemRowAttrsProvider { get; set; }

        /// <summary>The localisation document every name is read out of. See
        /// <see cref="PipItemNames"/> for why the definition alone prints the placeholder.</summary>
        public PipTextTable TextTable { get; set; } = PipTextTable.Empty;

        /// <summary>
        /// The row's primary sort key — <c>Res.pipText(b.tip)</c> (<c>PipPageVend.as:213</c>). A
        /// missing key renders as <c>*p_…</c> from the document, which would sort the whole shelf under
        /// a star; the raw tip is the honest fallback.
        /// </summary>
        private string SortNameFor(string tip)
        {
            if (string.IsNullOrEmpty(tip)) return string.Empty;

            string text = TextTable != null ? TextTable.Pip(tip) : null;
            if (string.IsNullOrEmpty(text) || text.StartsWith("*", StringComparison.Ordinal)) return tip;
            return text;
        }

        public VendorPageContext Context
        {
            get
            {
                GameInventory inventory = _inventory?.Invoke();
                CharacterStats stats = _stats?.Invoke();

                return new VendorPageContext
                {
                    Caps = inventory != null ? inventory.Money : 0,
                    Level = stats != null ? stats.Level : 1,
                    BarterLevel = stats != null ? stats.barterLvl : 0,
                    HardInventory = HardInventoryProvider != null && HardInventoryProvider(),
                    InBase = InBaseProvider != null && InBaseProvider(),
                    CategoryFilter = string.Empty
                };
            }
        }

        /// <summary>
        /// AS3 <c>pers.barterMult</c> (<c>Pers.as:313</c>, default 1). Folded into
        /// <c>CharacterStats.capsMult</c> by the port — see <c>VendorInventory.GetPriceMultiplier</c>,
        /// which documents the fold.
        /// </summary>
        public float BarterMultiplier
        {
            get
            {
                CharacterStats stats = _stats?.Invoke();
                return stats != null ? stats.capsMult : 1f;
            }
        }

        public VendorItemFacts Item(string itemId, int variant = 0)
        {
            var facts = new VendorItemFacts { Exists = false };
            if (string.IsNullOrEmpty(itemId)) return facts;

            ItemDefinition definition = _resolveItem?.Invoke(itemId);
            if (definition == null)
            {
                // ── The weapon table, which the item resolver cannot answer ───────────────────────
                //
                // `new Item(tip, id, …)` looks a weapon up in `AllData.d.weapon` (`Item.as:157-160`),
                // and `PipPageVend.as:172-179` reads `b.nazv`/`b.price` off that same object. Asking
                // only the item table left every weapon row named by its id and priced 0.
                WeaponDefinition weapon = WeaponResolver?.Invoke(itemId);
                if (weapon == null) return facts;

                facts.Exists = true;
                // `Res.txt("w", id)` with the shelf row's own `^N` — `Item.as:206-219` names a variant
                // from `id^N` and falls back to `name + " - II"`. Passing 0 here labelled every unique
                // as its base weapon, so a player could not tell which row they were buying.
                facts.Name = PipItemNames.Weapon(TextTable, weapon.weaponId, variant, weapon.displayName);
                facts.Tip = "weapon";
                // `Item.getPrice()` (`Item.as:352-372`): a `<com>` row's `@price` wins over the root
                // attribute, and a weapon has ONLY the `<com>` form. `sost`/`pmult`/`mp` are applied
                // later by VendorTradeRules.BuyUnitPrice, exactly as `getPrice` chains them.
                facts.Price = (int)Math.Round(weapon.comPrice);
                // `com[variant].@price` when the unique authors one — 9 of the 71 do, and for those the
                // oracle uses it instead of the ×3 fallback.
                facts.VariantPrice = WeaponVariantStats.VariantPrice(weapon);
                // Weapons are not in the sell list — `PipPageVend.as:237` iterates `inv.items` only —
                // so a sell price here would be a number nothing reads.
                facts.SellPrice = 0;
                return facts;
            }

            facts.Exists = true;
            facts.Name = PipItemNames.Item(TextTable, definition.itemId, definition.legacyTip,
                definition.baseItemId, definition.modifierType, definition.workStation,
                definition.displayName);
            facts.Tip = string.IsNullOrEmpty(definition.legacyTip) ? "misc" : definition.legacyTip;

            // `Item.getPrice()` / `getMultPrice()` (`Item.as:352-383`) read the ROW, not the imported
            // asset — and the asset is a placeholder on 491 of 500 items. The row is the authority;
            // the asset's value is only the answer when the mirror has no row at all (offline, or a
            // TextAsset that was not shipped). See ItemPriceRules for the measurements.
            string rowAttrs = ItemRowAttrsProvider?.Invoke(itemId);
            facts.Price = PFE.Systems.Items.ItemPriceRules.BuyBase(rowAttrs, definition.basePrice);
            facts.SellPrice = PFE.Systems.Items.ItemPriceRules.SellPrice(rowAttrs, definition.sellPrice);
            return facts;
        }

        public int PlayerStock(string itemId)
        {
            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null || string.IsNullOrEmpty(itemId)) return 0;

            if (inventory.Items.TryGetValue(itemId, out GameItemInstance item)) return item.Quantity;
            if (inventory.Weapons.ContainsKey(itemId)) return 1;
            if (inventory.Armors.ContainsKey(itemId)) return 1;
            return 0;
        }

        // ── the guards ────────────────────────────────────────────────────────

        public bool OwnsScheme(string itemId) => PlayerStock(itemId) > 0;

        /// <summary>
        /// <c>PipPageVend.as:137</c> — "not a weapon at a variant ≤ the player's". The Oracle walks its
        /// weapon list for the same base id and compares <c>variant</c>.
        /// </summary>
        public bool OwnsWeaponVariantAtLeast(string itemId, int variant)
        {
            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null) return false;

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                string baseId = weapon.ItemId;
                if (!string.Equals(baseId, itemId, StringComparison.Ordinal)) continue;
                if (weapon.Variant >= variant) return true;
            }

            return false;
        }

        public bool OwnsArmor(string itemId)
        {
            GameInventory inventory = _inventory?.Invoke();
            return inventory != null && inventory.Armors.ContainsKey(itemId);
        }

        public bool OwnsArt(string itemId) => PlayerStock(itemId) > 0;

        public bool TriggerIsOne(string triggerName)
        {
            return TriggerIsOneProvider != null && TriggerIsOneProvider(triggerName);
        }

        // ── the lists ─────────────────────────────────────────────────────────

        public List<VendorSellRow> SellRows()
        {
            _sellRows.Clear();

            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null) return _sellRows;

            // PipPageVend.as:236-275 — every `inv.items` row whose @sell is above zero. AS3's
            // `inv.items` holds weapons and armour too (they are Items there), so the port's three
            // maps are all walked here.
            foreach (KeyValuePair<string, GameItemInstance> pair in inventory.Items)
            {
                ItemDefinition definition = pair.Value?.Definition;
                if (definition == null) continue;

                // The `@sell` gate is the row's, not the asset's — the asset carries the placeholder 5
                // on 491 of 500 items, which listed every implant/artefact/instrument in the bag as
                // sellable. AS3 lists only rows with a positive `@sell`, and none of the 15
                // impl/art/instr rows has one. See ItemPriceRules.
                int sellPrice = PFE.Systems.Items.ItemPriceRules.SellPrice(
                    ItemRowAttrsProvider?.Invoke(definition.itemId), definition.sellPrice);
                if (sellPrice <= 0) continue;

                _sellRows.Add(new VendorSellRow
                {
                    Rid = definition.itemId,
                    Id = definition.itemId,
                    Tip = string.IsNullOrEmpty(definition.legacyTip) ? "misc" : definition.legacyTip,
                    Name = PipItemNames.Item(TextTable, definition.itemId, definition.legacyTip,
                        definition.baseItemId, definition.modifierType, definition.workStation,
                        definition.displayName),
                    Kol = pair.Value.Quantity,
                    Price = sellPrice,
                    SortName = SortNameFor(definition.legacyTip)
                });
            }

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                // A weapon built from the weapon table has no ItemDefinition (the port keeps two
                // definition fields, see GameWeaponInstance:25-45), so the item row is resolved by id —
                // and it is the item row that carries `@sell`, which is the price the Oracle shows.
                ItemDefinition definition = weapon.Definition ?? _resolveItem?.Invoke(weapon.ItemId);
                if (definition == null) continue;

                // Same row-vs-asset rule as the item loop. It only bites the 32 ids that are BOTH a
                // weapon and an item row (`grenade`, `molotov`, `dinamit`, …): no `<weapon>` row carries
                // `@sell` at all (measured: 0 of 213), which is why a plain gun is not in the sell list
                // in the Oracle either.
                int weaponSell = PFE.Systems.Items.ItemPriceRules.SellPrice(
                    ItemRowAttrsProvider?.Invoke(definition.itemId), definition.sellPrice);
                if (weaponSell <= 0) continue;

                string rid = weapon.Variant > 0 ? weapon.ItemId + "^" + weapon.Variant : weapon.ItemId;
                _sellRows.Add(new VendorSellRow
                {
                    Rid = rid,
                    Id = weapon.ItemId,
                    Tip = "weapon",
                    Name = PipItemNames.Weapon(TextTable, weapon.ItemId, weapon.Variant, definition.displayName),
                    Kol = 1,
                    Price = weaponSell,
                    SortName = SortNameFor("weapon")
                });
            }

            foreach (KeyValuePair<string, GameArmorInstance> pair in inventory.Armors)
            {
                GameArmorInstance armor = pair.Value;
                ItemDefinition definition = armor.Definition;
                if (definition == null) continue;

                // Same row-vs-asset rule as the item and weapon loops: every ItemDefinition asset
                // carries the placeholder sellPrice: 5, so the sellable gate and the price come from
                // the item row's @sell (ItemPriceRules).
                int armorSell = PFE.Systems.Items.ItemPriceRules.SellPrice(
                    ItemRowAttrsProvider?.Invoke(definition.itemId), definition.sellPrice);
                if (armorSell <= 0) continue;

                _sellRows.Add(new VendorSellRow
                {
                    Rid = definition.itemId,
                    Id = definition.itemId,
                    Tip = "armor",
                    Name = PipItemNames.Armor(TextTable, definition.itemId, definition.displayName),
                    Kol = 1,
                    Price = armorSell,
                    SortName = SortNameFor("armor")
                });
            }

            VendorTradeRules.SortSellRows(_sellRows);
            return _sellRows;
        }

        public List<VendorRepairRow> RepairRows(float vendorMult, float armorMult)
        {
            _repairRows.Clear();

            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null) return _repairRows;

            // PipPageVend.as:309-322 — the owl row appears when the player holds the "owl" item and
            // its health is below maximum. `repOwl = 2` money per HP (`:27`).
            GameItemInstance owlItem = inventory.GetItem("owl");
            if (owlItem != null && owlItem.Quantity > 0 && PetProvider != null)
            {
                PFE.Entities.Pets.PetCompanion pets = PetProvider();
                if (pets != null && pets.OwlHp < pets.OwlMaxHp)
                {
                    float maxHp = pets.OwlMaxHp;
                    int price = (int)System.Math.Ceiling(maxHp * 2f * vendorMult);
                    if (price > 0)
                    {
                        _repairRows.Add(new VendorRepairRow
                        {
                            Rid = "owl",
                            Id = "owl",
                            Tip = "instr",
                            Name = owlItem.Definition != null && !string.IsNullOrEmpty(owlItem.Definition.displayName)
                                ? owlItem.Definition.displayName
                                : "owl",
                            Hp = pets.OwlHp,
                            MaxHp = maxHp,
                            Price = price
                        });
                    }
                }
            }

            foreach (KeyValuePair<string, GameWeaponInstance> pair in inventory.Weapons)
            {
                GameWeaponInstance weapon = pair.Value;
                ItemDefinition definition = weapon.Definition ?? _resolveItem?.Invoke(weapon.ItemId);

                // PipPageVend.as:327 — `w.tip != 0 && w.tip != 4 && w.respect != 1 && w.hp < w.maxhp`.
                int weaponTip = weapon.WeaponDefinition != null
                    ? (int)weapon.WeaponDefinition.weaponType
                    : -1;
                bool hidden = weapon.Respect == WeaponRespect.Hidden;
                if (!VendorTradeRules.IsRepairable("weapon", weapon.CurrentHealth, weapon.MaxHealth,
                        hidden, weaponTip)) continue;

                // PipPageVend.as:829-850 — `mp = 1` for a weapon. The repair base is the item row's
                // price when the mirror has one, then the weapon row's variant price, then comPrice —
                // the item asset's basePrice is the placeholder 10, not data.
                string weaponRowAttrs = definition != null
                    ? ItemRowAttrsProvider?.Invoke(definition.itemId)
                    : null;
                float basePrice = 0f;
                if (PFE.Systems.Items.ItemPriceRules.HasPrice(weaponRowAttrs))
                {
                    basePrice = PFE.Systems.Items.ItemPriceRules.BuyBase(weaponRowAttrs, 0);
                }

                if (basePrice <= 0f && weapon.WeaponDefinition != null)
                {
                    float variantPrice = weapon.Variant > 0
                        ? WeaponVariantStats.VariantPrice(weapon.WeaponDefinition)
                        : 0f;
                    basePrice = variantPrice > 0f ? variantPrice : weapon.WeaponDefinition.comPrice;
                }

                if (basePrice <= 0f && definition != null)
                {
                    basePrice = definition.basePrice;
                }

                if (basePrice <= 0f) continue;

                int price = VendorTradeRules.RepairPrice(basePrice, weapon.CurrentHealth,
                    weapon.MaxHealth, vendorMult, 1f);

                _repairRows.Add(new VendorRepairRow
                {
                    Rid = weapon.Variant > 0 ? weapon.ItemId + "^" + weapon.Variant : weapon.ItemId,
                    Id = weapon.ItemId,
                    Tip = "weapon",
                    Name = PipItemNames.Weapon(TextTable, weapon.ItemId, weapon.Variant,
                        definition != null ? definition.displayName : null),
                    Hp = weapon.CurrentHealth,
                    MaxHp = weapon.MaxHealth,
                    Price = price
                });
            }

            foreach (KeyValuePair<string, GameArmorInstance> pair in inventory.Armors)
            {
                GameArmorInstance armor = pair.Value;
                ItemDefinition definition = armor.Definition;
                if (definition == null) continue;
                if (!VendorTradeRules.IsRepairable("armor", armor.CurrentHealth, armor.MaxHealth)) continue;

                // Same row-vs-asset rule as the sell loop: the asset's basePrice is the placeholder
                // 10, while the item row carries the real @price the Oracle repairs against
                // (PipPageVend.as:327-360, :594).
                int basePrice = PFE.Systems.Items.ItemPriceRules.BuyBase(
                    ItemRowAttrsProvider?.Invoke(definition.itemId), definition.basePrice);
                if (basePrice <= 0) continue;

                int price = VendorTradeRules.RepairPrice(basePrice, armor.CurrentHealth,
                    armor.MaxHealth, vendorMult, armorMult);

                _repairRows.Add(new VendorRepairRow
                {
                    Rid = definition.itemId,
                    Id = definition.itemId,
                    Tip = "armor",
                    Name = PipItemNames.Armor(TextTable, definition.itemId, definition.displayName),
                    Hp = armor.CurrentHealth,
                    MaxHp = armor.MaxHealth,
                    Price = price
                });
            }

            VendorTradeRules.SortRepairRows(_repairRows);
            return _repairRows;
        }

        // ── quests ────────────────────────────────────────────────────────────

        /// <summary>
        /// The Oracle's row <c>state</c>, mapped onto the port's quest model.
        ///
        /// <para><b>Two of the Oracle's four values are not distinguishable in the port yet.</b> AS3
        /// splits an in-progress quest into "giveable" (4) and "reportable" (3) from its own sub-stage
        /// bookkeeping; the port's <c>QuestRuntimeState</c> carries subs but nothing exposes the
        /// give/report readiness, so 1 is reported for both. The consequence is named on the page: the
        /// Quests sub-tab's "!" sign cannot light from this source yet.</para>
        /// </summary>
        public int QuestState(string questId, string npcId = "")
        {
            CampaignManager campaign = CampaignProvider?.Invoke();
            if (campaign == null || string.IsNullOrEmpty(questId)) return 0;

            return campaign.GetVendorQuestState(questId, npcId, PlayerStock);
        }

        public string QuestName(string questId)
        {
            CampaignManager campaign = CampaignProvider?.Invoke();
            if (campaign == null || string.IsNullOrEmpty(questId)) return null;

            QuestDefinition quest = campaign.Catalog?.GetQuest(questId);
            return string.IsNullOrEmpty(quest?.questTitle) ? null : quest.questTitle;
        }

        public int PlayerLevel
        {
            get
            {
                CharacterStats stats = _stats?.Invoke();
                return stats != null ? stats.Level : 0;
            }
        }

        public PipTaskLandFacts Land(string landId)
        {
            if (string.IsNullOrEmpty(landId)) return null;
            CampaignManager campaign = CampaignProvider?.Invoke();
            LandDefinition definition = campaign?.Catalog?.GetLand(landId);
            if (definition == null) return null;

            bool access = false;
            bool visited = false;
            if (campaign.LandStates != null &&
                campaign.LandStates.TryGet(landId, out PFE.Systems.Campaign.LandRuntimeState state) &&
                state != null)
            {
                access = state.access;
                visited = state.visited;
            }

            return new PipTaskLandFacts
            {
                Access = access,
                Visited = visited,
                Difficulty = definition.baseDifficulty,
            };
        }

        public QuestFacts QuestFacts(string questId)
        {
            CampaignManager campaign = CampaignProvider?.Invoke();
            return campaign != null && !string.IsNullOrEmpty(questId)
                ? campaign.GetQuestFacts(questId)
                : null;
        }

        public QuestRuntimeState QuestRuntime(string questId)
        {
            CampaignManager campaign = CampaignProvider?.Invoke();
            if (campaign == null || string.IsNullOrEmpty(questId)) return null;
            return campaign.TryGetQuestRuntime(questId, out QuestRuntimeState runtime) ? runtime : null;
        }

        /// <summary>
        /// <c>pers.getSkLevel(pers.skills[id])</c> — the skill table, not <c>barterLvl</c>. The quest
        /// board's <c>skill</c>/<c>skilln</c> gate reads this (<c>PipPageVend.as:382-396</c>).
        /// </summary>
        public int SkillLevel(string skillId)
        {
            CharacterStats stats = _stats?.Invoke();
            return stats != null && !string.IsNullOrEmpty(skillId) ? stats.GetSkillLevel(skillId) : 0;
        }

        public void ActivateQuest(string questId, int state, string npcId = "")
        {
            CampaignManager campaign = CampaignProvider?.Invoke();
            if (campaign == null || string.IsNullOrEmpty(questId)) return;

            // PipPageVend.as:861-880 — an existing quest runs chGive + chReport; a new one is added.
            if (state == 0 || !campaign.TryGetQuestRuntime(questId, out _))
            {
                campaign.AddQuest(questId);
                return;
            }

            campaign.GiveQuestItems(questId, true, PlayerStock);
            campaign.ReportQuest(questId, npcId, true);
        }

        // ── mutations ─────────────────────────────────────────────────────────

        public bool AddPurchased(string itemId, int count, int variant = 0)
        {
            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null || count <= 0) return false;

            // ── The route is chosen by the ROW, not by the table that happens to answer ─────────────
            //
            // AS3 `Invent.take()` dispatches on the item's tip (`Invent.as:1053-1100`): a weapon goes
            // through `addWeapon`, an armour through `addArmor`, and everything else through the stack
            // path. This method used to ask only the item resolver, and an armour id DOES resolve
            // there — armour rows are item rows (`ItemDefinition.IsArmour` is true for them, which is
            // why `PlayerInventory.Construct` builds its armour resolver out of the item one). So the
            // armour landed as a *stack of an item* in `items`, where the Armor sub-tab never looks,
            // while the caps had already left the purse.
            //
            // That is the reported "I buy armour, the caps go, the armour never appears". The caps
            // debit is not the bug and must not be moved after the grant: `trade()` debits first in
            // the Oracle too (`PipPageVend.as:948`), and a grant-then-debit order would let a failed
            // debit hand out free stock.
            ItemDefinition definition = _resolveItem?.Invoke(itemId);

            if (definition != null)
            {
                if (definition.IsArmour)
                {
                    // `AddArmor` refuses a duplicate by design (`armors.ContainsKey`), and the page's
                    // guard 4 already hides armour the player owns — so a refusal here means the two
                    // disagree, not that the player did something wrong.
                    return inventory.AddArmor(itemId) != null;
                }

                return inventory.AddItem(definition, count);
            }

            // A weapon id has no item row — the two tables are separate (Invent.as:1049+ routes
            // weapons through addWeapon). `AddWeapon` resolves the weapon table itself and reports
            // its own miss.
            //
            // The tier is handed over rather than applied here: `AddWeapon` owns the instance, and its
            // constructor reads `char[variant].@maxhp` for the durability (Invent.as:1068-1075), so the
            // shelf's `^N` reaches the bag intact.
            if (inventory.AddWeapon(itemId, float.MaxValue, 0, WeaponRespect.Active, variant) != null)
                return true;

            // Last resort: an armour id whose asset is missing from the ITEM registry but present in
            // the armour one. `AddArmor` resolves through `ArmorDefinitionResolver`, which is a
            // different lookup with a different failure mode, so asking it costs one dictionary hit
            // and turns a silent "paid for nothing" into a grant.
            return inventory.AddArmor(itemId) != null;
        }

        public bool RemoveSold(string itemId, int count)
        {
            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null || count <= 0) return false;
            return inventory.RemoveItem(itemId, count);
        }

        public bool SpendCaps(int amount)
        {
            GameInventory inventory = _inventory?.Invoke();
            return inventory != null && inventory.TrySpendMoney(amount);
        }

        public void ReceiveCaps(int amount)
        {
            _inventory?.Invoke()?.AddMoney(amount);
        }

        public bool RepairItem(string rid, float amount)
        {
            GameInventory inventory = _inventory?.Invoke();
            if (inventory == null || amount <= 0f) return false;

            // The row's rid carries the `^N` variant; the bags are keyed by the bare id.
            CampaignDataParser.SplitVariant(rid, out string baseId, out _);

            if (baseId == "owl")
            {
                PFE.Entities.Pets.PetCompanion pets = PetProvider?.Invoke();
                if (pets == null) return false;
                pets.RepairOwl(amount);
                return true;
            }

            if (inventory.Weapons.TryGetValue(baseId, out GameWeaponInstance weapon))
            {
                weapon.Repair(amount);
                return true;
            }

            if (inventory.Armors.TryGetValue(baseId, out GameArmorInstance armor))
            {
                armor.Repair(amount);
                return true;
            }

            return false;
        }
    }
}
