using UnityEngine;
using PFE.ModAPI;
#if ODIN_INSPECTOR
using Sirenix.OdinInspector;
#endif

namespace PFE.Data.Definitions
{
    /// <summary>
    /// ScriptableObject definition for item data.
    /// Replaces XML-based item definitions from AllData.as in ActionScript.
    /// Create instances via Assets > Create > PFE > Item Definition
    ///
    /// Supports ~500 items including: consumables, components, keys, medical items,
    /// crafting materials, books, equipment, and special items.
    /// </summary>
    [CreateAssetMenu(fileName = "NewItemDef", menuName = "PFE/Item Definition")]
    public class ItemDefinition : ScriptableObject, IGameContent, PFE.Systems.Inventory.IItemStats
    {
        [Header("Identity")]
        [Tooltip("Unique ID for this item")]
        public string itemId;

        // IItemStats
        string PFE.Systems.Inventory.IItemStats.itemId => itemId;
        ItemType PFE.Systems.Inventory.IItemStats.type => type;

        // IGameContent
        string IGameContent.ContentId => itemId;
        ContentType IGameContent.ContentType => ContentType.Item;

        // Legacy property for compatibility
        public string ID => itemId;

#if ODIN_INSPECTOR
        [BoxGroup("Core")]
#else
        [Header("Core")]
#endif
        [Tooltip("Primary type classification")]
        public ItemType type;

        [Tooltip("For variants - references base item ID")]
        public string baseItemId;

        [Tooltip("Modifier type for ammo variants")]
        public int modifierType = 0;

        /// <summary>
        /// AS3 <c>@work</c> — the station a schematic is made at, verbatim (<c>work</c>, <c>lab</c>,
        /// <c>stove</c>, <c>expl</c>).
        ///
        /// <para><b>Why this is stored raw rather than as an enum.</b> The Oracle reads the attribute
        /// three ways, and only one of them is a station: <c>Item.as:262-266</c> tests
        /// <c>@work == "work"</c> to choose between the words <c>scheme1</c> and <c>recipe</c> for a
        /// schematic's <i>name</i>, <c>PipPageWork.as</c> uses the rest to decide which page can build
        /// it, and the crafting tables key on it. An enum would collapse the four values to what this
        /// one caller needs and lose the other two answers — the same reasoning as
        /// <see cref="legacyTip"/>.</para>
        ///
        /// <para>Measured on the shipped file: all 75 <c>tip='scheme'</c> rows carry it —
        /// 20 <c>work</c>, 23 <c>lab</c>, 21 <c>stove</c>, 11 <c>expl</c> — and no other row does.
        /// Empty on an asset imported before this field was read, which is what the importer's repair
        /// pass fills.</para>
        /// </summary>
        [Tooltip("Raw AS3 @work — the crafting station for a schematic ('' on every other row).")]
        public string workStation;

        [Tooltip("Inventory category for UI filtering")]
        public InventoryCategory inventoryCategory = InventoryCategory.General;

        [Tooltip("Hide from inventory UI")]
        public bool isHidden = false;

        [Tooltip("Keep container after using")]
        public bool keepContainer = false;

        [Tooltip("Can only be sold, not used")]
        public bool isSellOnly = false;

