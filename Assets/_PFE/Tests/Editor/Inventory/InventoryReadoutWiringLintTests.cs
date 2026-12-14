using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.Systems.Inventory
{
    /// <summary>
    /// Pins the three inventory defects a play-test reported on 2026-12-11 — grenades on the wrong
    /// page, a TYPE column that printed <c>a</c>/<c>e</c> instead of a word, and a gun that refilled
    /// itself every time it was picked up again.
    ///
    /// <para><b>Why the file is split in two fixtures.</b> The category column is a pure function of a
    /// document, so it is pinned <i>behaviourally</i> against the shipped <c>text_en.xml</c> — a real
    /// execution, which is the strongest form of guard available here. The other two defects live
    /// inside MonoBehaviours (<c>PlayerWeaponLoadout</c>, <c>WorldItemPickup</c>) and inside a
    /// presenter that needs a <c>GameInventory</c>; outside the editor those throw
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before the first
    /// assertion, so they are pinned by <b>lints</b> over the shipping source. The arithmetic and the
    /// rules those wirings feed are already behavioural —
    /// <see cref="InventoryPageRulesTests"/> for the page partition and the page/tip rule — so what is
    /// left to guard is <i>whether the code ever calls them</i>, which is exactly what was wrong.</para>
    ///
    /// <para><b>Every assertion carries a positive control</b> taken from the same extracted region, so
    /// a lint cannot pass because the extractor returned nothing or because a rename silently moved the
    /// method out of coverage.</para>
    /// </summary>
    [TestFixture]
    public class InventoryCategoryLabelTests
    {
        // ── The rule, against a small inline document ─────────────────────────
        //
        // Deliberately not the shipped file: these are assertions about `substring(2)` and the
        // `stuff` fallback, and a rule test that runs against 424 entries cannot say which entry it
        // depended on.

        private const string InlineXml = @"<all>
  <pip id=""a""><n>A ammunition</n></pip>
  <pip id=""e""><n>E explosive</n></pip>
  <pip id=""stuff""><n>J Stuff</n></pip>
  <pip id=""short""><n>X</n></pip>
</all>";

        private static PipTextTable Inline() => PipTextTable.Parse(InlineXml);

        /// <summary>
        /// <c>PipPageInv.as:485-492</c> — <c>obj.cat.substring(2)</c>. The document's category rows
        /// carry a one-letter-plus-space prefix (<c>"A ammunition"</c>), and the Oracle strips it at the
        /// write site. Writing the raw <c>@tip</c> instead is what made the column read <c>a</c>.
        /// </summary>
        [Test]
        public void TheCategoryPrefix_IsStripped()
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel("a", Inline()), Is.EqualTo("ammunition"));
            Assert.That(PipBuckReadoutFormat.CategoryLabel("e", Inline()), Is.EqualTo("explosive"));
        }

        [Test]
        public void Control_TheRawTokenIsNotWhatIsPrinted()
        {
            // The absent control for the pair above: a function that echoed its argument would satisfy
            // "the label is a string" and print the token, which is the reported defect.
            Assert.That(PipBuckReadoutFormat.CategoryLabel("a", Inline()), Is.Not.EqualTo("a"));
            Assert.That(PipBuckReadoutFormat.CategoryLabel("e", Inline()), Is.Not.EqualTo("e"));
        }

        /// <summary>
        /// A tip the document has no row for falls back to <c>Res.pipText("stuff")</c> — <b>not</b> to
        /// the raw tip. 342 of the 500 shipped item rows carry a tip outside the pip table, so this is
        /// the common case rather than an edge.
        /// </summary>
        [Test]
        public void AnUnknownTip_FallsBackToTheStuffCategory()
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel("food", Inline()), Is.EqualTo("Stuff"));
        }

        [TestCase(null)]
        [TestCase("")]
        public void AMissingTip_AlsoFallsBackToTheStuffCategory(string tip)
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel(tip, Inline()), Is.EqualTo("Stuff"));
        }

        /// <summary>
        /// A category string too short to carry a prefix is returned whole rather than emptied. The
        /// guard is <c>Length &gt; 2</c>, so a two-character row would otherwise be sliced to nothing
        /// and read as a layout fault.
        /// </summary>
        [Test]
        public void ATooShortCategory_IsNotSlicedToNothing()
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel("short", Inline()), Is.EqualTo("X"));
        }

        /// <summary>
        /// With no document at all the raw tip is printed. That is deliberate: a build with the
        /// localisation stripped has nothing to resolve, and the token reads as "this row has no
        /// category" where a blank cell reads as a broken layout. Pinned so the fallback is a decision
        /// and not an accident of the null path.
        /// </summary>
        [Test]
        public void WithNoDocument_TheRawTipIsPrintedRatherThanBlank()
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel("a", null), Is.EqualTo("a"));
            Assert.That(PipBuckReadoutFormat.CategoryLabel("", null), Is.EqualTo(string.Empty));
            Assert.That(PipBuckReadoutFormat.CategoryLabel(null, null), Is.EqualTo(string.Empty));
        }

        // ── The data the player actually reads ────────────────────────────────

        private static PipTextTable _shipped;

        /// <summary>
        /// The shipped document, loaded on first use.
        ///
        /// <para><b>Lazy, not <c>[OneTimeSetUp]</c>.</b> The offline wall
        /// (<c>.workbuddy-ai/tools/agentverify/wall/Runner.cs</c>) dispatches <c>SetUpAttribute</c> and
        /// <c>TearDownAttribute</c> and nothing else — it has no <c>OneTimeSetUpAttribute</c> branch at
        /// all. A fixture that arranges there gets a null field and every test in it fails with a
        /// <c>NullReferenceException</c> that names the wrong thing, while the same fixture is green in
        /// the editor.</para>
        /// </summary>
        private static PipTextTable Shipped
        {
            get
            {
                if (_shipped != null) return _shipped;

                string path = Path.Combine(
                    SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Localisation", "text_en.xml");

                Assert.That(File.Exists(path), Is.True,
                    "The localisation document is missing: " + path + ". Without it the inventory's TYPE " +
                    "column falls back to the raw @tip and reads `a`/`e` — the reported defect.");

                _shipped = PipTextTable.Parse(File.ReadAllText(path));

                Assert.That(_shipped.IsEmpty, Is.False, "The document parsed to zero entries: " + path);

                return _shipped;
            }
        }

        /// <summary>
        /// The four strings the inventory reads, pinned against the shipped document so a data drop
        /// cannot quietly change what the column says. <c>text_en.xml:5222-5272</c>.
        /// </summary>
        [Test]
        public void Shipped_GivesTheInventoryItsCategoryWords()
        {
            Assert.That(PipBuckReadoutFormat.CategoryLabel("a", Shipped), Is.EqualTo("ammunition"),
                "the Ammo page's 49 `tip='a'` rows (`<pip id=\"a\">` = \"A ammunition\")");

            Assert.That(PipBuckReadoutFormat.CategoryLabel("e", Shipped), Is.EqualTo("explosive"),
                "the Ammo page's 22 `tip='e'` rows — grenades, mines and bombs (`<pip id=\"e\">` = " +
                "\"E explosive\")");

            Assert.That(PipBuckReadoutFormat.CategoryLabel("equip", Shipped), Is.EqualTo("Equipment"),
                "`equip` has its own row (`<pip id=\"equip\">` = \"E Equipment\"), so it does NOT take " +
                "the stuff fallback — it is also the tip ItemType collapses `e` into, which is why the " +
                "page rule cannot key on the type");

            Assert.That(PipBuckReadoutFormat.CategoryLabel("food", Shipped), Is.EqualTo("Stuff"),
                "64 shipped rows carry `tip='food'`, which the pip table has no row for — the stuff " +
                "fallback is the common case, not an edge");
        }

        [Test]
        public void Shipped_EveryAmmoPageRowGetsAWordNotAToken()
        {
            // The end-to-end shape of the report: both tips the Ammo page holds must print a word. A
            // rule that handled only `a` would leave every grenade row reading `e`.
            foreach (string tip in new[] { "a", "e" })
            {
                string label = PipBuckReadoutFormat.CategoryLabel(tip, Shipped);

                Assert.That(label, Is.Not.EqualTo(tip), $"tip '{tip}' is still printed as a token");
                Assert.That(label.Length, Is.GreaterThan(1), $"tip '{tip}' printed '{label}'");

                // The diagnostic one: the prefix is a capital letter and a space ("A ammunition"), so a
                // successful strip leaves the remaining word starting lowercase. If the cut is dropped,
                // the first character is that capital — exactly the defect's signature.
                Assert.That(char.IsLower(label[0]), Is.True,
                    $"tip '{tip}' printed '{label}' — the first character is still the category's " +
                    "prefix letter, so `substring(2)` did not run");
            }
        }
    }

    /// <summary>
    /// Pins the <b>wiring</b> of the two defects that live inside MonoBehaviours: the grenade whose
    /// weapon row was never granted, and the magazine that was refilled by <c>Equip</c> instead of
    /// being read out of the bag.
    /// </summary>
    [TestFixture]
    public class InventoryReadoutWiringLintTests
    {
        private const string LoadoutPath = "Systems/Weapons/PlayerWeaponLoadout.cs";
        private const string PickupPath = "Systems/Inventory/WorldItemPickup.cs";
        private const string PipSourcePath = "UI/PipBuck/PipInventorySource.cs";

        // ── 1. The gun that reloaded itself (AS3 Weapon.as:88,575-578) ─────────

        /// <summary>
        /// <c>Equip</c> must seed the live magazine from the bag's copy.
        ///
        /// <para><b>The defect.</b> AS3 has <b>one</b> <c>Weapon</c> object per id —
        /// <c>invent.weapons[id]</c> <i>is</i> <c>currentWeapon</c>, so the rounds in it are the same
        /// <c>hold</c> whether the gun is in hand or in the bag. The port splits the two:
        /// <c>WeaponRuntimeState.CurrentAmmo</c> is the live magazine and
        /// <c>GameWeaponInstance.CurrentAmmo</c> is the bag's copy, and the runtime state's
        /// constructor starts every weapon <b>full</b> (<c>CurrentAmmo = def.magazineSize</c>).
        /// <c>Equip</c> never read the bag, so every re-equip built a fresh state and refilled the
        /// magazine for free — "picking the gun up again fully reloads it".</para>
        ///
        /// <para><b>The oracle's own rule is that a new gun is empty.</b> <c>public var hold:int = 0</c>
        /// (<c>Weapon.as:88</c>) and <c>getXmlParam</c> pre-fills <i>only</i> a self-recharging weapon —
        /// <c>if(this.recharg) this.hold = this.holder</c> (<c>Weapon.as:575-578</c>). That is why
        /// <c>addWeapon</c> leaves a fresh gun at zero and the player has to reload it, and why the
        /// seed below is gated on the weapon not recharging.</para>
        /// </summary>
        [Test]
        public void Equip_SeedsTheMagazineFromTheBagsCopy()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "public void Equip(WeaponDefinition def)");

            Assert.That(body, Does.Contain("_current = _factory.Create"),
                "positive control: this has to be Equip's real body");

            Assert.That(body, Does.Contain("_current.State.CurrentAmmo = held.CurrentAmmo"),
                "without this the state's constructor fills the magazine and every equip is a free " +
                "reload — the reported 'repicking the gun fully reloads it'");

            Assert.That(body, Does.Contain("held = inventoryOwner.Inventory.GetWeapon(def.weaponId)"),
                "the bag's row is where the rounds come from; a seed that never looks it up has " +
                "nothing to seed with");
        }

        /// <summary>
        /// …and the seed must be gated on the weapon not recharging.
        ///
        /// <para><b>Why the gate is load-bearing.</b> <c>Weapon.as:575-578</c> is the <i>only</i> place
        /// the oracle pre-fills <c>hold</c>, and it does so exactly when <c>recharg</c> is set — the
        /// weapon regenerates its own rounds and the author intends it to start full. An ungated seed
        /// would hand a recharging weapon the bag's <c>0</c> and leave it unable to fire until the
        /// first trickle tick, which is the opposite defect in the same line.</para>
        /// </summary>
        [Test]
        public void Equip_SeedsOnlyANonRechargingWeapon()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "public void Equip(WeaponDefinition def)");

            int seed = body.IndexOf("_current.State.CurrentAmmo = held.CurrentAmmo", System.StringComparison.Ordinal);
            Assert.That(seed, Is.GreaterThanOrEqualTo(0),
                "positive control: the seed has to still be there — this lint is about its guard");

            // The guard is the `if (` that immediately precedes the seed. Reformatting the condition is
            // fine; dropping the recharge term from it is not.
            int guard = body.LastIndexOf("if (", seed, System.StringComparison.Ordinal);
            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "the seed must sit inside a conditional, or a fresh gun is seeded from an empty bag");

            string condition = body.Substring(guard, seed - guard);
            Assert.That(condition, Does.Contain("rechargeFrames <= 0"),
                "Weapon.as:575-578 pre-fills ONLY a self-recharging weapon; seeding one from the bag " +
                "gives it the bag's zero and it cannot fire until its first trickle tick");
        }

        /// <summary>
        /// <c>PushState</c> must write the live magazine back into the bag.
        ///
        /// <para><b>The mirror half of the seed.</b> In AS3 there is nothing to mirror — the held
        /// weapon <i>is</i> <c>invent.weapons[id]</c>, so every shot, reload and recharge moves the one
        /// <c>hold</c> that the PipBuck prints and the save writes. The port's split makes this write
        /// the only thing keeping <c>GameWeaponInstance.CurrentAmmo</c> from being a number that is
        /// always 0, which is what the Weapons page's ROUNDS column showed for a loaded gun.</para>
        ///
        /// <para><b>Why <c>PushState</c> and not the fire path.</b> It is the funnel every ammo change
        /// already runs through: <c>SetReloadState</c> is called after each shot and at the end of a
        /// reload, and <c>StateChanged</c> drives this method. One write here covers fire, reload and
        /// the recharging weapons' per-frame trickle; a write on the fire path would miss two of the
        /// three.</para>
        /// </summary>
        [Test]
        public void PushState_WritesTheMagazineBackIntoTheBag()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "private void PushState()");

            Assert.That(body, Does.Contain("_currentAmmo.Value"),
                "positive control: this has to be PushState's real body");

            Assert.That(body, Does.Contain("held.CurrentAmmo = state.CurrentAmmo"),
                "the direction matters: this is the bag being updated FROM the live magazine. Without " +
                "it the PipBuck's ROUNDS column reads 0 for a loaded gun and a save writes 0");

            Assert.That(body, Does.Contain("ownerInventory.Inventory.GetWeapon(weaponId)"),
                "and it has to write into the row the bag actually holds, not a copy");
        }

        /// <summary>
        /// The premise both halves rest on: a fresh runtime state starts <b>full</b>, so a missing seed
        /// really does mean a free reload rather than a harmless no-op.
        ///
        /// <para>If the constructor ever stops filling the magazine, the seed in <c>Equip</c> becomes
        /// redundant — harmless, but the comment explaining it would be a lie, and the write-back in
        /// <c>PushState</c> would start seeding from 0. The two are updated together or not at all.</para>
        /// </summary>
        [Test]
        public void TheRuntimeState_StartsEveryWeaponFull()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Sim/Weapons/WeaponRuntimeState.cs"), "public WeaponRuntimeState(");

            Assert.That(body, Does.Contain("CurrentAmmo"),
                "positive control: this has to be the constructor that touches the magazine");

            Assert.That(body, Does.Contain("magazineSize"),
                "the constructor fills from magazineSize — that is what made every equip a free reload");
        }

        // ── 2. The grenade with no weapon row (Invent.as:1140-1150) ────────────

        /// <summary>
        /// Taking an explosive must grant its weapon row too.
        ///
        /// <para><b>The oracle.</b> <c>Invent.take</c>, the <c>L_EXPL</c> branch
        /// (<c>Invent.as:1140-1150</c>):
        /// <c>else if(l.tip == Item.L_EXPL) { this.plus(l,tr); if(!this.weapons[l.id]) this.addWeapon(l.id); }</c>.
        /// The item row is the <b>stack</b> (what the throw spends) and the weapon row is the <b>thing
        /// you hold</b>; in the Oracle they are two tables joined by the same id, and taking a grenade
        /// grants both.</para>
        ///
        /// <para><b>The defect.</b> The port only did the <c>plus</c> half, so a grenade picked up off
        /// the floor landed in the bag as a stack and never appeared on the Weapons page — the grenade
        /// slot could not arm from it, and <c>WThrow.getAmmo()</c> then found a stock with no weapon to
        /// spend it from.</para>
        /// </summary>
        [Test]
        public void Interact_GrantsTheWeaponRowForAnExplosive()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PickupPath), "public void Interact(GameObject user)");

            Assert.That(body, Does.Contain("InventoryCommand.AddItem"),
                "positive control: this has to be the take path's real body");

            Assert.That(body, Does.Contain("InventoryCategoryRules.ExplosiveTip"),
                "the branch is keyed on the raw AS3 `e` tip — ItemType.Equipment also holds `equip`, " +
                "so a type test would arm a rifle as if it were a grenade");

            Assert.That(body, Does.Contain("InventoryCommand.AddWeapon(ItemId)"),
                "Invent.as:1147 — the L_EXPL branch grants the weapon row as well as the stack. " +
                "Without it a grenade on the floor is a stack nothing can throw");

            Assert.That(body, Does.Contain("GetWeapon(ItemId) == null"),
                "and only when the bag does not already hold it (the Oracle's `if(!weapons[l.id])`): " +
                "a second grenade must not re-create the weapon and reset its condition");
        }

        /// <summary>
        /// The premise every rule above rests on: the importer keeps the raw <c>@tip</c> <b>verbatim and
        /// unconditionally</b>.
        ///
        /// <para><b>Why it has to be unconditional.</b> <c>FixDataImport.GetItemTypeFromSource</c> maps
        /// both <c>tip='e'</c> (22 explosive rows) and <c>tip='equip'</c> to <c>ItemType.Equipment</c>,
        /// so no function of the type can separate a grenade from a rifle. The raw tip is the only thing
        /// that still knows the difference — but only if the importer writes it for every row. A
        /// <c>legacyTip</c> assigned inside the type switch would be as narrow as the enum mapping, and
        /// the whole page/column fix would silently degrade to the collapsed answer for any tip the
        /// switch does not name. That is why <c>ApplyLegacyTips</c> is a separate method from
        /// <c>ApplyTipDefaults</c>, and why this lint asserts the absence of a branch as well as the
        /// presence of the assignment.</para>
        /// </summary>
        [Test]
        public void TheImporter_KeepsTheRawTipVerbatimForEveryRow()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Editor/Importers/SimpleDataImporter.cs"),
                "private static void ApplyLegacyTips(ItemDefinition item, ItemXmlRow row)");

            Assert.That(body, Does.Contain("item.baseItemId = legacy.Base"),
                "positive control: this has to be ApplyLegacyTips' real body");

            Assert.That(body, Does.Contain("item.legacyTip = row.Tip"),
                "the raw @tip is the only surviving record of `e` vs `equip`; without it the page " +
                "rule and the category column both fall back to the collapsed ItemType");

            Assert.That(body, Does.Not.Contain("if ("),
                "the assignment must not be conditional: a `legacyTip` written only for tips the enum " +
                "switch names is exactly the loss the field exists to prevent");

            Assert.That(body, Does.Not.Contain("switch"),
                "same reason — ApplyLegacyTips records what the row said, for every row");
        }

        // ── 3. The wiring the two page/column fixes depend on ──────────────────

        /// <summary>
        /// <c>PipInventorySource</c> must pass the raw tip to the page rule.
        ///
        /// <para><b>The defect.</b> <c>PipPageInv.as:244-253</c> puts <c>tip == "a" || tip == "e"</c> on
        /// page 5 (Ammo). The port's <c>ItemType</c> collapses <c>e</c> into Equipment with <c>equip</c>,
        /// so the type-only overload sent all 22 grenade, mine and bomb rows to Misc — the reported
        /// "grenades are not in the right place". <see cref="InventoryPageRulesTests"/> proves the
        /// two-argument overload answers correctly; this is the half that proves it is <i>called</i>.</para>
        /// </summary>
        [Test]
        public void TheInventorySource_AsksThePageRuleForTheRawTip()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipSourcePath), "private void AddItems(GameInventory inventory, bool hardInventory)");

            Assert.That(body, Does.Contain("PipItemNames.Item"),
                "positive control: this has to be the item-list builder's real body");

            Assert.That(body, Does.Contain("InventoryPageRules.PageOf(definition.type, definition.legacyTip)"),
                "the tip-aware overload is what keeps a grenade on the Ammo page");

            Assert.That(body, Does.Not.Contain("InventoryPageRules.PageOf(definition.type)"),
                "the type-only overload answers Misc for every explosive — this is the exact call that " +
                "was reported as 'grenades are not in the right place'");
        }

        /// <summary>
        /// …and the TYPE column must resolve through the localisation, not echo the raw tip.
        /// </summary>
        [Test]
        public void TheInventorySource_LocalisesTheCategoryColumn()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipSourcePath), "private void AddItems(GameInventory inventory, bool hardInventory)");

            Assert.That(body, Does.Contain("PipItemNames.Item"),
                "positive control: this has to be the item-list builder's real body");

            Assert.That(body, Does.Contain("ExtraTip = PipBuckReadoutFormat.CategoryLabel("),
                "PipPageInv.as:485-492 writes `cat.substring(2)` — the localised word, not the token");

            Assert.That(body, Does.Not.Contain("ExtraTip = definition.legacyTip"),
                "the raw @tip is what printed `a`/`e` in a column meant to read `ammunition`");
        }

        /// <summary>
        /// The weapons page's <c>ammo</c> column must be the whole stock, not the magazine.
        ///
        /// <para><b>The defect.</b> <c>PipPageInv.as:148</c> writes
        /// <c>inv.ammos[ammoBase] + hold</c> — the bag's total for the round family plus the rounds in
        /// the gun. The reader wrote <c>weapon.CurrentAmmo</c> alone, so the row read "24" for a gun
        /// with a full magazine and 300 spare rounds in the bag. <see cref="PipInventoryList.AmmoColumn"/>
        /// proves the arithmetic; this is the half that proves the reader calls it, because the reader
        /// itself cannot run offline (it needs a live <c>GameInventory</c> and its
        /// <c>ScriptableObject</c> rows).</para>
        /// </summary>
        [Test]
        public void TheInventorySource_AddsTheBagToTheMagazineInTheAmmoColumn()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipSourcePath), "private void AddWeapons(GameInventory inventory)");

            Assert.That(body, Does.Contain("PipItemNames.Weapon"),
                "positive control: this has to be the weapon-list builder's real body");

            Assert.That(body, Does.Contain("Extra = AmmoColumnText("),
                "the column must go through the Oracle's bag + magazine rule");

            Assert.That(body, Does.Not.Contain("Extra = weapon.CurrentAmmo.ToString()"),
                "that is the reported defect verbatim: the magazine printed as if it were the stock");
        }

        /// <summary>
        /// …and a weapon with no ammo id must leave the column <b>blank</b>, not print <c>0</c>.
        ///
        /// <para><c>PipPageInv.as:144</c> gates the whole block on <c>_loc2_.ammo != ""</c> and
        /// <c>:410-413</c> writes both columns as <c>""</c> otherwise — so a knife's row has an empty
        /// rounds cell. A <c>0</c> there is a different string from the Oracle's and reads as "this
        /// weapon is out of ammunition" rather than "this weapon takes none".</para>
        /// </summary>
        [Test]
        public void TheInventorySource_BlanksTheAmmoColumnForAWeaponThatTakesNoAmmo()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipSourcePath),
                "private static string AmmoColumnText(GameInventory inventory, string ammoBase, int roundsInWeapon)");

            Assert.That(body, Does.Contain("PipInventoryList"),
                "positive control: this has to be the ammo column's real body");

            Assert.That(body, Does.Contain("if (string.IsNullOrEmpty(ammoBase)) return string.Empty;"),
                "without this guard a melee weapon prints `0` where the Oracle leaves the cell empty");
        }
    }
}
