using System.IO;
using NUnit.Framework;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;
using PFE.UI.PipBuck.Pages;

namespace PFE.Tests.EditMode.Systems.Units
{
    [TestFixture]
    public class UnitDisplayNameTests
    {
        private static PipTextTable _english;
        private static PipTextTable _russian;

        private static PipTextTable LoadShipped(string file)
        {
            string path = Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets", "_PFE", "Data", "Resources", "Localisation", file);
            Assert.That(File.Exists(path), Is.True, "Missing localisation document: " + path);
            return PipTextTable.Parse(File.ReadAllText(path));
        }

        private static PipTextTable English => _english ?? (_english = LoadShipped("text_en.xml"));
        private static PipTextTable Russian => _russian ?? (_russian = LoadShipped("text_ru.xml"));

        [Test]
        public void UnitNames_ResolveThroughTheUnitTable()
        {
            Assert.That(UnitController.ResolveUnitName(English, "raider", false), Is.EqualTo("Raiders"));
            Assert.That(UnitController.ResolveUnitName(English, "ant1", false), Is.EqualTo("Worker ant"));
            Assert.That(UnitController.ResolveUnitName(English, "alicorn", false), Is.EqualTo("Alicorns"));
            Assert.That(UnitController.ResolveUnitName(English, "madfox", false), Is.EqualTo("Mad Fox"));
            Assert.That(UnitController.ResolveUnitName(English, "lucerne", false), Is.EqualTo("Lucerne"));
        }

        [Test]
        public void UnitNames_MissingKeyUsesMarker_UnlessRawFallbackIsRequested()
        {
            Assert.That(UnitController.ResolveUnitName(English, "ant", false), Is.EqualTo("*unit_ant"));
            Assert.That(UnitController.ResolveUnitName(English, "ant", true), Is.EqualTo("ant"));
            Assert.That(UnitController.ResolveUnitName(English, "Pooptooth", true), Is.EqualTo("Pooptooth"));
        }

        [Test]
        public void UnitNames_FollowLanguageSelection()
        {
            Assert.That(UnitController.ResolveUnitName(English, "raider", false), Is.EqualTo("Raiders"));
            Assert.That(UnitController.ResolveUnitName(Russian, "raider", false), Is.EqualTo("Рейдеры"));
        }

        [Test]
        public void NpcNames_UseAliasThenId_AndResolveThroughUnitTable()
        {
            Assert.That(UnitNPCController.ResolveDisplayName(string.Empty, "askari", English), Is.EqualTo("Askari"));
            Assert.That(UnitNPCController.ResolveDisplayName("askari", "askari2", English), Is.EqualTo("Askari"));
            Assert.That(UnitNPCController.ResolveDisplayName(string.Empty, "vendor_bar", English), Is.EqualTo("Daiquiri"));
            Assert.That(UnitNPCController.ResolveDisplayName(string.Empty, "calam2", English), Is.EqualTo("Calamity"));
            Assert.That(UnitNPCController.ResolveDisplayName(string.Empty, "vendor_random", English),
                Is.EqualTo("*unit_vendor_random"));
            Assert.That(UnitNPCController.ResolveDisplayName(string.Empty, "askari", null), Is.EqualTo("askari"));
        }

        [Test]
        public void TrapNames_ResolveThroughUnitTable_NotBakedDisplayName()
        {
            Assert.That(TrapController.ResolveDisplayName("mtrap", "Капкан", English), Is.EqualTo("Trap"));
            Assert.That(TrapController.ResolveDisplayName("spikes", "Шипы", English), Is.EqualTo("*unit_spikes"));
            Assert.That(TrapController.ResolveDisplayName("mtrap", "Капкан", null), Is.EqualTo("Капкан"));
        }

        [Test]
        public void MineNames_ResolveThroughWeaponTable()
        {
            Assert.That(MineObject.ResolveDisplayName(English, "mine", null, "MineObject"),
                Is.EqualTo("Fragmentation mine"));
            Assert.That(MineObject.ResolveDisplayName(English, "hmine", null, "MineObject"),
                Is.EqualTo("Hoofmade mine"));
            Assert.That(MineObject.ResolveDisplayName(English, "plamine", null, "MineObject"),
                Is.EqualTo("Plasma mine"));
            Assert.That(MineObject.ResolveDisplayName(English, "impmine", null, "MineObject"),
                Is.EqualTo("Impulse mine"));
            Assert.That(MineObject.ResolveDisplayName(English, "zebmine", null, "MineObject"),
                Is.EqualTo("Zebra`s mine"));
            Assert.That(MineObject.ResolveDisplayName(English, "balemine", null, "MineObject"),
                Is.EqualTo("Balefire mine"));
        }

        [Test]
        public void MineNames_KeepExplicitOverride_AndFallbackWhenNoWeaponId()
        {
            Assert.That(MineObject.ResolveDisplayName(English, "mine", "Explicit", "MineObject"),
                Is.EqualTo("Explicit"));
            Assert.That(MineObject.ResolveDisplayName(English, null, null, "MineObject"),
                Is.EqualTo("MineObject"));
            Assert.That(MineObject.ResolveDisplayName(English, "mine", null, "MineObject"),
                Is.EqualTo("Fragmentation mine"));
        }

        [Test]
        public void LandLabels_UseTheMapTable_NotGeneratedLandName()
        {
            foreach (string land in new[]
                     {
                         "begin", "art", "garages", "grave"
                     })
            {
                Assert.That(PipPageMainMenuView.ResolveLandLabel(English, land), Is.Not.EqualTo(land));
            }

            Assert.That(PipPageMainMenuView.ResolveLandLabel(English, "begin"),
                Is.EqualTo("Technical tunnels"));
            Assert.That(PipPageMainMenuView.ResolveLandLabel(English, "art"), Is.EqualTo("Fort Rocks"));
            Assert.That(PipPageMainMenuView.ResolveLandLabel(English, "garages"), Is.EqualTo("Hankey Garages"));
            Assert.That(PipPageMainMenuView.ResolveLandLabel(English, "grave"), Is.EqualTo("Somewhere near Stable Pi"));
            Assert.That(PipPageMainMenuView.ResolveLandLabel(Russian, "begin"), Is.EqualTo("Технические тоннели"));
            Assert.That(PipPageMainMenuView.ResolveLandLabel(English, "prob"), Is.EqualTo("*map_prob"));
        }
    }
}
