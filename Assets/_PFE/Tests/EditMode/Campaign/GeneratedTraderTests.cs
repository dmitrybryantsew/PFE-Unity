using System.Collections.Generic;
using MessagePipe;
using NUnit.Framework;
using PFE.Core.Messages;
using PFE.Core.Rng;
using PFE.Systems.Campaign;
using PFE.Systems.Trade;

namespace PFE.Tests.EditMode.Campaign
{
    /// <summary>
    /// Pins the generated (XML-less) trader shelf — <c>NPC.as:82</c> <c>new Vendor(ndif,null,null,vid)</c>
    /// and <c>Vendor.as:136-147</c>: the no-persona <c>vendor</c>/<c>doctor</c> placements get a live
    /// shelf, cached on the NPC, and excluded from the save payload (<c>Vendor.as:314-320</c>).
    /// </summary>
    [TestFixture]
    public sealed class GeneratedTraderTests
    {
        private sealed class RecordingPublisher<T> : IPublisher<T>
        {
            public readonly List<T> Published = new List<T>();
            public void Publish(T message) => Published.Add(message);
        }

        private sealed class ConstantRng : IRngService
        {
            public uint NextUInt() => 1u;
            public float NextFloat() => 0.5f;
            public int NextInt(int maxExclusive) => maxExclusive > 0 ? maxExclusive / 2 : 0;
            public int Range(int minInclusive, int maxExclusive) => minInclusive;
            public float Range(float min, float max) => (min + max) * 0.5f;
            public bool Chance(float probability) => probability > 0.5f;
            public void Shuffle<T>(IList<T> list) { }
            public IRngService GetStream(RngStream stream, int? salt = null) => this;
        }

        private sealed class FakeItems : IVendorItemSource
        {
            public string Roll(string tip, int level) => tip + "_thing";

            public bool TryResolveItem(string rawId, string requestedTip, out string resolvedTip,
                out int baseStock)
            {
                resolvedTip = string.IsNullOrEmpty(requestedTip) ? "med" : requestedTip;
                baseStock = 2;
                return !string.IsNullOrEmpty(rawId);
            }
        }

        private static CampaignManager Manager(out RecordingPublisher<VendorOpenedMessage> publisher)
        {
            publisher = new RecordingPublisher<VendorOpenedMessage>();
            var campaign = new CampaignManager(catalog: null, vendorOpenedPublisher: publisher,
                vendorItems: new FakeItems(), vendorRng: new ConstantRng())
            {
                VendorBarterLevelProvider = () => 0,
                VendorLevelProvider = _ => 4
            };
            return campaign;
        }

        [Test]
        public void RequestTrade_GeneratesAVendorShelf()
        {
            CampaignManager campaign = Manager(out RecordingPublisher<VendorOpenedMessage> publisher);

            campaign.RequestTrade("v_expl", "vendor", "vr");

            Assert.AreEqual(1, publisher.Published.Count);
            Assert.AreEqual("vendor", publisher.Published[0].VendorId);
            Assert.AreEqual("vr", publisher.Published[0].NpcInter);

            Assert.IsTrue(campaign.TryGetVendor("vendor", "v_expl", out VendorRuntime vendor));
            Assert.IsNotNull(vendor);
            Assert.AreEqual(VendorKind.Vendor, vendor.Kind);
            Assert.Greater(vendor.Buys.Count, 0, "A generated vendor must stock rows.");
        }

        [Test]
        public void Doctor_GeneratesADoctorShelfWithoutWeaponRows()
        {
            CampaignManager campaign = Manager(out _);

            campaign.RequestTrade("doctor", "doctor", "doc");

            Assert.IsTrue(campaign.TryGetVendor("doctor", "doctor", out VendorRuntime vendor));
            Assert.AreEqual(VendorKind.Doctor, vendor.Kind);
            Assert.Greater(vendor.Buys.Count, 0);
            for (int i = 0; i < vendor.Buys.Count; i++)
            {
                Assert.AreNotEqual("weapon", vendor.Buys[i].Tip,
                    "Vendor.as:153/174-181 — a doctor never rolls the weapon pass.");
            }
        }

        [Test]
        public void ReopeningTheSameNpc_KeepsTheSameShelfAndStockChanges()
        {
            CampaignManager campaign = Manager(out _);
            Assert.IsTrue(campaign.TryGetVendor("vendor", "v_expl", out VendorRuntime first));

            int stockBefore = first.Buys[0].Kol;
            first.Buys[0].Kol = stockBefore - 1;

            Assert.IsTrue(campaign.TryGetVendor("vendor", "v_expl", out VendorRuntime second));
            Assert.AreSame(first, second, "The generated shelf belongs to the NPC and must survive reopening.");
            Assert.AreEqual(stockBefore - 1, second.Buys[0].Kol);
        }

        [Test]
        public void GeneratedVendors_AreAbsentFromTheSavePayload()
        {
            CampaignManager campaign = Manager(out _);
            campaign.RequestTrade("v_expl", "vendor", "vr");
            campaign.RequestTrade("doctor", "doctor", "doc");

            Dictionary<string, List<VendorStockSave>> saved = campaign.Vendors.Save();
            Assert.IsFalse(saved.ContainsKey("vendor"), "Vendor.as:314-320 — XML-less vendors save null.");
            Assert.IsFalse(saved.ContainsKey("doctor"));
            Assert.IsEmpty(campaign.CaptureVendorSave());
        }
    }
}