        // ── Legacy (raw AS3 attributes) ───────────────────────────────────────
        // The two raw classification strings off the AllData.as <item> row, kept verbatim.
        //
        // WHY `type` IS NOT ENOUGH. `type` is a coarse enum stamped from `tip` by
        // FixDataImport.GetItemTypeFromSource, and that mapping is many-to-one: `compa`, `compm`,
        // `compe`, `compp` and `compw` ALL become ItemType.Component. The loot tables are keyed on the
        // DISTINCT strings — LootGen.init builds arr[item.@tip] per raw tip (LootGen.as:81-86) — so a
        // consumer holding only the enum cannot reconstruct the pools. Same reasoning, and the same
        // fix, as MapObjectDefinition.legacyTip.
        //
        // `tip2` IS NOT DECORATIVE — IT OPENS A SECOND LOOT POOL. init() pushes the row into
        // arr[item.@tip2] as well as arr[item.@tip] (LootGen.as:98-112), and the two pools read their
        // weight from different attributes: the primary pool uses @chance defaulting to 1 (:89), while
        // the tip2 pool uses @chance2 falling back to @chance and then to 0 (:108). Dropping this
        // field silently empties arr["eda"] and arr["co"].
        //
        // Both are populated by SimpleDataImporter.ImportItems, through ItemXmlRows, so the reader
        // that the offline fixture exercises is the reader that runs. They are empty on an asset made
        // by hand or by an older import, which is what the importer's repair pass detects and fills.
        //
        // Measured on the shipped file: 58 of the 500 <item> rows carry a tip2 — 37 tip='food' rows
        // with tip2='eda' and 21 tip='scheme' rows with tip2='co' — and 0 of the 213 <weapon> rows do.
        // No row is missing a tip.

#if ODIN_INSPECTOR
        [BoxGroup("Legacy (raw AS3 attributes)")]
#else
        [Header("Legacy (raw AS3 attributes)")]
#endif
        [Tooltip("Raw AS3 @tip, verbatim (e.g. 'compa', 'compw'). NOT the same as 'type'.")]
        public string legacyTip;

        [Tooltip("Raw AS3 @tip2 ('' when absent). Opens a second loot pool keyed on this value.")]
        public string tip2;

        /// <summary>
        /// Raw AS3 <c>@mess</c> — the key of the one-time tutorial popup shown when this item is first
        /// picked up (<c>Invent.as:1293-1300</c>: <c>gui.impMess(Res.txt("i", l.mess), …)</c>).
        ///
        /// <para><b>Empty means "no popup", and that is the common case.</b> The key is not the item id
        /// — <c>screwdriver</c> happens to use its own id, but the popup's title and body are the
        /// <c>&lt;item id="screwdriver"&gt;</c> row's <c>&lt;n&gt;</c> and <c>&lt;mess&gt;</c> children,
        /// so the key indexes the <i>text</i> table, not the item table. Two items may share a key and
        /// then share one popup: the latch is per key, not per item.</para>
        ///
        /// <para><b>Populated by <c>SimpleDataImporter</c></b> (create and repair branches alike);
        /// empty on an asset imported before the field existed, which is what the repair pass fills on
        /// the next re-import. The runtime falls back to the shipped <c>&lt;item&gt;</c> row while the
        /// field is empty — see <c>PlayerInventory.ItemRowMess</c> — so the popup works without a
        /// re-import, the same arrangement <see cref="skillRowsSource"/> uses.</para>
        /// </summary>
        [Tooltip("Raw AS3 @mess — the one-time tutorial popup key. Empty when the row has none.")]
        public string mess;

#if ODIN_INSPECTOR
        [BoxGroup("Acquisition")]
#else
        [Header("Acquisition")]
#endif
        [Range(0f, 1f)]
        [Tooltip("Drop chance from defeated enemies")]
        public float dropChance = 0.5f;

        [Tooltip("Required story stage to appear")]
        public int requiredStoryStage = 0;

        [Tooltip("Required character level to use")]
        public int requiredLevel = 0;

        [Tooltip("Base purchase price")]
        public int basePrice = 10;

        [Tooltip("Sell price to merchants")]
        public int sellPrice = 5;

        [Tooltip("Weight in inventory")]
        public float weight = 1f;

