using System.Collections.Generic;
using NUnit.Framework;
using PFE.Core.Rng;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Trade;
using PFE.UI.PipBuck;
using PFE.UI.PipBuck.Pages;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the trade page's Oracle-faithful row columns, Accept visibility, footer strings and the
    /// "sell all valuables" mode (<c>PipPageVend.as:287-296, 491-568, 700, 997-1011</c>).
    /// </summary>
    [TestFixture]
    public sealed class PipPageVendTradeTests
    {
        private sealed class EmptyItems : IVendorItemSource
        {
            public string Roll(string tip, int level) => null;
            public bool TryResolveItem(string rawId, string requestedTip, out string resolvedTip,
                out int baseStock)
            {
                resolvedTip = string.Empty;
                baseStock = 0;
                return false;
            }
        }

        private sealed class ConstantRng : IRngService
        {
            public uint NextUInt() => 1u;
            public float NextFloat() => 0.5f;
            public int NextInt(int maxExclusive) => 0;
            public int Range(int minInclusive, int maxExclusive) => minInclusive;
            public float Range(float min, float max) => min;
            public bool Chance(float probability) => false;
            public void Shuffle<T>(IList<T> list) { }
            public IRngService GetStream(RngStream stream, int? salt = null) => this;
        }

        private sealed class FakeSource : IVendorPageSource
        {
            public VendorPageContext Ctx = new VendorPageContext
            {
                Caps = 200,
                Level = 10,
                InBase = true
            };

            public readonly List<VendorSellRow> Sell = new List<VendorSellRow>();
            public readonly Dictionary<string, VendorItemFacts> Facts =
                new Dictionary<string, VendorItemFacts>();
            public readonly Dictionary<string, int> PlayerStockById = new Dictionary<string, int>();
            public readonly List<(string itemId, int count)> Removed = new List<(string, int)>();

            public readonly Dictionary<string, int> QuestStatesById = new Dictionary<string, int>();
            public readonly Dictionary<string, string> QuestNamesById = new Dictionary<string, string>();
            public readonly List<(string questId, int state, string npcId)> Activated =
                new List<(string, int, string)>();
            public int PlayerLevelValue = 10;

            public VendorPageContext Context => Ctx;
            public float BarterMultiplier => 1f;

            public VendorItemFacts Item(string itemId, int variant = 0)
                => Facts.TryGetValue(itemId, out VendorItemFacts facts) ? facts : default;

            public int PlayerStock(string itemId)
                => PlayerStockById.TryGetValue(itemId, out int stock) ? stock : 0;

            public List<VendorSellRow> SellRows() => new List<VendorSellRow>(Sell);
            public List<VendorRepairRow> RepairRows(float vendorMult, float armorMult)
                => new List<VendorRepairRow>();
            public int QuestState(string questId, string npcId = "")
                => QuestStatesById.TryGetValue(questId, out int state) ? state : 0;
            public string QuestName(string questId)
                => QuestNamesById.TryGetValue(questId, out string name) ? name : questId;
            public int PlayerLevel => PlayerLevelValue;
            public PipTaskLandFacts Land(string landId) => null;
            public QuestFacts QuestFacts(string questId) => null;
            public QuestRuntimeState QuestRuntime(string questId) => null;
            public int SkillLevel(string skillId) => 0;

            public bool AddPurchased(string itemId, int count, int variant = 0) => true;

            public bool RemoveSold(string itemId, int count)
            {
                Removed.Add((itemId, count));
                return true;
            }

            public bool SpendCaps(int amount)
            {
                if (amount > Ctx.Caps) return false;
                Ctx.Caps -= amount;
                return true;
            }

            public void ReceiveCaps(int amount) => Ctx.Caps += amount;
            public bool RepairItem(string rid, float amount) => true;
            public void ActivateQuest(string questId, int state, string npcId = "")
                => Activated.Add((questId, state, npcId));

            public bool OwnsScheme(string itemId) => false;
            public bool OwnsWeaponVariantAtLeast(string itemId, int variant) => false;
            public bool OwnsArmor(string itemId) => false;
            public bool OwnsArt(string itemId) => false;
            public bool TriggerIsOne(string triggerName) => false;
        }

        private const string TableXml = @"<all>
  <pip id='caps'><n>Caps</n></pip>
  <pip id='ost'><n>left</n></pip>
  <pip id='vcaps'><n>Merchant has caps</n></pip>
  <pip id='transaction'><n>Accept the deal</n></pip>
  <pip id='sellall'><n>Sell valuables</n></pip>
  <pip id='est'><n>yes</n></pip>
  <pip id='sel'><n>selected</n></pip>
</all>";

        private sealed class Rig
        {
            public GameObject Root;
            public Transform Page;
            public PipPageVendView View;
            public FakeSource Source;
        }

        private readonly List<Object> _cleanup = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
        }

        private Rig Build()
        {
            var source = new FakeSource();
            var rootGo = new GameObject("PipVendTestRoot", typeof(RectTransform));
            _cleanup.Add(rootGo);

            var view = new PipPageVendView(null, source);
            view.Configure(null, null, PipTextTable.Parse(TableXml));
            view.Build((RectTransform)rootGo.transform);

            Transform page = rootGo.transform.Find("PipVend Page");
            Assert.IsNotNull(page, "The trade page root was not built.");
            return new Rig { Root = rootGo, Page = page, View = view, Source = source };
        }

        private static VendorRuntime EmptyVendor()
            => new VendorRuntime(1, VendorKind.Vendor, 0, new ConstantRng(), new EmptyItems());

        private VendorRuntime QuestVendor(params string[] questIds)
        {
            var definition = ScriptableObject.CreateInstance<VendorDefinition>();
            definition.vendorId = "vendor";
            foreach (string questId in questIds)
            {
                definition.tasks.Add(new VendorTaskEntry { taskId = questId });
            }
            _cleanup.Add(definition);

            return new VendorRuntime(definition, new ConstantRng(), new EmptyItems());
        }

        private static Text Cell(Transform page, int row, int column)
        {
            Transform cell = page.Find("Row" + row + "/Col" + column);
            Assert.IsNotNull(cell, $"Row{row}/Col{column} was not built.");
            return cell.GetComponent<Text>();
        }

        private static Transform Confirm(Transform page)
        {
            Transform confirm = page.Find("butOk");
            Assert.IsNotNull(confirm, "butOk was not built.");
            return confirm;
        }

        private static string ConfirmLabel(Transform page)
        {
            Transform label = Confirm(page).Find("text");
            Assert.IsNotNull(label, "butOk/text was not built.");
            return label.GetComponent<Text>().text;
        }

        private static void ClickRow(Transform page, int row)
        {
            Transform rowTransform = page.Find("Row" + row);
            Assert.IsNotNull(rowTransform);
            var relay = rowTransform.GetComponent<IPointerClickHandler>();
            Assert.IsNotNull(relay);
            relay.OnPointerClick(null);
        }

        [Test]
        public void SellAll_InBase_IsVisibleAndSelectsOnlyValuablesThenCommitsOnNextClick()
        {
            Rig rig = Build();
            rig.Source.Ctx = new VendorPageContext { Caps = 200, InBase = true };
            rig.Source.Sell.Add(new VendorSellRow
            {
                Rid = "gold", Id = "gold", Tip = "valuables", Name = "Gold", Kol = 3, Price = 10,
                SortName = "a"
            });
            rig.Source.Sell.Add(new VendorSellRow
            {
                Rid = "junk", Id = "junk", Tip = "misc", Name = "Junk", Kol = 2, Price = 5,
                SortName = "b"
            });

            VendorRuntime vendor = EmptyVendor();
            rig.View.Open(vendor, "vendor", "vr");
            rig.View.SetStatus((int)VendorSubPage.Sell);

            Transform confirm = Confirm(rig.Page);
            Assert.IsTrue(confirm.gameObject.activeSelf, "In a base the Sell Accept button starts visible.");
            Assert.AreEqual("Sell valuables", ConfirmLabel(rig.Page));

            confirm.GetComponent<Button>().onClick.Invoke();

            Assert.AreEqual("Accept the deal", ConfirmLabel(rig.Page));
            Assert.AreEqual(30f, vendor.KolSell);
            Assert.IsEmpty(rig.Source.Removed, "The first click selects; the next transaction click sells.");
            Assert.AreEqual("0", Cell(rig.Page, 0, 1).text,
                "A selected valuables row shows kol - bou.");
            Assert.AreEqual("2", Cell(rig.Page, 1, 1).text,
                "A non-valuables row is not selected by sell-all.");
            Assert.IsNotNull(rig.Page.Find("bottext"));
            Assert.That(rig.Page.Find("bottext").GetComponent<Text>().text, Does.Contain("(+30)"));

            confirm.GetComponent<Button>().onClick.Invoke();

            Assert.AreEqual(1, rig.Source.Removed.Count);
            Assert.AreEqual(("gold", 3), rig.Source.Removed[0]);
            Assert.AreEqual(230, rig.Source.Ctx.Caps);
            Assert.AreEqual("Sell valuables", ConfirmLabel(rig.Page),
                "sell() ends in setStatus(), which re-arms selall inside a base.");
        }

        [Test]
        public void SellAccept_OutsideABase_HiddenUntilARowIsSelected_AndShowsVendorPurse()
        {
            Rig rig = Build();
            rig.Source.Ctx = new VendorPageContext { Caps = 50, InBase = false };
            rig.Source.Sell.Add(new VendorSellRow
            {
                Rid = "gold", Id = "gold", Tip = "valuables", Name = "Gold", Kol = 3, Price = 10,
                SortName = "a"
            });
            rig.Source.Sell.Add(new VendorSellRow
            {
                Rid = "junk", Id = "junk", Tip = "misc", Name = "Junk", Kol = 2, Price = 5,
                SortName = "b"
            });

            VendorRuntime vendor = EmptyVendor();
            rig.View.Open(vendor, "vendor", "vr");
            rig.View.SetStatus((int)VendorSubPage.Sell);

            Transform confirm = Confirm(rig.Page);
            Assert.IsFalse(confirm.gameObject.activeSelf,
                "Outside a base the Sell Accept button is hidden until a row is selected.");

            ClickRow(rig.Page, 0);

            Assert.IsTrue(confirm.gameObject.activeSelf);
            Assert.AreEqual("Accept the deal", ConfirmLabel(rig.Page));
            Assert.That(rig.Page.Find("bottext").GetComponent<Text>().text,
                Does.Contain("Merchant has caps"));
        }

        [Test]
        public void BuyColumns_ShowGearConditionAndEst_AndConsumableStockMinusPending()
        {
            Rig rig = Build();
            rig.Source.Facts["potion"] = new VendorItemFacts
            {
                Exists = true, Name = "Potion", Tip = "med", Price = 50, SellPrice = 10
            };
            rig.Source.Facts["gun"] = new VendorItemFacts
            {
                Exists = true, Name = "Gun", Tip = "weapon", Price = 100
            };
            rig.Source.PlayerStockById["potion"] = 3;

            VendorRuntime vendor = EmptyVendor();
            vendor.Buys.Add(new VendorStock
            {
                Id = "potion", Tip = "med", Kol = 5, Sost = 1f
            });
            vendor.Buys.Add(new VendorStock
            {
                Id = "gun", Tip = "weapon", Kol = 5, Sost = 0.6f
            });
            vendor.Buys2["potion"] = vendor.Buys[0];
            vendor.Buys2["gun"] = vendor.Buys[1];

            rig.View.Open(vendor, "vendor", "vr");
            vendor.Buys[0].Bou = 2;   // pending purchase on the consumable
            rig.View.SetStatus((int)VendorSubPage.Buy);

            // Sorted by category name: med first, weapon second.
            Assert.AreEqual("Potion", Cell(rig.Page, 0, 0).text);
            Assert.AreEqual("3", Cell(rig.Page, 0, 1).text, "You have column for a consumable.");
            Assert.AreEqual("3", Cell(rig.Page, 0, 2).text, "kol - bou (5 - 2).");
            Assert.AreEqual("50", Cell(rig.Page, 0, 3).text);

            Assert.AreEqual("60%", Cell(rig.Page, 1, 1).text,
                "PipPageVend.as:548 — round(sost * 100) %.");
            Assert.AreEqual("yes", Cell(rig.Page, 1, 2).text, "PipPageVend.as:551 — est when bou == 0.");
            Assert.AreEqual("100", Cell(rig.Page, 1, 3).text);
        }

        [Test]
        public void BuyAccept_HiddenWithNoSelection_ShownAfterClick_AndFooterShowsPending()
        {
            Rig rig = Build();
            rig.Source.Facts["gun"] = new VendorItemFacts
            {
                Exists = true, Name = "Gun", Tip = "weapon", Price = 100
            };

            VendorRuntime vendor = EmptyVendor();
            vendor.Buys.Add(new VendorStock
            {
                Id = "gun", Tip = "weapon", Kol = 5, Sost = 1f
            });
            vendor.Buys2["gun"] = vendor.Buys[0];

            rig.View.Open(vendor, "vendor", "vr");
            Transform confirm = Confirm(rig.Page);
            Assert.IsFalse(confirm.gameObject.activeSelf,
                "PipPageVend.as:223 — Buy starts with the Accept button hidden.");

            ClickRow(rig.Page, 0);

            Assert.IsTrue(confirm.gameObject.activeSelf, "PipPageVend.as:700 — selBuy shows the button.");
            Assert.AreEqual("selected", Cell(rig.Page, 0, 2).text,
                "PipPageVend.as:555 — a selected gear row shows sel.");
            Assert.That(rig.Page.Find("bottext").GetComponent<Text>().text,
                Is.EqualTo("Caps: 200 (-100; 100 left)"));

            ClickRow(rig.Page, 0);

            Assert.That(rig.Page.Find("bottext").GetComponent<Text>().text,
                Is.EqualTo("Caps: 200 (-200; 0 left)"));
        }

        [Test]
        public void Quests_TakingOfferedQuest_ClickActivatesWithNotStartedState()
        {
            Rig rig = Build();
            rig.Source.QuestStatesById["questOffer"] = 0;
            rig.Source.QuestNamesById["questOffer"] = "Help the Camp";

            VendorRuntime vendor = QuestVendor("questOffer");
            rig.View.Open(vendor, "npc1", "npc");
            rig.View.SetStatus((int)VendorSubPage.Quests);

            Assert.AreEqual("Help the Camp", Cell(rig.Page, 0, 0).text);
            Assert.AreEqual(string.Empty, Cell(rig.Page, 0, 3).text,
                "An offered quest shows no state caption before it is in the journal.");

            ClickRow(rig.Page, 0);

            Assert.AreEqual(1, rig.Source.Activated.Count);
            Assert.AreEqual(("questOffer", 0, "npc1"), rig.Source.Activated[0]);
        }

        [Test]
        public void Quests_CompletingReadyQuest_ClickReportsWithStateThree()
        {
            Rig rig = Build();
            rig.Source.QuestStatesById["questReady"] = 3;
            rig.Source.QuestNamesById["questReady"] = "Clear the Anthills";

            VendorRuntime vendor = QuestVendor("questReady");
            rig.View.Open(vendor, "npc1", "npc");
            rig.View.SetStatus((int)VendorSubPage.Quests);

            Assert.AreEqual("Clear the Anthills", Cell(rig.Page, 0, 0).text);
            Assert.AreEqual("all ready", Cell(rig.Page, 0, 3).text);

            ClickRow(rig.Page, 0);

            Assert.AreEqual(1, rig.Source.Activated.Count);
            Assert.AreEqual(("questReady", 3, "npc1"), rig.Source.Activated[0]);
        }
    }
}
