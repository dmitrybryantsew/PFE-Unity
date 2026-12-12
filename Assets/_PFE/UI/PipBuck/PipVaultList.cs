using System;
using System.Collections.Generic;
using PFE.Systems.Inventory;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// One thing the vault page may list, in plain data — the vault-page counterpart of
    /// <see cref="PipInventoryEntry"/>.
    ///
    /// <para><b>Why a flat struct and not references to the live instances.</b> The branches worth
    /// pinning — which sub-page lists what, the empty-row gate, the sort, the dump predicates — run
    /// offline against hand-made entries, exactly as <see cref="PipInventoryList"/> does for page 2.
    /// The live reader (<c>PlayerPipVaultSource</c>) is the only thing that knows about
    /// <see cref="GameInventory"/> and <see cref="VaultStorage"/>.</para>
    ///
    /// <para><b>The Oracle's row has two counts.</b> <see cref="Carried"/> is AS3's <c>kol</c> and
    /// <see cref="Stored"/> is AS3's <c>vault</c> — one item row, split across two places
    /// (<c>Invent.as:81</c>). A row with <c>kol == 0</c> still lists when the vault holds some, which
    /// is why the pair travels together.</para>
    /// </summary>
    public struct PipVaultEntry
    {
        /// <summary>The Oracle's item/weapon/armour id — <c>obj.id</c>.</summary>
        public string Id;

        /// <summary>Display name — the Oracle's <c>nazv</c>.</summary>
        public string Name;

        /// <summary>Which of the three row shapes this is — reusing the inventory page's kind enum.</summary>
        public PipInventoryKind Kind;

        /// <summary>
        /// Which vault sub-page lists this entry: <b>1</b> equipment, <b>2</b> ammunition,
        /// <b>3</b> stuff — the Oracle's <c>page2 == invCat</c> match (<c>PipPageVault.as:68</c>).
        /// </summary>
        public int SubPage;

        /// <summary>The primary sort key — the raw <c>@tip</c> for items, <c>"w" + skill</c> for
        /// weapons, <c>"armor" + tip</c> for armour. See <see cref="PipInventoryList"/> for the
        /// five-slot scheme this shares.</summary>
        public string CategoryKey;

        /// <summary>Second sort key — items <c>@sort</c>, weapons the usability rank, armour <c>sort</c>.</summary>
        public int Sort1;

        /// <summary>Third sort key — weapons <c>skill</c>; unused by items and armour.</summary>
        public int Sort2;

        /// <summary>Fourth sort key — weapons <c>lvl</c>; unused by items and armour.</summary>
        public int Sort3;

        /// <summary>AS3 <c>kol</c> — how many the bag holds. 1/0 for a weapon or armour instance.</summary>
        public int Carried;

        /// <summary>AS3 <c>vault</c> — how many the box holds.</summary>
        public int Stored;

        /// <summary>Per-unit mass — the Oracle's <c>item.mass</c>. The reader zeroes it unless hard
        /// mode is on (<c>PipPageVault.as:158</c>), so a 0 here means "column blank", not "weightless".</summary>
        public float Mass;

        /// <summary>A weapon's or armour's condition percentage — the Oracle's <c>hp</c> column.</summary>
        public float Value;

        /// <summary>Whether <see cref="Value"/> is a condition percentage (weapon/armour) rather than a count.</summary>
        public bool ValueIsPercent;

        /// <summary>The Oracle's <c>avail</c> — a weapon that cannot currently be used.</summary>
        public bool Available;

        /// <summary>A stored weapon (<c>respect == 1</c>) — listed only while showHidden is on.</summary>
        public bool Hidden;

        /// <summary>Whether this is the equipped weapon or armour — the <c>ramka</c> frame.</summary>
        public bool Equipped;

        /// <summary>The raw AS3 <c>@tip</c> — feeds the dump predicates verbatim.</summary>
        public string RawTip;

        /// <summary>The raw AS3 <c>@base</c> — an ammo row's base id, for the <c>checkAmmo</c> match.</summary>
        public string BaseId;

        /// <summary>Whether the row carries <c>@base</c> at all — AS3 tests <c>@base.length()</c>, presence.</summary>
        public bool HasBase;

        /// <summary>The row's <c>@keep &gt; 0</c> flag — never true in the port (not imported; named gap).</summary>
        public bool Keep;
    }

    /// <summary>
    /// One rendered row of the vault page — the port of what <c>PipPageVault.setStatItem</c> writes
    /// into a <c>visPipVaultItem</c> clip (<c>PipPageVault.as:134-163</c>).
    ///
    /// <para><b>The five fields are the Oracle's five visible columns</b> — <c>nazv</c>, <c>kol</c>,
    /// <c>mass</c>, <c>mass2</c> and the stepper's value — kept under those names so a reader can
    /// diff this against <c>setStatItem</c> without a translation table. The NumericStepper itself
    /// (max = <c>kol + vault</c>, value = <c>vault</c>, <c>:161-162</c>) is a named gap: the port
    /// moves whole stacks by click, so the stored count renders as text instead.</para>
    /// </summary>
    public readonly struct PipVaultRow
    {
        public PipVaultRow(PipVaultEntry entry, string name, string carried, string mass,
            string mass2, string stored)
        {
            Id = entry.Id;
            Kind = entry.Kind;
            Equipped = entry.Equipped;
            Available = entry.Available;
            Dimmed = entry.Carried <= 0;
            Category = entry.CategoryKey ?? string.Empty;
            Name = name;
            Carried = carried;
            Mass = mass;
            Mass2 = mass2;
            Stored = stored;
        }

        /// <summary>The id a click sends back — the Oracle reads it off <c>item.id.text</c>.</summary>
        public string Id { get; }

        public PipInventoryKind Kind { get; }

        /// <summary>Whether this row draws the selection frame (the Oracle's <c>ramka</c>).</summary>
        public bool Equipped { get; }

        /// <summary>
        /// The Oracle's <c>alpha = 0.5</c> for a row whose bag count is zero
        /// (<c>PipPageVault.as:153-156</c>) — the player still sees the stash, dimmed.
        /// </summary>
        public bool Dimmed { get; }

        /// <summary>Whether the row is usable — a hidden weapon's name dims (same rule as page 2).</summary>
        public bool Available { get; }

        /// <summary>The row's <c>trol</c> label, driving the per-row icon.</summary>
        public string Category { get; }

        public string Name { get; }
        public string Carried { get; }
        public string Mass { get; }
        public string Mass2 { get; }
        public string Stored { get; }

        /// <summary>One line, for the log and for a fixture's readable assertion.</summary>
        public string Format()
        {
            return Name + " | " + Carried + " | " + Mass + " | " + Mass2 + " | " + Stored;
        }
    }

    /// <summary>
    /// The vault page's list model — the port of the filtering, sorting and column rules in
    /// <c>PipPageVault.setSubPages</c> / <c>setStatItem</c>, plus <c>sbrosHlam</c>'s row selection.
    ///
    /// <para><b>Unity-free on purpose</b>, like <see cref="PipInventoryList"/>: everything here is a
    /// function of its arguments, so it runs against the shipped assembly from a plain shell. The
    /// Oracle's branches are exactly the sort a compile cannot check — the empty-row gate
    /// (<c>:61</c>), the category match (<c>:68</c>), the tip exclusions (<c>:66</c>), the sort
    /// (<c>:111</c>) and the dump's keep/ammo tests (<c>:281-291</c>) — and each one names the line
    /// it stands on.</para>
    ///
    /// <para><b>Sub-pages are the Oracle's <c>page2</c>, 1..3</b> — <c>invCat</c> values, not the
    /// inventory page's five: the vault's constructor hides sub-tabs 4 and 5 (<c>PipPageVault.as:24</c>).
    /// Weapons and armour are a port extension the Oracle's vault page does not list (its
    /// <c>inv.items</c> walk never sees them); they take the Equipment sub-page, which is also where
    /// <c>invCat == 1</c> usable items land.</para>
    /// </summary>
    public static class PipVaultList
    {
        /// <summary>Equipment — <c>invCat 1</c>: weapons, armour, usable items.</summary>
        public const int EquipmentSubPage = 1;

        /// <summary>Ammunition — <c>invCat 2</c>: ammo and explosives (<c>tip</c> <c>a</c>/<c>e</c>).</summary>
        public const int AmmunitionSubPage = 2;

        /// <summary>Stuff — <c>invCat 3</c>: everything else, the default category.</summary>
        public const int StuffSubPage = 3;

        /// <summary>How many sub-pages the vault page has — the Oracle hides buttons 4 and 5.</summary>
        public const int SubPageCount = 3;

        /// <summary>The Oracle string-table key for a sub-tab's caption — <c>Res.pipText("vault" + n)</c>.</summary>
        public static string SubPageName(int subPage, PipTextTable text)
        {
            if (subPage < 1 || subPage > SubPageCount) return "?";
            if (text != null && text.TryGet("p", "vault" + subPage, 0, out string localised)) return localised;
            return "vault" + subPage;
        }

        /// <summary>The Oracle's header keys (<c>PipPageVault.as:50-55</c>): <c>ii2</c> nazv, <c>ii7</c>
        /// kol, <c>ii8</c> mass, <c>ii9</c> mass2 — resolved against the document by the view.</summary>
        public static string[] HeaderKeys => new[] { "ii2", "ii7", "ii8", "ii9" };

        /// <summary>The readable no-document headers, the same role <see cref="PipInventoryList.HeaderFor(int)"/>
        /// serves for page 2.</summary>
        public static string[] HeaderLabels => new[] { "ITEM", "COUNT", "MASS", "TOTAL" };

        /// <summary>
        /// The rows the page shows for a sub-page, sorted — the port of the walk in
        /// <c>setSubPages</c> (<c>PipPageVault.as:59-111</c>).
        ///
        /// <para><b>The empty-row gate</b> — <c>inv.items[id].kol &lt;= 0 &amp;&amp; vault &lt;= 0</c> is
        /// not listed (<c>:61</c>): a row both the bag and the vault hold none of is dead. The tip
        /// exclusions (money, paint, spell, spec, key, instr, impl, art, scheme — <c>:66</c>) and the
        /// <c>invis</c> gate are the reader's job, because they need state the entry does not carry;
        /// both are recorded on the source.</para>
        ///
        /// <para><b>The sort</b> is the Oracle's <c>arr.sortOn(["sort","sort2","nazv"], [0, NUMERIC,
        /// 0])</c> (<c>:111</c>): category key, then the numeric <c>@sort</c>, then the name. The
        /// port sorts on the raw <c>@tip</c> instead of the localised category string — the same
        /// Oracle data without the un-extracted string table, and locale-independent, so a fixture
        /// can pin it (the identical divergence <see cref="PipInventoryList.RowsFor"/> records).</para>
        /// </summary>
        public static List<PipVaultRow> RowsFor(
            IReadOnlyList<PipVaultEntry> entries, int subPage, bool showHidden)
        {
            var rows = new List<PipVaultRow>();

            if (entries == null) return rows;

            if (subPage < 1 || subPage > SubPageCount)
            {
                throw new ArgumentOutOfRangeException(nameof(subPage), subPage,
                    $"The vault's sub-page is 1..{SubPageCount} (PipPageVault.as:24 hides 4 and 5).");
            }

            var matched = new List<PipVaultEntry>();
            for (int i = 0; i < entries.Count; i++)
            {
                PipVaultEntry entry = entries[i];
                if (entry.SubPage != subPage) continue;

                // PipPageVault.as:61 — `kol <= 0 && vault <= 0` is not listed.
                if (entry.Carried <= 0 && entry.Stored <= 0) continue;

                // Same showHidden rule as page 2 (PipPageInv.as:92-95): a stored weapon is listed
                // only while the toggle is on.
                if (entry.Hidden && !showHidden) continue;

                matched.Add(entry);
            }

            matched.Sort(Compare);

            for (int i = 0; i < matched.Count; i++)
            {
                rows.Add(BuildRow(matched[i]));
            }

            return rows;
        }

        /// <summary>The three-key comparison: category (ordinal), numeric <c>@sort</c>, then the name —
        /// the name tiebreak is the port's determinism addition, same justification as
        /// <see cref="PipInventoryList"/>.</summary>
        private static int Compare(PipVaultEntry a, PipVaultEntry b)
        {
            int c = string.CompareOrdinal(a.CategoryKey ?? string.Empty, b.CategoryKey ?? string.Empty);
            if (c != 0) return c;

            c = a.Sort1.CompareTo(b.Sort1);
            if (c != 0) return c;

            return string.CompareOrdinal(a.Name ?? string.Empty, b.Name ?? string.Empty);
        }

        /// <summary>
        /// The port of <c>setStatItem</c>'s column writes (<c>PipPageVault.as:150-162</c>). The mass
        /// pair is written only when the reader says the item has mass — the reader already applied
        /// the hard-mode gate — and <c>mass2</c> is <c>numb(kol * mass)</c> (<c>:159</c>).
        /// </summary>
        public static PipVaultRow BuildRow(PipVaultEntry entry)
        {
            // :160 — `item.kol.text = obj.kol`, a plain count.
            string carried = entry.Carried.ToString();

            string mass = string.Empty;
            string mass2 = string.Empty;
            if (entry.Kind == PipInventoryKind.Item && entry.Mass > 0f && entry.Carried > 0)
            {
                // :158-159 — mass is the per-unit figure, mass2 the stack total, both through numb().
                mass = PipBuckReadoutFormat.Numb(entry.Mass);
                mass2 = PipBuckReadoutFormat.Numb(entry.Mass * entry.Carried);
            }

            // :161-162 — the stepper's value is the stored count; the port renders it as a column.
            string stored = entry.Stored.ToString();

            return new PipVaultRow(entry, entry.Name ?? string.Empty, carried, mass, mass2, stored);
        }

        /// <summary>
        /// <c>sbrosHlam</c>'s row selection (<c>PipPageVault.as:274-303</c>) — which of the current
        /// sub-page's carried rows the "to vault" button dumps.
        ///
        /// <para><b>The rule, line for line.</b> A row with a carried stack is dumped unless it is
        /// whitelisted (<see cref="PipVaultLogic.KeepsInBagOnDump"/> — food, books, spheras,
        /// valuables, <c>@keep</c>) or it is ammo/explosive/components AND <c>checkAmmo</c> says a
        /// carried weapon feeds on it (<c>:286-291</c>). The match id and the weapon probes are
        /// already-resolved inputs — see <see cref="PipVaultLogic"/> — so this stays a pure filter.</para>
        ///
        /// <para><b>A row the bag holds none of cannot be dumped</b> — the Oracle's loop would add
        /// <c>kol == 0</c> to the vault, a no-op (<c>:293-296</c>) — so the filter requires
        /// <see cref="PipVaultEntry.Carried"/> &gt; 0 rather than reproducing the no-op.</para>
        /// </summary>
        public static List<string> DumpIds(IReadOnlyList<PipVaultEntry> entries, int subPage,
            IReadOnlyList<PipVaultWeaponProbe> probes)
        {
            var ids = new List<string>();

            if (entries == null) return ids;

            for (int i = 0; i < entries.Count; i++)
            {
                PipVaultEntry entry = entries[i];
                if (entry.SubPage != subPage) continue;
                if (entry.Carried <= 0) continue;

                // The Oracle's dump walks inv.items (PipPageVault.as:279-299) — stackables only.
                // Weapons and armour are the port's page extension, and dumping one would call for an
                // instance move this rule never makes.
                if (entry.Kind != PipInventoryKind.Item) continue;

                // PipPageVault.as:281 — the whitelist.
                if (PipVaultLogic.KeepsInBagOnDump(entry.RawTip, entry.Keep)) continue;

                // PipPageVault.as:286-291 — ammo, explosives and weapon components survive the dump
                // when a carried weapon still feeds on them.
                if (PipVaultLogic.NeedsAmmoCheck(entry.RawTip))
                {
                    string matchId = PipVaultLogic.ResolveMatchId(entry.RawTip, entry.Id,
                        entry.BaseId, entry.HasBase);
                    if (PipVaultLogic.IsAmmoForCarriedWeapon(matchId, probes)) continue;
                }

                ids.Add(entry.Id);
            }

            return ids;
        }

        /// <summary>
        /// The bottom strip — the port of <c>PipPageVault.showBottext</c> (<c>:122-132</c>) over
        /// <c>inv.retMass(page2)</c> (<c>Invent.as:1504-1526</c>). Unlike page 2's strip there is no
        /// caps line: the vault page writes ONLY the category mass, and only in hard mode — with the
        /// flag off the Oracle assigns <c>""</c>, which the view renders as a blank strip.
        ///
        /// <para><b>The over-cap class is the Oracle's</b> — <c>"red"</c> when the mass exceeds the
        /// ceiling, otherwise <c>"mass"</c> — resolved to a hex colour through
        /// <see cref="PipBuckReadoutFormat"/>, the same substitution the status rows make.</para>
        /// </summary>
        /// <param name="mass">The category's carried mass — AS3 <c>inv.mass[page2]</c>.</param>
        /// <param name="max">The category's ceiling — AS3 <c>pers["maxm" + page2]</c>.</param>
        /// <param name="label">The resolved <c>allmassN</c> caption, or null/empty for the raw strip.</param>
        public static string BottomText(float mass, float max, string label)
        {
            string cls = mass > max ? "red" : "mass";
            string body = PipBuckReadoutFormat.Numb(mass) + "/" + PipBuckReadoutFormat.As3Round(max);

            string text = PipBuckReadoutFormat.Wrap(body, PipBuckReadoutFormat.ClassToHex(cls));
            return string.IsNullOrEmpty(label) ? text : label + ": " + text;
        }

        /// <summary>The Oracle's stepper bounds (<c>PipPageVault.as:161</c>) — kept as the pure rule
        /// even though the port has no stepper, because a caller (and a fixture) can then pin that
        /// the page never offers more than the row holds in total.</summary>
        public static int StepperMaximum(int carried, int stored)
        {
            return carried + stored;
        }
    }
}