        /// <summary>
        /// AS3 <c>@kol</c> — how many units one bundle/pickup of this item carries.
        ///
        /// <para>In the oracle this is the quantity a freshly-created <c>Item</c> starts with when the
        /// caller passes the default <c>kol = -1</c> (<c>Item.as:195-205</c>): the size of the bundle
        /// you get, not a limit on what you may hold.</para>
        ///
        /// <para><b>This is NOT a maximum stack size, and nothing enforces it.</b> AS3 stacks are
        /// unbounded — <c>Invent.plus()</c> adds with no ceiling (<c>Invent.as:1343</c>). The port
        /// briefly read this as a cap, which made every item effectively un-stackable because
        /// <c>SimpleDataImporter</c> never parsed <c>@kol</c> and left all 500 rows at the field
        /// default of <c>1</c>. The cap is gone; the value stays informational (nothing consumes it
        /// yet, so it is also still <c>1</c> everywhere).</para>
        /// </summary>
        [Tooltip("AS3 @kol — units per bundle/pickup. NOT a maximum (AS3 stacks are unbounded).")]
        public int stackSize = 1;

#if ODIN_INSPECTOR
        [BoxGroup("Usage")]
#else
        [Header("Usage")]
#endif
        [Tooltip("How the item is used")]
        public UsageType usageType = UsageType.None;

        [Tooltip("Sort order in inventory")]
        public int sortOrder = 0;

#if ODIN_INSPECTOR
        [BoxGroup("Presentation")]
#else
        [Header("Presentation")]
#endif
        [Tooltip("Item icon for UI")]
        public Sprite icon;

        [Tooltip("Sound played on pickup")]
        public AudioClip pickupSound;

        [Tooltip("Fallback color if no icon")]
        public Color fallbackColor = Color.white;

#if ODIN_INSPECTOR
        [BoxGroup("Type Specific Data")]
#else
        [Header("Type Specific Data")]
#endif
        [Tooltip("Medical/healing item data")]
        public MedicalData medicalData;

        [Tooltip("Ammo variant data")]
        public AmmoVariantData ammoVariant;

        [Tooltip("Crafting recipe data")]
        public CraftingData crafting;

        [Tooltip("Book/skill book data")]
        public BookData book;

        [Tooltip("Equipment tool data")]
        public EquipmentData equipment;

        // ── Per-item armour fields ────────────────────────────────────────────
        // These are parsed from the <armor> element itself, not from <upd>, so they hold for the whole
        // item and deliberately do NOT live on EquipmentData (which is per upgrade level). AS3 keeps
        // them the same way: Armor.hp / .tip / .hideMane / .und are read once at construction
        // (Armor.as:105-107, :97-103, :170-172, :117-119) while the ratings are re-read per level.

        /// <summary>
        /// Armour durability ceiling — AS3 <c>@hp</c> on the armour element, read once
        /// (<c>Armor.as:105-107</c>), defaulting to <c>100</c> when absent (<c>Armor.as:74-76</c>).
        /// Note this is the <b>item's</b> <c>hp</c>; a unit's pool uses <c>@armorhp</c>, a different
        /// attribute on a different element.
        /// </summary>
        [Tooltip("Armour durability ceiling (AS3 @hp). 0 means 'absent' — GameArmorInstance then uses 100.")]
        public int armorHP;

        /// <summary>
        /// Equipment slot — AS3 <c>Armor.tip</c>, default <c>1</c>. <c>1</c> is body armour and
        /// <c>3</c> is an amulet, and <c>UnitPlayer.changeArmor()</c> dispatches on it
        /// (<c>:3790</c> vs <c>:3824</c>). Note <c>tip == 1</c> is also what makes AS3's constructor
        /// force <c>resist[D_PINK] = -0.5</c> (<c>Armor.as:180-183</c>) — a hardcoded rule, not data.
        /// </summary>
        [Tooltip("Equipment slot: 1 = body armour, 3 = amulet (AS3 @tip).")]
        public int armorTip;

        /// <summary>
        /// AS3 <c>Armor.hideMane</c>, from the armour element's <c>hide='1'</c>
        /// (<c>Armor.as:170-172</c>). Drives <c>Appear.hideMane</c> on equip
        /// (<c>UnitPlayer.changeArmor():3811</c>) — whether this helmet hides the character's mane.
        /// <b>Populated by the importer; read through <c>IArmourItem.HideMane</c> by the equip path</b>
        /// (<c>PlayerCharacterVisual.ApplyArmour</c>).
        /// </summary>
        [Tooltip("Whether this armour hides the character's mane (AS3 @hide).")]
        public bool armorHideMane;

