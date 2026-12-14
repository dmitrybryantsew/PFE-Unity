using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Campaign
{
    /// <summary>
    /// Guards the room <c>type</c> import for <c>rooms_pi</c> — the collection the campaign's ending
    /// lives in.
    ///
    /// <para><b>The defect these pin.</b> <c>AS3ToUnityConverter.GetRoomType</c> returned <c>"pass"</c>
    /// for a room whose AS3 <c>&lt;options&gt;</c> carried no <c>tip</c> attribute. AS3's
    /// <c>newTipLoc</c> compares <c>room.tip == tip</c> against <c>undefined</c>, which matches nothing —
    /// so an untipped room is <i>ordinary random fill</i>, never a tip room. Labelling 25 of
    /// <c>rooms_pi</c>'s 46 rooms <c>pass</c> meant <c>newTipLoc("pass")</c> picked the one real
    /// <c>конец</c> room 1 time in 26, and it put those 25 in <c>RoomGenerator.SpecialRoomTypes</c>,
    /// which excluded them from random fill as well. The Alicorn Armor sequence, the professor's death
    /// and the last stand are all behind that room, so the ending was effectively unreachable.</para>
    ///
    /// <para><b>Why a lint and not a behaviour test.</b> Choosing a template needs a live
    /// <c>RoomGenerator</c> and a <c>RoomTemplate</c> asset; outside the editor that is an
    /// <c>SecurityException</c> before the first assertion. These read the shipped YAML directly, so
    /// they run in the offline harness as well as in Unity.</para>
    ///
    /// <para><b>Scope.</b> <c>rooms_pi</c> only, deliberately. The same contradiction
    /// (<c>type</c> in <c>Room.nornd</c> while <c>allowRandom</c> is true) exists in roughly 490 other
    /// room assets, but for the SWF-derived collections <c>allowRandom</c> may be the type's default
    /// rather than a value derived from an absent tip, so repairing those needs its own audit against
    /// each collection's source. <c>rooms_pi</c> is the one collection that can be checked against a
    /// readable oracle (<c>RoomsPi.as</c> has exactly one <c>tip="pass"</c> room) and it is the one the
    /// ending needs.</para>
    /// </summary>
    public class RoomTypeImportLintTests
    {
        /// <summary>AS3 <c>Room.nornd</c> (<c>Room.as:6</c>) — tips that force <c>rnd = false</c>.</summary>
        private static readonly HashSet<string> Nornd =
            new HashSet<string>(System.StringComparer.Ordinal)
            {
                "beg0", "back", "roof", "pass", "passroof", "roofpass", "vert", "surf"
            };

        private const string PiRooms = "Data/Resources/Rooms/rooms_pi";

        private static string ReadAsset(string fileName) =>
            File.ReadAllText(Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", PiRooms, fileName));

        private static string Field(string yaml, string field)
        {
            Match m = Regex.Match(yaml, "^  " + field + ": (.*)$", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        /// <summary>Every asset in <c>rooms_pi</c>, as (fileName, type, allowRandom).</summary>
        private static List<(string File, string Type, bool AllowRandom)> PiRoomRows()
        {
            string dir = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", PiRooms);
            var rows = new List<(string, string, bool)>();
            foreach (string path in Directory.GetFiles(dir, "*.asset"))
            {
                string yaml = File.ReadAllText(path);
                string type = Field(yaml, "type") ?? string.Empty;
                string allow = Field(yaml, "allowRandom");
                rows.Add((Path.GetFileName(path), type, allow == "1"));
            }
            return rows;
        }

        [Test]
        public void RoomsPi_HasExactlyOnePassRoom_AndItIsTheEndRoom()
        {
            var passRooms = new List<string>();
            foreach ((string file, string type, bool _) in PiRoomRows())
            {
                if (type == "pass") passRooms.Add(file);
            }

            Assert.That(passRooms, Is.EquivalentTo(new[] { "конец.asset" }),
                "RoomsPi.as declares exactly one `tip=\"pass\"` room (конец, RoomsPi.as:3810-3909). " +
                "Any other `pass` room in this collection is an untipped room that the importer " +
                "mis-labelled, and each one dilutes `newTipLoc(\"pass\")` — which is how the endgame " +
                "room came to be picked 1 time in 26.");
        }

        [Test]
        public void RoomsPi_NoNorndTypeIsAlsoRandomlySelectable()
        {
            // AS3 Room.as:69-75 — a nornd tip sets rnd = false unconditionally, so `type in nornd`
            // together with `allowRandom` is not a state the oracle can produce. It is the fingerprint
            // of the `"pass"` fallback: the type came from the fallback, while allowRandom came from
            // the (absent) tip.
            foreach ((string file, string type, bool allowRandom) in PiRoomRows())
            {
                if (!Nornd.Contains(type)) continue;

                Assert.IsFalse(allowRandom,
                    $"'{file}' is type '{type}' but allowRandom is true. AS3 Room.as:69-75 forces " +
                    "rnd = false for every nornd tip, so this pair cannot come from a faithful import.");
            }
        }

        [Test]
        public void RoomsPi_EveryUntippedRoomIsRandomFill()
        {
            // The positive half of the same rule: the rooms the repair emptied must be selectable
            // randomly, or the land loses 25 rooms and the fix has traded one bug for another.
            int emptyAndRandom = 0;
            foreach ((string _, string type, bool allowRandom) in PiRoomRows())
            {
                if (type.Length == 0 && allowRandom) emptyAndRandom++;
            }

            Assert.That(emptyAndRandom, Is.EqualTo(25),
                "rooms_pi's 25 untipped rooms must be random fill (type empty, allowRandom true).");
        }

        [Test]
        public void TheImporter_NoLongerDefaultsAnAbsentTipToPass()
        {
            // Read RAW, not stripped: the stripper blanks string literals, and the whole point here is
            // the literal. The body is extracted by signature, so the `"pass"` mentions in the method's
            // own doc comment cannot satisfy or defeat this.
            string source = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Systems", "Map", "DataMigration",
                "AS3ToUnityConverter.cs"));

            string body = SourceLint.MethodBody(source, "private string GetRoomType(AS3RoomData room)");

            Assert.That(body, Does.Not.Contain("return \"pass\";"),
                "GetRoomType must not fall back to \"pass\" — AS3 `undefined` matches no tip, and a " +
                "`pass` fallback turns every untipped room into a candidate for newTipLoc(\"pass\").");

            Assert.That(body, Does.Contain("return string.Empty;"),
                "GetRoomType's final fallback must be the empty tip.");
        }
    }
}
