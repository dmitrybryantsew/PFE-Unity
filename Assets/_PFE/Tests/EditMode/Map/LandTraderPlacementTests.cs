using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Map
{
    /// <summary>
    /// Pins the authored land/town trader placements that carry no <c>npc=</c> attribute. The converter
    /// must keep reproducing the AS3 rooms exactly; the runtime handles them through the unit-id
    /// fallback (<c>UnitNPC.as:94-96, 146-155</c>), so an importer that drops them or invents <c>npc=</c>
    /// values fails here.
    /// </summary>
    [TestFixture]
    public sealed class LandTraderPlacementTests
    {
        // The 19 known no-persona placements in rooms_mane / rooms_plant / rooms_stable, keyed
        // "relative/path.asset|code" exactly as the converted room assets carry them.
        private static readonly HashSet<string> KnownNoPersonaTraders = new HashSet<string>(StringComparer.Ordinal)
        {
            "rooms_mane/ко.госпиталь.asset|LtHowhUb77BiX39P",
            "rooms_mane/ко.камеры.asset|ts24eS9pBGLsDCui",
            "rooms_mane/ко.касса.asset|MNkHJOYKHCiGkrMB",
            "rooms_mane/кр.леса.asset|HUVZ4Z6TV7w3KY8L",
            "rooms_plant/базар.asset|P70FlVDfI9WxRNYz",
            "rooms_plant/медблок.asset|M5YNRSyvCHHUyiL2",
            "rooms_plant/медик.asset|H4kBhGDZHc23rHHo",
            "rooms_plant/медик.asset|vgMFYF2AP1HjbFo6",
            "rooms_plant/склад1.asset|Cvy6Ua6crKOnhduG",
            "rooms_plant/цех1.asset|ViEacX9fC9m2VGC8",
            "rooms_plant/цех3.asset|a8ukP7RqleApVOIC",
            "rooms_plant/цех3.asset|iA5jg2cEOfsegBnh",
            "rooms_plant/ячейки.asset|VhkZDojbEFT8F7c6",
            "rooms_stable/камеры_старт.asset|MhPQ99VjQptctx5x",
            "rooms_stable/мед.блок.asset|W5KCfDFHQh7ADIbj",
            "rooms_stable/пещера2.asset|WWL7HWd8f3T8sDiY",
            "rooms_stable/помещения3_1.asset|WTI5diAJ7iBZfm0J",
            "rooms_stable/помещения5_1.asset|RD1AQgSJ5cKhqk0F",
            "rooms_stable/служ.пом.5_1.asset|HU2uChMdkKz3QKqz",
        };

        [Test]
        public void RoomAssets_HaveExactlyTheKnownNoPersonaLandTraders()
        {
            string roomsDir = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data",
                "Resources", "Rooms");
            Assert.IsTrue(Directory.Exists(roomsDir), "Rooms resource folder moved: " + roomsDir);

            int totalTraders = 0;
            var missing = new HashSet<string>(StringComparer.Ordinal);

            foreach (string file in Directory.GetFiles(roomsDir, "*.asset", SearchOption.AllDirectories))
            {
                string[] lines = File.ReadAllLines(file);
                string relative = file.Substring(roomsDir.Length).TrimStart(Path.DirectorySeparatorChar)
                    .Replace(Path.DirectorySeparatorChar, '/');

                for (int i = 0; i < lines.Length; i++)
                {
                    if (!string.Equals(lines[i].Trim(), "- type: unit", StringComparison.Ordinal)) continue;

                    string id = null;
                    bool hasNpc = false;
                    string code = string.Empty;

                    int j = i + 1;
                    for (; j < lines.Length; j++)
                    {
                        string trimmed = lines[j].Trim();
                        if (lines[j].StartsWith("  - ", StringComparison.Ordinal)) break;
                        if (lines[j].Length > 0 && !lines[j].StartsWith(" ", StringComparison.Ordinal)) break;

                        if (trimmed.StartsWith("id:", StringComparison.Ordinal))
                        {
                            id = trimmed.Substring(3).Trim();
                        }
                        else if (trimmed.StartsWith("code:", StringComparison.Ordinal))
                        {
                            code = trimmed.Substring(5).Trim();
                        }
                        else if (trimmed.StartsWith("- key: npc", StringComparison.Ordinal))
                        {
                            hasNpc = true;
                        }
                    }

                    if (id != "vendor" && id != "doctor") continue;

                    totalTraders++;
                    if (!hasNpc)
                    {
                        missing.Add(relative + "|" + code);
                    }

                    i = j - 1;
                }
            }

            Assert.AreEqual(32, totalTraders,
                "The room assets must still contain all 32 authored vendor/doctor placements.");
            CollectionAssert.AreEquivalent(KnownNoPersonaTraders, missing,
                "The set of no-persona land traders changed. Update this list deliberately if the data changed.");
        }
    }
}