        /// <summary>
        /// AS3 <c>Armor.und</c> — indestructible armour takes <b>no wear at all</b>
        /// (<c>Armor.damage():315-318</c>). <c>pip</c>, <c>socks</c> and every amulet set it.
        /// </summary>
        [Tooltip("Indestructible armour: takes no wear (AS3 @und).")]
        public bool armorIndestructible;

        /// <summary>
        /// AS3 <c>Armor.norep</c> — the armour <b>cannot be repaired</b> (<c>Armor.as:117-119</c>,
        /// consumed by <c>PipPageWork.as:258</c>).
        ///
        /// <para><b>Load-bearing for exactly one item: <c>tre</c>.</b> Sixteen of the seventeen
        /// <c>norep</c> armours are also <c>und</c>, where the flag is redundant; <c>tre</c> is the
        /// only one that takes wear but may never be repaired. Without this field the port's
        /// <see cref="GameArmorInstance.Repair"/> would happily restore it, which the oracle forbids.</para>
        /// </summary>
        [Tooltip("Cannot be repaired (AS3 @norep). Only 'tre' relies on it.")]
        public bool armorNoRepair;

        /// <summary>AS3 <c>Armor.h2oMult</c> (<c>@h2o</c>, neutral 1) — water-drain multiplier.</summary>
        [Tooltip("Water-drain multiplier (AS3 @h2o). Neutral is 1.")]
        public float armorH2oMult = 1f;

        /// <summary>AS3 <c>Armor.tre</c> (<c>@tre</c>, neutral 0) — lucky-drop bonus folded into <c>dropTre</c>.</summary>
        [Tooltip("Lucky-drop bonus (AS3 @tre). Neutral is 0.")]
        public float armorTre;

        /// <summary>AS3 <c>Armor.ableFly</c> — set when the root <c>@fly</c> attribute is present.</summary>
        [Tooltip("Grants flight permission (AS3 @fly).")]
        public bool armorAbleFly;

        /// <summary>AS3 <c>Armor.clo</c> (<c>@clo</c>) — cloak/visual flag used by the equip path.</summary>
        [Tooltip("Cloak flag (AS3 @clo).")]
        public int armorClo;

        // ── Per-item armour multipliers (AS3 Armor.as:131-143) ────────────────────────────────────
        //
        // These four are read from the <armor> ROOT element, not from an <upd> child — the one place in
        // Armor.as where a stat is per-item rather than per-level. Armor.as assigns them in the
        // constructor (before the getXmlParam(upd[lvl]) call at :187), so unlike armor/marmor/qual they
        // do NOT change on upgrade. They live on the definition rather than in EquipmentData for exactly
        // that reason: putting them in the per-level table would imply 35×3 copies of one value.
        //
        // Measured 2026-10-14 against AllData.as: melee 3, guns 3, magic 3, crit 2 of the 35 <armor>
        // elements. All four were on ArmourDataParser's omission list as "applied by
        // Pers.armorParameters(), which the port has no equivalent of" — true of the combat aggregator,
        // but PipPage.infoStr reads them straight off the Armour instance (:625-640), so the info pane
        // is a real consumer and the values are now carried.

        /// <summary>
        /// Melee damage multiplier — AS3 <c>Armor.meleeMult</c> (<c>Armor.as:131-134</c>), applied by
        /// <c>Pers.armorParameters()</c>. <b>Neutral is 1.</b> The PipBuck prints
        /// <c>+Math.round((meleeMult - 1) * 100)%</c> (<c>PipPage.as:625-628</c>).
        /// </summary>
        [Tooltip("Melee damage multiplier (AS3 @melee). Neutral is 1.")]
        public float armorMeleeMult = 1f;

        /// <summary>Guns damage multiplier — AS3 <c>Armor.gunsMult</c> (<c>Armor.as:135-138</c>). Neutral is 1.</summary>
        [Tooltip("Guns damage multiplier (AS3 @guns). Neutral is 1.")]
        public float armorGunsMult = 1f;

