using System.IO;
using NUnit.Framework;
using PFE.Systems.Crafting;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;
using PFE.UI.PipBuck.Pages;

namespace PFE.Tests.EditMode.UI
{
    [TestFixture]
    public class WorkbenchMessageFormatTests
    {
        private const string InlineXml = @"<all>
  <pip id=""needSkill""><n>Required skill @1-@2</n></pip>
  <pip id=""created""><n>Weapon @1 created</n></pip>
  <pip id=""created2""><n>Item @1 created. You have total - @2</n></pip>
  <pip id=""created3""><n>@1 created</n></pip>
  <pip id=""created4""><n>Augmentation @1 installed</n></pip>
  <pip id=""repairWeapon""><n>@1 repaired (condition @2%)</n></pip>
  <eff id=""repair""><n>Repair</n></eff>
  <item id=""p10""><n>10 mm round</n></item>
  <item id=""synth""><n>Synthetic implant</n></item>
  <weapon id=""w9""><n>Test gun</n></weapon>
</all>";

        private static PipTextTable Inline() => PipTextTable.Parse(InlineXml);

        private static PipTextTable Shipped
        {
            get
            {
                string path = Path.Combine(SourceLint.ProjectRoot(),
                    "Assets", "_PFE", "Data", "Resources", "Localisation", "text_en.xml");
                Assert.That(File.Exists(path), Is.True, "Missing localisation document: " + path);
                return PipTextTable.Parse(File.ReadAllText(path));
            }
        }

        [Test]
        public void NeedSkill_UsesTheEffTable_NotWeaponProbe()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.NotEnoughSkill, "needSkill", "repair", "3");

            string message = PipPageWorkView.FormatMessage(Inline(), result, "Clicked row");

            Assert.That(message, Is.EqualTo("Required skill Repair-3"));
            Assert.That(message, Does.Not.Contain("*weapon_"));
            Assert.That(message, Does.Not.Contain("*eff_"));
        }

        [Test]
        public void NeedSkill_ShippedTableResolvesRepairSkill()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.NotEnoughSkill, "needSkill", "repair", "3");

            Assert.That(PipPageWorkView.FormatMessage(Shipped, result, "Ignored"),
                Is.EqualTo("Required skill Repair-3"));
        }

        [Test]
        public void Created2_ResolvesItemOutput_WithoutWeaponMarker()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.Created, "created2", "p10", "4");

            string message = PipPageWorkView.FormatMessage(Inline(), result, string.Empty);

            Assert.That(message, Is.EqualTo("Item 10 mm round created. You have total - 4"));
            Assert.That(message, Does.Not.Contain("*weapon_"));
        }

        [Test]
        public void Created2_PrefersTheResolvedRowName()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.Created, "created2", "p10", "4");

            Assert.That(PipPageWorkView.FormatMessage(Inline(), result, "10 mm round"),
                Is.EqualTo("Item 10 mm round created. You have total - 4"));
        }

        [Test]
        public void Created2_ResolvesWeaponOutput()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.Created, "created2", "w9", "1");

            Assert.That(PipPageWorkView.FormatMessage(Inline(), result, string.Empty),
                Is.EqualTo("Item Test gun created. You have total - 1"));
        }

        [Test]
        public void Created4_UsesTheItemName()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.Created, "created4", "synth", string.Empty);

            Assert.That(PipPageWorkView.FormatMessage(Inline(), result, string.Empty),
                Is.EqualTo("Augmentation Synthetic implant installed"));
        }

        [Test]
        public void MissingSkillKey_FallsBackToTheId_NotAMarker()
        {
            WorkbenchResult result = WorkbenchResult.Of(WorkbenchVerb.NotEnoughSkill, "needSkill", "nosuch", "2");

            string message = PipPageWorkView.FormatMessage(Inline(), result, string.Empty);

            Assert.That(message, Is.EqualTo("Required skill nosuch-2"));
            Assert.That(message, Does.Not.Contain("*"));
            Assert.That(PipPageWorkView.ResolveSkillName(Inline(), "nosuch"), Is.EqualTo("nosuch"));
        }
    }
}
