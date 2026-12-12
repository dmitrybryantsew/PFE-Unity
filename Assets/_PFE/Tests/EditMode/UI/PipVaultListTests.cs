using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PFE.Systems.Inventory;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the vault page's list rules — <see cref="PipVaultList"/>: the port of
    /// <c>PipPageVault.setSubPages</c>'s filter and sort, <c>setStatItem</c>'s columns, and
    /// <c>sbrosHlam</c>'s row selection.
    ///
    /// <para><b>The reader is not under test.</b> <c>PlayerPipVaultSource</c> needs a live
    /// <c>GameInventory</c>, which needs definition assets; it is deliberately thin for that reason —
    /// the tip exclusions, the <c>invis</c> gate and the scheme-only skip are recorded on it. Every
    /// branch that CAN run offline runs here, each named for the Oracle line it stands on.</para>
    /// </summary>
    [TestFixture]
    public class PipVaultListTests
    {
        // ── Builders ─────────────────────────────────────────────────────────

        private static PipVaultEntry Item(string id, int subPage, string rawTip = "stuff",
            int carried = 1, int stored = 0, int sort = 0, float mass = 0f)
        {
            return new PipVaultEntry
            {
                Id = id,
                Name = id,
                Kind = PipInventoryKind.Item,
                SubPage = subPage,
                CategoryKey = rawTip,
                Sort1 = sort,
                Carried = carried,
                Stored = stored,
                Mass = mass,
                RawTip = rawTip,
            };
        }

        private static PipVaultEntry Weapon(string id, int carried, int stored, bool hidden = false)
        {
            return new PipVaultEntry
            {
                Id = id,
                Name = id,
                Kind = PipInventoryKind.Weapon,
                SubPage = PipVaultList.EquipmentSubPage,
                CategoryKey = "w2",
                Sort1 = hidden ? 3 : 1,
                Carried = carried,
                Stored = stored,
                Hidden = hidden,
            };
        }

        private static string[] Ids(IEnumerable<PipVaultRow> rows)
            => rows.Select(r => r.Id).ToArray();

        // ── Sub-pages ────────────────────────────────────────────────────────

        [Test]
        public void SubPages_AreTheOraclesThreeInvCatValues()
        {
            // PipPageVault.as:24 hides buttons 4 and 5; sub-tabs are invCat 1..3.
            Assert.AreEqual(1, PipVaultList.EquipmentSubPage);
            Assert.AreEqual(2, PipVaultList.AmmunitionSubPage);
            Assert.AreEqual(3, PipVaultList.StuffSubPage);
            Assert.AreEqual(3, PipVaultList.SubPageCount);
        }

        [Test]
        public void SubPageName_ResolvesThroughTheDocumentKey()
        {
            Assert.AreEqual("vault1", PipVaultList.SubPageName(1, null));
            Assert.AreEqual("vault3", PipVaultList.SubPageName(3, null));
            Assert.AreEqual("?", PipVaultList.SubPageName(4, null));
        }

        [Test]
        public void HeaderKeys_AreTheOraclesFourColumns()
        {
            // PipPageVault.as:50-55 — ii2 nazv, ii7 kol, ii8 mass, ii9 mass2.
            CollectionAssert.AreEqual(new[] { "ii2", "ii7", "ii8", "ii9" }, PipVaultList.HeaderKeys);
        }

        // ── RowsFor — the filter and sort ────────────────────────────────────

        [Test]
        public void RowsFor_ListsOnlyTheRequestedSubPage()
        {
            var entries = new[]
            {
                Item("a", PipVaultList.EquipmentSubPage),
                Item("b", PipVaultList.AmmunitionSubPage),
                Item("c", PipVaultList.StuffSubPage),
            };

            CollectionAssert.AreEqual(new[] { "b" },
                Ids(PipVaultList.RowsFor(entries, PipVaultList.AmmunitionSubPage, showHidden: false)));
        }

        [Test]
        public void RowsFor_DropsTheRowBothSidesHoldNoneOf()
        {
            // PipPageVault.as:61 — `kol <= 0 && vault <= 0` is not listed.
            var entries = new[]
            {
                Item("dead", PipVaultList.StuffSubPage, carried: 0, stored: 0),
                Item("vault-only", PipVaultList.StuffSubPage, carried: 0, stored: 4),
                Item("bag-only", PipVaultList.StuffSubPage, carried: 2, stored: 0),
            };

            // Ordinal name tiebreak: "bag-only" sorts before "vault-only" (the port's determinism
            // addition, same as PipInventoryList).
            CollectionAssert.AreEqual(new[] { "bag-only", "vault-only" },
                Ids(PipVaultList.RowsFor(entries, PipVaultList.StuffSubPage, showHidden: false)));
        }

        [Test]
        public void RowsFor_HiddenWeaponDroppedUnlessShowHidden()
        {
            // Same rule as page 2 (PipPageInv.as:92-95).
            var entries = new[]
            {
                Weapon("open", carried: 1, stored: 0),
                Weapon("stored", carried: 0, stored: 1, hidden: true),
            };

            CollectionAssert.AreEqual(new[] { "open" },
                Ids(PipVaultList.RowsFor(entries, PipVaultList.EquipmentSubPage, showHidden: false)));
            CollectionAssert.AreEqual(new[] { "open", "stored" },
                Ids(PipVaultList.RowsFor(entries, PipVaultList.EquipmentSubPage, showHidden: true)));
        }

        [Test]
        public void RowsFor_SortsByCategoryThenSortThenName()
        {
            // PipPageVault.as:111 — sortOn(["sort","sort2","nazv"], [0, NUMERIC, 0]).
            var entries = new[]
            {
                Item("zeta", PipVaultList.StuffSubPage, rawTip: "med", sort: 0),
                Item("beta", PipVaultList.StuffSubPage, rawTip: "med", sort: 1),
                Item("alpha", PipVaultList.StuffSubPage, rawTip: "compa", sort: 9),
            };

            // Within one category the numeric @sort ascending decides, then the name.
            CollectionAssert.AreEqual(new[] { "alpha", "zeta", "beta" },
                Ids(PipVaultList.RowsFor(entries, PipVaultList.StuffSubPage, showHidden: false)));
        }

        [Test]
        public void RowsFor_RefusesASubPageOutsideOneToThree()
        {
            var entries = new[] { Item("a", PipVaultList.StuffSubPage) };
            Assert.Throws<System.ArgumentOutOfRangeException>(
                () => PipVaultList.RowsFor(entries, 4, showHidden: false));
        }

        [Test]
        public void RowsFor_NullEntries_IsEmptyAndDoesNotThrow()
        {
            CollectionAssert.IsEmpty(PipVaultList.RowsFor(null, PipVaultList.StuffSubPage, showHidden: false));
        }

        // ── BuildRow — the columns (setStatItem, :134-163) ───────────────────

        [Test]
        public void BuildRow_CountIsTheCarriedStack()
        {
            PipVaultRow row = PipVaultList.BuildRow(
                Item("ammo", PipVaultList.AmmunitionSubPage, carried: 37, stored: 12));

            Assert.AreEqual("37", row.Carried);
            Assert.AreEqual("12", row.Stored);
        }

        [Test]
        public void BuildRow_MassColumnsArePerUnitAndTotal()
        {
            // :158-159 — mass is per-unit, mass2 is numb(kol * mass).
            PipVaultRow row = PipVaultList.BuildRow(
                Item("ammo", PipVaultList.AmmunitionSubPage, carried: 10, mass: 0.25f));

            Assert.AreEqual("0.3", row.Mass);
            Assert.AreEqual("2.5", row.Mass2);
        }

        [Test]
        public void BuildRow_MassColumnsBlankWithoutMassOrCarried()
        {
            PipVaultRow noMass = PipVaultList.BuildRow(
                Item("x", PipVaultList.StuffSubPage, carried: 5, mass: 0f));
            Assert.AreEqual("", noMass.Mass);
            Assert.AreEqual("", noMass.Mass2);

            PipVaultRow noCarry = PipVaultList.BuildRow(
                Item("y", PipVaultList.StuffSubPage, carried: 0, stored: 2, mass: 1f));
            Assert.AreEqual("", noCarry.Mass);
            Assert.AreEqual("", noCarry.Mass2);
        }

        [Test]
        public void BuildRow_WeaponsAndArmourNeverUseTheMassColumn()
        {
            // The mass columns are an items-only shape in the Oracle's row too.
            PipVaultRow row = PipVaultList.BuildRow(Weapon("gun", carried: 1, stored: 0));
            Assert.AreEqual("", row.Mass);
            Assert.AreEqual("", row.Mass2);
            Assert.AreEqual("1", row.Carried);
        }

        [Test]
        public void BuildRow_DimmedWhenTheBagHoldsNone()
        {
            // :153-156 — nazv.alpha = 0.5 at kol == 0.
            Assert.IsTrue(PipVaultList.BuildRow(
                Item("v", PipVaultList.StuffSubPage, carried: 0, stored: 3)).Dimmed);
            Assert.IsFalse(PipVaultList.BuildRow(
                Item("b", PipVaultList.StuffSubPage, carried: 1, stored: 0)).Dimmed);
        }

        // ── DumpIds — sbrosHlam's row selection (:274-303) ───────────────────

        private static readonly IReadOnlyList<PipVaultWeaponProbe> NoProbes =
            new List<PipVaultWeaponProbe>();

        [Test]
        public void DumpIds_DumpsPlainStuff()
        {
            var entries = new[] { Item("compa", PipVaultList.StuffSubPage, carried: 5) };
            CollectionAssert.AreEqual(new[] { "compa" },
                PipVaultList.DumpIds(entries, PipVaultList.StuffSubPage, NoProbes));
        }

        [Test]
        public void DumpIds_KeepsWhitelistedRows()
        {
            // :281 — food, books, spheras and valuables never dump.
            var entries = new[]
            {
                Item("apple", PipVaultList.StuffSubPage, rawTip: "food", carried: 2),
                Item("skill", PipVaultList.StuffSubPage, rawTip: "book", carried: 1),
                Item("orb", PipVaultList.StuffSubPage, rawTip: "sphera", carried: 1),
                Item("gem", PipVaultList.StuffSubPage, rawTip: "valuables", carried: 3),
                Item("scrap", PipVaultList.StuffSubPage, rawTip: "compa", carried: 4),
            };

            CollectionAssert.AreEqual(new[] { "scrap" },
                PipVaultList.DumpIds(entries, PipVaultList.StuffSubPage, NoProbes));
        }

        [Test]
        public void DumpIds_AmmoProtectedByCheckAmmo_Stays()
        {
            // :286-291 — an "a" row a carried weapon feeds on survives the dump.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("pistol", 2, "w10", 0),
            };
            var entries = new[]
            {
                new PipVaultEntry
                {
                    Id = "w10_p", Name = "w10_p", Kind = PipInventoryKind.Item,
                    SubPage = PipVaultList.AmmunitionSubPage, CategoryKey = "a",
                    Carried = 30, Stored = 0, RawTip = "a", BaseId = "w10", HasBase = true,
                },
            };

            CollectionAssert.IsEmpty(
                PipVaultList.DumpIds(entries, PipVaultList.AmmunitionSubPage, probes));
        }

        [Test]
        public void DumpIds_UnprotectedAmmo_Dumps()
        {
            var entries = new[]
            {
                new PipVaultEntry
                {
                    Id = "w99_p", Name = "w99_p", Kind = PipInventoryKind.Item,
                    SubPage = PipVaultList.AmmunitionSubPage, CategoryKey = "a",
                    Carried = 30, Stored = 0, RawTip = "a", BaseId = "w99", HasBase = true,
                },
            };

            CollectionAssert.AreEqual(new[] { "w99_p" },
                PipVaultList.DumpIds(entries, PipVaultList.AmmunitionSubPage, NoProbes));
        }

        [Test]
        public void DumpIds_SkipsVaultOnlyRowsAndOtherSubPages()
        {
            // kol == 0 rows have nothing to dump (:293-296 would add 0), and the dump only reaches
            // the CURRENT sub-page's rows.
            var entries = new[]
            {
                Item("ghost", PipVaultList.StuffSubPage, carried: 0, stored: 2),
                Item("elsewhere", PipVaultList.AmmunitionSubPage, rawTip: "compa", carried: 3),
                Item("real", PipVaultList.StuffSubPage, rawTip: "compa", carried: 3),
            };

            CollectionAssert.AreEqual(new[] { "real" },
                PipVaultList.DumpIds(entries, PipVaultList.StuffSubPage, NoProbes));
        }

        [Test]
        public void DumpIds_NeverDumpsWeaponsOrArmour()
        {
            // sbrosHlam walks inv.items only; the instance rows are the port's extension.
            var entries = new[]
            {
                Weapon("gun", carried: 1, stored: 0),
                Item("compa", PipVaultList.EquipmentSubPage, carried: 2),
            };

            CollectionAssert.AreEqual(new[] { "compa" },
                PipVaultList.DumpIds(entries, PipVaultList.EquipmentSubPage, NoProbes));
        }

        // ── BottomText — retMass (Invent.as:1504-1526) ───────────────────────

        [Test]
        public void BottomText_IsTheLabelAndThePair()
        {
            string text = PipVaultList.BottomText(mass: 12.5f, max: 100f, label: "WEIGHT");

            StringAssert.StartsWith("WEIGHT: ", text);
            StringAssert.Contains("12.5/100", text);
        }

        [Test]
        public void BottomText_OverCap_UsesTheRedClass()
        {
            // Invent.as:1523-1525 — the class is "red" over the cap, "mass" under it. The hexes are
            // pinned explicitly: a test that only checks "the two strings differ" would pass when the
            // class was flattened to one value, which is the mutation this guards.
            string over = PipVaultList.BottomText(mass: 150f, max: 100f, label: null);
            string under = PipVaultList.BottomText(mass: 50f, max: 100f, label: null);

            string redHex = PipBuckReadoutFormat.ClassToHex("red");
            string massHex = PipBuckReadoutFormat.ClassToHex("mass");

            StringAssert.Contains(redHex, over);
            StringAssert.DoesNotContain(massHex, over);
            StringAssert.Contains(massHex, under);
        }

        // ── StepperMaximum (:161) ────────────────────────────────────────────

        [Test]
        public void StepperMaximum_IsTheTwoSidesTogether()
        {
            Assert.AreEqual(15, PipVaultList.StepperMaximum(carried: 12, stored: 3));
        }
    }
}