        /// <summary>Spell damage multiplier — AS3 <c>Armor.magicMult</c> (<c>Armor.as:139-142</c>). Neutral is 1.</summary>
        [Tooltip("Spell damage multiplier (AS3 @magic). Neutral is 1.")]
        public float armorMagicMult = 1f;

        /// <summary>
        /// Crit chance bonus — AS3 <c>Armor.crit</c> (<c>Armor.as:143</c>). <b>Neutral is 0</b>, and the
        /// pane's gate is <c>crit != 0</c> (<c>PipPage.as:637-640</c>), so 0 means "no line".
        /// </summary>
        [Tooltip("Crit chance bonus (AS3 @crit). Neutral is 0.")]
        public float armorCrit;

        /// <summary>
        /// The effect this armour's <b>active ability</b> applies — AS3 <c>Armor.abil</c>
        /// (<c>Armor.as:162-164</c>). Empty for 34 of the 35 rows; <c>astealth</c> is
        /// <c>stealth_armor</c>.
        ///
        /// <para><b>Why it is a string and not an enum.</b> AS3 stores the effect id and hands it to
        /// <c>addEffect()</c> verbatim (<c>UnitPlayer.as:3884</c>), so the id <i>is</i> the data. An
        /// enum would be a second table to keep in step with <c>EffectDefinition</c>.</para>
        /// </summary>
        [Tooltip("Active-ability effect id (AS3 @abil). Empty means the armour has no ability.")]
        public string armorAbility = string.Empty;

        /// <summary>
        /// Per-upgrade-level equipment stats for armour — AS3's <c>&lt;upd&gt;</c> children, where
        /// <b>index == level</b>.
        ///
        /// <para><b>Why this exists at all.</b> AS3's armour ratings are not one set of numbers: every
        /// <c>&lt;armor&gt;</c> element carries one <c>&lt;upd&gt;</c> per upgrade level, and
        /// <c>Armor.getXmlParam(this.xml.upd[this.lvl])</c> (<c>Armor.as:186-193</c>) re-reads them on
        /// upgrade. <c>kombu</c> goes <c>armor</c> 4 → 5 → 6 and <c>qual</c> 0.6 → 0.7 → 0.8. Storing
        /// only the first level would silently drop two thirds of the ratings in <c>AllData</c>, and
        /// <c>GameArmorInstance.level</c> already exists with nothing to index.</para>
        ///
        /// <para><b>The invariant:</b> when this is non-empty, <c>armourLevels[0]</c> must equal
        /// <see cref="equipment"/>. <see cref="equipment"/> stays the level-0 snapshot so the many
        /// callers that do not care about upgrades keep working unchanged, and
        /// <c>ArmourDataParserTests</c> asserts the two agree on everything the importer produces —
        /// which is what keeps a duplicated value from drifting.</para>
        ///
        /// <para>Empty for non-armour items, and for any armour definition authored by hand without
        /// the importer; <see cref="EquipmentAtLevel"/> falls back to <see cref="equipment"/>.</para>
        /// </summary>
        [Tooltip("Per-upgrade-level stats for armour (index == level). armourLevels[0] mirrors 'equipment'.")]
        public EquipmentData[] armourLevels;

        /// <summary>
        /// The equipment stats at an upgrade level. AS3 <c>Armor.getXmlParam(xml.upd[lvl])</c>.
        ///
        /// <para>Falls back to <see cref="equipment"/> when there is no level table, and clamps to the
        /// last level rather than throwing — AS3 indexes <c>upd[lvl]</c> directly, so an out-of-range
        /// level there is <c>undefined</c> and every field reads as <c>0</c>, which would silently
        /// produce an armour with no ratings at all.</para>
        /// </summary>
        public EquipmentData EquipmentAtLevel(int level)
        {
            if (armourLevels == null || armourLevels.Length == 0)
                return equipment;

            if (level <= 0) return armourLevels[0];
            return level < armourLevels.Length ? armourLevels[level] : armourLevels[armourLevels.Length - 1];
        }

