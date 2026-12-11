using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace PFE.Tests.Editor.RPG
{
    /// <summary>
    /// The <b>offline</b> half of the perk-coverage guard: every statId a perk authors must have a
    /// <c>case</c> label in <c>CharacterStats.ApplyNamedStat</c>.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this exists next to <c>PerkEffectCoverageTests</c>.</b> That fixture is the real
    /// proof — it applies every modifier to a live <c>CharacterStats</c> and reads the unmapped set —
    /// but it cannot run outside Unity: the perk table is a <c>ScriptableObject</c> behind
    /// <c>Resources.Load</c> and <c>CharacterStats</c> is a <c>MonoBehaviour</c>, both ECalls. So the
    /// strongest guard the project has for this bug class was <b>editor-only</b>, which is how the
    /// twelve-id gap survived for the life of the port: it only showed up when somebody opened Unity
    /// and looked.</para>
    ///
    /// <para><b>This one is a text read.</b> It parses the shipped <c>AllData.txt</c> for perk
    /// <c>&lt;sk&gt;</c> ids and the shipped <c>CharacterStats.cs</c> for <c>case "…":</c> labels. No
    /// engine, no asset database, no scene — so it runs in seconds in the offline wall and on every
    /// change. It proves a weaker claim than the runtime fixture (that the label exists, not that the
    /// assignment lands) and it proves it everywhere, which is the right trade: the pair covers both
    /// halves and neither alone is enough.</para>
    ///
    /// <para><b>The three exclusions are the oracle's own dispatch, not conveniences.</b>
    /// <c>Pers.setSkillParam</c> (<c>Pers.as:1509-1572</c>) branches on <c>tip</c> before the id:
    /// <c>tip='weap'</c> writes <c>weaponSkills[id]</c>, <c>tip='res'</c> writes
    /// <c>gg.vulner[id]</c>, and everything else falls through to the id dispatch. The port mirrors
    /// that with the <c>tip == "weap"</c> / <c>tip == "res"</c> branches ahead of the <c>switch</c>,
    /// so an id carried by those two tips never needs a <c>case</c>. The third exclusion is the
    /// weapon-perk family, which the <c>default</c> arm stores through
    /// <c>IsWeaponPerkStatId</c> — a prefix-exact match on the ten families × ten suffixes.</para>
    /// </remarks>
    [TestFixture]
    public class PerkStatIdCoverageTests
    {
        /// <summary><c>AllData.as</c> has 84 <c>&lt;perk&gt;</c> rows; the port ships the same table.</summary>
        private const int ShippedPerkCount = 84;

        /// <summary>
        /// The ids that had <b>no</b> <c>case</c> before this change set — twelve perk payloads plus
        /// <c>activateTrap</c>, which the sweep found afterwards and which is the only one of the
        /// thirteen whose destination AS3 writes through <c>gg</c> rather than <c>Pers</c>.
        /// </summary>
        private static readonly string[] TheThirteen =
        {
            "bigGunsSlow", "drotMult", "grenader", "explRadMult", "sapper", "autoExpl",
            "bitsMult", "barahlo", "armorVulner", "metaMult", "himTimeMult", "himBadMult",
            "activateTrap",
        };

        private static readonly Regex PerkBlock =
            new Regex(@"<perk\b[^>]*>(.*?)</perk>", RegexOptions.Singleline);

        private static readonly Regex SkTag = new Regex(@"<sk\b([^>]*)/?>");

        private static readonly Regex IdAttr = new Regex(@"\bid='([^']*)'");
        private static readonly Regex TipAttr = new Regex(@"\btip='([^']*)'");

        private static readonly Regex CaseLabel = new Regex(@"case ""([^""]+)"":");

        private static readonly Regex WeaponPerkIds =
            new Regex(@"WeaponPerkIds\s*=\s*\{(.*?)\}", RegexOptions.Singleline);

        private static readonly Regex WeaponPerkSuffixes =
            new Regex(@"WeaponPerkSuffixes\s*=\s*\{(.*?)\}", RegexOptions.Singleline);

        private static readonly Regex Quoted = new Regex(@"""([^""]+)""");

        private string _allData;
        private string _statsSource;

        [SetUp]
        public void SetUp()
        {
            string root = ProjectRoot();
            _allData = ReadIfPresent(root, "Assets/_PFE/Data/Resources/Loot/AllData.txt");
            _statsSource = ReadIfPresent(root, "Assets/_PFE/Systems/RPG/CharacterStats.cs");

            Assert.IsNotNull(_allData,
                "Assets/_PFE/Data/Resources/Loot/AllData.txt must be readable — it is the table the " +
                "whole port is transcribed from, and without it this lint would pass vacuously.");
            Assert.IsNotNull(_statsSource,
                "Assets/_PFE/Systems/RPG/CharacterStats.cs must be readable — it is where " +
                "ApplyNamedStat's destinations live.");
        }

        /// <summary>
        /// <b>The guard.</b> No perk may author a statId that <c>ApplyNamedStat</c> would drop.
        /// </summary>
        [Test]
        public void EveryPerkAuthoredStatId_HasACaseInApplyNamedStat()
        {
            HashSet<string> cases = CollectCaseLabels(_statsSource);
            Assert.Greater(cases.Count, 100,
                "A case scrape that finds a handful of labels is a broken regex, not a clean tree — " +
                "ApplyNamedStat has well over a hundred destinations.");

            List<(string Id, string Tip)> authored = CollectPerkStatIds(_allData);

            Assert.Greater(authored.Count, 100,
                "A sweep that finds almost no perk statIds is reading the wrong file or the wrong " +
                "element, and would pass whatever the code did.");

            HashSet<string> families = WeaponFamilies(_statsSource);
            HashSet<string> suffixes = WeaponSuffixes(_statsSource);
            Assert.IsNotEmpty(families, "WeaponPerkIds must be readable from the source.");
            Assert.IsNotEmpty(suffixes, "WeaponPerkSuffixes must be readable from the source.");

            var unmapped = new List<string>();
            foreach ((string id, string tip) in authored)
            {
                if (cases.Contains(id)) continue;

                // `tip='weap'` / `tip='res'` are handled ahead of the switch, by design.
                if (tip == "weap" || tip == "res") continue;

                // The weapon-perk family is stored by the default arm, not by a case.
                if (IsWeaponPerkStatId(id, families, suffixes)) continue;

                if (!unmapped.Contains(id)) unmapped.Add(id);
            }

            CollectionAssert.IsEmpty(unmapped,
                "These statIds are authored on a perk and have no destination in " +
                "CharacterStats.ApplyNamedStat, so that part of the perk does nothing: " +
                string.Join(", ", unmapped.OrderBy(u => u)) +
                ". Add a case (and a consumer), or drop the id from AllData.as.");
        }

        /// <summary>
        /// The positive control: the thirteen ids are in the case set, so an empty <c>unmapped</c> above
        /// is a real pass rather than a sweep that read nothing. Also the regression pin for the exact
        /// bug this change set fixed.
        /// </summary>
        [Test]
        public void TheThirteenPreviouslyUnmappedIds_NowHaveCases()
        {
            HashSet<string> cases = CollectCaseLabels(_statsSource);

            var missing = TheThirteen.Where(id => !cases.Contains(id)).ToList();
            CollectionAssert.IsEmpty(missing,
                "These ids had no destination before this change set and must keep one: " +
                string.Join(", ", missing));
        }

        /// <summary>
        /// The negative control. A fabricated id must be absent from the case set, or
        /// <see cref="CollectCaseLabels"/> is matching something other than the labels and the guard
        /// above cannot fail.
        /// </summary>
        [Test]
        public void AnInventedStatId_IsNotInTheCaseSet()
        {
            HashSet<string> cases = CollectCaseLabels(_statsSource);

            CollectionAssert.DoesNotContain(cases.ToList(), "no_such_stat_anywhere",
                "the extractor must not invent labels.");
            CollectionAssert.DoesNotContain(cases.ToList(), "bigGunsSlowTypo",
                "…and a near-miss of a real id must not match it either.");
        }

        /// <summary>
        /// The table is the one the sweep is supposed to read: 84 perks, and the ids below are the
        /// perks that carry the thirteen. A content edit that renamed a perk would otherwise quietly
        /// take its statId out of the sweep's reach.
        /// </summary>
        [Test]
        public void TheShippedTable_StillHasEveryPerkTheThirteenComeFrom()
        {
            MatchCollection perks = PerkBlock.Matches(_allData);
            Assert.AreEqual(ShippedPerkCount, perks.Count,
                "AllData.txt must carry the 84 <perk> rows the port was built against.");

            string[] carriers =
            {
                "bigsize", "grenader", "zona", "sapper", "friendly", "fortune",
                "sparepart", "durable", "metabol", "longtime", "fightstim", "lightstep",
            };

            foreach (string perkId in carriers)
                StringAssert.Contains($"id='{perkId}'", _allData,
                    $"'{perkId}' is one of the perks that carries one of the thirteen ids; if it is " +
                    "gone, the coverage claim above is about a smaller table than the one shipped.");
        }

        /// <summary>
        /// <c>dam_zombie</c>'s only door is the <c>diary</c> item's <c>@perk</c> grant, and this pins the
        /// two content facts that make that true.
        /// </summary>
        /// <remarks>
        /// <para><b>The bug.</b> <c>dam_zombie</c> is not player-selectable (it is a damage multiplier
        /// against zombies, authored for the <c>&lt;perk&gt;</c> table's completeness), so the picker can
        /// never offer it. Its one grant path is a note: <c>diary</c> is the <b>only</b> row in the whole
        /// table carrying both <c>text</c> and <c>perk</c>
        /// (<c>&lt;item id='diary' tip='note' us='1' text='diaryText' perk='dam_zombie'/&gt;</c>,
        /// <c>AllData.as:4269</c>). The port's <c>Reading</c> branch logged the text and returned before
        /// looking at <c>@perk</c>, so the perk was defined, registered, addressable by id and
        /// <b>unobtainable in play</b>.</para>
        ///
        /// <para><b>What this asserts and what it cannot.</b> It proves the content precondition — the
        /// row exists, it is the only one of its kind, and the perk it grants is unselectable — which is
        /// what makes the <c>Reading</c> branch the perk's only door. It does not prove that
        /// <c>UseItem("diary")</c> actually grants it; that needs a live <c>GameInventory</c> and is
        /// owner-verified in Unity. The pair is the honest split.</para>
        /// </remarks>
        [Test]
        public void TheDiary_IsTheOnlyTextRowThatGrantsAPerk_AndThatPerkIsUnselectable()
        {
            // Every <item> row that carries both `text` and `perk`.
            var textAndPerk = new List<(string Id, string Perk)>();
            foreach (Match item in Regex.Matches(_allData, @"<item\b([^>]*)/?>"))
            {
                string attrs = item.Groups[1].Value;
                Match text = Regex.Match(attrs, @"\btext='([^']*)'");
                Match perk = Regex.Match(attrs, @"\bperk='([^']*)'");
                if (!text.Success || !perk.Success) continue;
                Match id = Regex.Match(attrs, @"\bid='([^']*)'");
                textAndPerk.Add((id.Success ? id.Groups[1].Value : "?", perk.Groups[1].Value));
            }

            Assert.AreEqual(1, textAndPerk.Count,
                "Exactly one row may carry both `text` and `perk`; the Reading branch's `@perk` grant " +
                "exists for that row. Found: " + string.Join(", ", textAndPerk.Select(t => t.Id)));

            Assert.AreEqual("diary", textAndPerk[0].Id);
            Assert.AreEqual("dam_zombie", textAndPerk[0].Perk,
                "if the diary's grant target changed, the perk it used to grant may now be unreachable.");

            // …and the perk really is one the picker cannot offer, which is why the note matters.
            string perkPath = Path.Combine(ProjectRoot(),
                "Assets/_PFE/Data/Resources/RPG/Perks/dam_zombie.asset");
            Assert.IsTrue(File.Exists(perkPath), "the dam_zombie asset must exist");
            StringAssert.Contains("isPlayerSelectable: 0", File.ReadAllText(perkPath),
                "dam_zombie must stay unselectable — if it became selectable, the picker would offer a " +
                "damage-multiplier perk, and the diary's grant would stop being its only door.");
        }

        // ── Readers ───────────────────────────────────────────────────────────────────────────────

        private static HashSet<string> CollectCaseLabels(string source)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in CaseLabel.Matches(source)) set.Add(m.Groups[1].Value);
            return set;
        }

        private static List<(string Id, string Tip)> CollectPerkStatIds(string allData)
        {
            var list = new List<(string, string)>();
            foreach (Match perk in PerkBlock.Matches(allData))
            {
                foreach (Match sk in SkTag.Matches(perk.Groups[1].Value))
                {
                    Match id = IdAttr.Match(sk.Groups[1].Value);
                    if (!id.Success || id.Groups[1].Value.Length == 0) continue;

                    Match tip = TipAttr.Match(sk.Groups[1].Value);
                    list.Add((id.Groups[1].Value, tip.Success ? tip.Groups[1].Value : string.Empty));
                }
            }
            return list;
        }

        private static HashSet<string> WeaponFamilies(string source) => QuotedSet(WeaponPerkIds, source);

        private static HashSet<string> WeaponSuffixes(string source) => QuotedSet(WeaponPerkSuffixes, source);

        private static HashSet<string> QuotedSet(Regex block, string source)
        {
            Match m = block.Match(source);
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (!m.Success) return set;
            foreach (Match q in Quoted.Matches(m.Groups[1].Value)) set.Add(q.Groups[1].Value);
            return set;
        }

        /// <summary>
        /// The mirror of <c>CharacterStats.IsWeaponPerkStatId</c>: prefix-exact on a family and the
        /// remainder must be one of the suffixes. A suffix-only test would swallow <c>owlDam</c>,
        /// <c>petDam</c> and <c>teleSpeed</c>, which are real AllData ids with their own cases.
        /// </summary>
        private static bool IsWeaponPerkStatId(string statId, HashSet<string> families, HashSet<string> suffixes)
        {
            foreach (string family in families)
            {
                if (statId.Length <= family.Length) continue;
                if (!statId.StartsWith(family, StringComparison.Ordinal)) continue;
                if (suffixes.Contains(statId.Substring(family.Length))) return true;
            }
            return false;
        }

        /// <summary>
        /// The project root, found by walking up from the working directory — which is the project root
        /// in both venues (Unity's EditMode runner and the offline wall) — then from the assembly's own
        /// directory as a second chance.
        /// </summary>
        /// <remarks>
        /// <para><b>No <c>Application.dataPath</c>.</b> That is the usual way to find a Unity project
        /// root and it is an ECall, so a fixture that used it could not run offline at all — which is
        /// the exact limitation this file exists to remove. Walking up from
        /// <see cref="Directory.GetCurrentDirectory"/> is pure .NET and correct in both venues, so the
        /// ECall is avoided rather than isolated and caught.</para>
        /// </remarks>
        private static string ProjectRoot()
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppDomain.CurrentDomain.BaseDirectory })
            {
                if (string.IsNullOrEmpty(start)) continue;

                DirectoryInfo dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, "Assets", "_PFE"))) return dir.FullName;
                    dir = dir.Parent;
                }
            }

            return Directory.GetCurrentDirectory();
        }

        private static string ReadIfPresent(string root, string relative)
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
    }
}
