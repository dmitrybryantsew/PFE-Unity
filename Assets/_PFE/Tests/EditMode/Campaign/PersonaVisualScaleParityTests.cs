using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Campaign
{
    /// <summary>
    /// Pins the persona scale that turns the exported <c>osn</c> child frames (228x323 etc.) into the
    /// Oracle's rendered trader size (72x102 etc.). A missing scale is the reported "traders several
    /// times larger in land maps" bug; this is the cheap tripwire on the shipped assets.
    /// </summary>
    [TestFixture]
    public sealed class PersonaVisualScaleParityTests
    {
        private static readonly (string asset, string npcId, string visualId, string folder, int drawnHeight)[] Traders =
        {
            ("vendor_random.asset", "vendor_random", "Vendor", "visualVendor", 102),
            ("vendor_medic.asset", "vendor_medic", "Doctor", "visualDoctor", 100),
            ("vendor_armor.asset", "vendor_armor", "VendorArmor", "visualVendorArmor", 106),
            ("vendor_weapon.asset", "vendor_weapon", "VendorWeapon", "visualVendorWeapon", 106),
        };

        private static string ReadField(string text, string name)
        {
            Match match = Regex.Match(text, @"(?m)^\s*" + Regex.Escape(name) + @":\s*([^\r\n]+?)\s*$");
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }

        private static int PngHeight(string path)
        {
            byte[] header = new byte[24];
            using (FileStream stream = File.OpenRead(path))
            {
                int read = stream.Read(header, 0, header.Length);
                Assert.AreEqual(24, read, "PNG header truncated: " + path);
            }

            Assert.AreEqual(0x89, header[0], "Not a PNG: " + path);
            Assert.AreEqual((byte)'P', header[1]);
            Assert.AreEqual((byte)'N', header[2]);
            Assert.AreEqual((byte)'G', header[3]);

            return (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
        }

        [Test]
        public void TraderPersonas_CarryScaleThatMatchesTheOracleRenderedHeight()
        {
            string root = SourceLint.ProjectRoot();
            string npcDir = Path.Combine(root, "Assets", "_PFE", "Data", "Resources", "Campaign", "NPCs");
            string artDir = Path.Combine(root, "Assets", "_PFE", "Art", "Units", "Visuals");

            foreach ((string asset, string npcId, string visualId, string folder, int drawnHeight) in Traders)
            {
                string assetPath = Path.Combine(npcDir, asset);
                Assert.IsTrue(File.Exists(assetPath), "Missing persona asset: " + assetPath);
                string text = File.ReadAllText(assetPath);

                Assert.AreEqual(npcId, ReadField(text, "npcId"), asset + " npcId");
                Assert.AreEqual(visualId, ReadField(text, "visualId"), asset + " visualId");

                float scaleX = float.Parse(ReadField(text, "visualScaleX"),
                    CultureInfo.InvariantCulture);
                float scaleY = float.Parse(ReadField(text, "visualScaleY"),
                    CultureInfo.InvariantCulture);

                Assert.Less(Math.Abs(scaleX), 0.5f, asset + " visualScaleX must shrink the osn frames");
                Assert.Less(Math.Abs(scaleY), 0.5f, asset + " visualScaleY must shrink the osn frames");

                string pngPath = Path.Combine(artDir, folder, "f001.png");
                Assert.IsTrue(File.Exists(pngPath), "Missing frame: " + pngPath);
                int pngHeight = PngHeight(pngPath);
                float drawn = pngHeight * Math.Abs(scaleY);

                Assert.That(drawn, Is.EqualTo(drawnHeight).Within(drawnHeight * 0.1f),
                    $"{asset}: {pngHeight}px * {Math.Abs(scaleY)} must draw at the Oracle's {drawnHeight}px.");
            }
        }
    }
}