        /// <summary>
        /// Whether this definition is armour — i.e. it carries a per-level table.
        ///
        /// <para><b>Use this rather than <c>type == ItemType.Equipment</c>.</b> Armour is imported with
        /// <c>type = ItemType.Equipment</c>, but so is any other equipment, so that test would let a
        /// caller build an "armour" from a definition with no ratings and no level table — an item that
        /// silently absorbs nothing. <c>armourLevels</c> is written only by <c>ArmourDataParser</c>, so
        /// it is the honest discriminator.</para>
        /// </summary>
        public bool IsArmour => armourLevels != null && armourLevels.Length > 0;

        [Tooltip("Component category")]
        public ComponentData component;

        [Tooltip("Potion/chem data")]
        public PotionData potion;

        /// <summary>
        /// Spell data — AS3's <c>&lt;item tip='spell' …&gt;</c> attributes, every one of them read by
        /// <c>Spell.as:83-131</c>. Populated by <c>SimpleDataImporter</c> for the nine <c>sp_*</c> rows.
        ///
        /// <para><b>Read <see cref="SpellData.IsPopulated"/>, not <c>type == ItemType.Spell</c>.</b>
        /// The type is stamped from <c>tip</c> by two separate passes (the importer and
        /// <c>FixDataImport</c>), while this block is written only by an import that actually read the
        /// attributes — so an asset can legitimately carry the type with an empty block, and a caller
        /// that trusted the type alone would cast a spell with zero cost and zero effect. Same
        /// discriminator discipline as <see cref="IsArmour"/>.</para>
        /// </summary>
        [Tooltip("Spell data (tip='spell' items only). Check IsPopulated before reading.")]
        public SpellData spellData;

#if ODIN_INSPECTOR
        [BoxGroup("Skills")]
#else
        [Header("Skills")]
#endif
        [Tooltip("Skills granted or modified by this item")]
        public SkillModifier[] skillModifiers;

        /// <summary>
        /// The row's verbatim <c>&lt;sk …/&gt;</c> run — the stats a holder gains by CARRYING the item,
        /// applied by <c>Pers.setInvParameters</c> (<c>Pers.as:2290-2307</c>) through
        /// <c>Pers.setSkillParam(xml, 1)</c> on every full stat recalculation.
        ///
        /// <para><b>Why a raw string and not a parsed struct.</b> Exactly 32 of the 500 shipped rows
        /// carry <c>&lt;sk&gt;</c> children — <c>screwdriver</c>'s
        /// <c>&lt;sk id='possLockPick' v1='1'/&gt;</c> is the one the lockpicking gate lives and dies
        /// by — and the parsed form (<c>PersSkillRow</c>) lives in <c>PFE.Sim</c> next to its reader
        /// (<c>ItemXmlRows.ParseSkillRows</c>), while this definition lives in <c>PFE.Data</c>,
        /// an assembly <c>PFE.Sim</c> does not reference. Storing the source payload raw is the
        /// established pattern here (<c>legacyTip</c>, <c>workStation</c>); the consuming side
        /// (<c>PlayerInventory</c>'s <c>IItemSkillSource</c>) materialises and caches the parse.</para>
        ///
        /// <para><b>Populated by <c>SimpleDataImporter</c></b> (create and repair branches alike);
        /// empty on an asset imported before the field existed, which is exactly what the repair
        /// pass fills on the next re-import. Nothing in the runtime writes it.</para>
        /// </summary>
        [Tooltip("Verbatim AS3 <sk/> run — stats granted while this item is held. Parsed by ItemXmlRows.ParseSkillRows.")]
        public string skillRowsSource;

#if ODIN_INSPECTOR
        [BoxGroup("Effects")]
#else
        [Header("Effects")]
#endif
        [Tooltip("Status effects applied when used")]
        public EffectReference[] effects;

#if ODIN_INSPECTOR
        [BoxGroup("Crafting Components")]
#else
        [Header("Crafting Components")]
#endif
        [Tooltip("Components required to craft this item")]
        public ComponentRequirement[] components;

        [Header("Display")]
        [TextArea(3, 10)]
        public string displayName = "Item Name";

        [TextArea(2, 5)]
        public string description = "Item description.";
    }
}
