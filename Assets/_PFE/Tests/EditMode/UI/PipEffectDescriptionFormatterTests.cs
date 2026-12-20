using System.Collections.Generic;
using NUnit.Framework;
using PFE.Systems.RPG.Data;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins <see cref="PipEffectDescriptionFormatter"/> — the extracted body of
    /// <c>PipPage.effStr</c> (<c>PipPage.as:231-391</c>), which is the <b>only</b> description a perk
    /// ever has.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this is the fixture that matters most for "can a player read a perk".</b> All 84
    /// <c>&lt;perk&gt;</c> rows in <c>AllData.as</c> carry an <i>empty</i> <c>description</c> field.
    /// Everything a player can learn about a perk — what it does, at which rank, and what it needs — is
    /// in its <c>&lt;eff&gt;</c>, <c>&lt;textvar&gt;</c>, <c>&lt;sk tip='m'&gt;</c> and
    /// <c>&lt;req&gt;</c> children, and this class is what turns those into text. Before it was
    /// extracted, the STAT page — the one page that lists perks — had no way to call it.</para>
    ///
    /// <para><b>Unity-free, and that is the design.</b> The original method reached for
    /// <c>Res.txt</c>, the colour spans and the AllData asset directly, so it could only live on a
    /// <c>MonoBehaviour</c> and could only be exercised by opening Unity. Every ambient now arrives
    /// through a delegate, which is what lets this fixture assert exact strings — including the
    /// <c>#1</c> substitution and the <c>&lt;req&gt;</c> colouring — with no scene and no asset
    /// database.</para>
    /// </remarks>
    public class PipEffectDescriptionFormatterTests
    {
        /// <summary>Stand-in for the Oracle's yellow span, so an assertion can name it.</summary>
        private const string Y = "<y>";

        /// <summary>Stand-in for the Oracle's red span — an unmet requirement.</summary>
        private const string R = "<r>";

        /// <summary>Stand-in for the hard-mode mass span.</summary>
        private const string M = "<m>";

        private sealed class StubStats : ICharacterStats
        {
            public int Level { get; set; } = 1;
            public int himLevel { get; set; } = 1;
            public int ad2 { get; set; } = 250;
            public int ad3 { get; set; } = 500;

            public readonly Dictionary<string, int> Skills = new Dictionary<string, int>();
            public readonly Dictionary<string, int> Perks = new Dictionary<string, int>();
            public readonly Dictionary<string, float> Addictions = new Dictionary<string, float>();

            public int GetSkillLevel(string skillId) => Skills.TryGetValue(skillId, out int v) ? v : 0;
            public int GetPerkRank(string perkId) => Perks.TryGetValue(perkId, out int v) ? v : 0;
            public float Addiction(string chemId) => Addictions.TryGetValue(chemId, out float v) ? v : 0f;

            /// <summary>The same tier ladder <c>Pers.getSkLevel</c> uses, so a requirement reads right.</summary>
            public int GetSkillTier(string skillId)
            {
                // Deliberately give post skills their 0..10 ladder here: the formatter must not
                // consult GetSkillTier for descriptions, which use getSkLevel's capped 0..5 ladder.
                if (skillId == "attack" || skillId == "defense" || skillId == "knowl")
                {
                    int postLevel = GetSkillLevel(skillId);
                    if (postLevel < 5) return 0;
                    int[] ceilings = { 5, 11, 18, 26, 35, 45, 56, 68, 82, 100 };
                    int tier = 0;
                    for (int i = 0; i < ceilings.Length; i++) if (postLevel >= ceilings[i]) tier = i + 1;
                    return tier;
                }

                int lvl = GetSkillLevel(skillId);
                if (lvl >= 20) return 5;
                if (lvl >= 14) return 4;
                if (lvl >= 9) return 3;
                if (lvl >= 5) return 2;
                if (lvl >= 2) return 1;
                return 0;
            }
        }

        private StubStats _stats;

        /// <summary>
        /// A formatter over a supplied AllData body. The spans are the stand-ins above so every
        /// assertion reads as text rather than as hex; the real values live in
        /// <c>FlashTextStyle</c> and are <c>PipPageInvView</c>'s business.
        /// </summary>
        /// <remarks>
        /// <paramref name="allData"/> is the element markup only — this wraps it in the document's own
        /// <c>&lt;all&gt;</c> container, because <c>AllDataElements.TryGet</c> deliberately reads only
        /// <c>&lt;all&gt;</c>'s direct children (that is the oracle's <c>AllData.d[tip]</c>). A test that
        /// forgot the wrapper would get the bare description back and look like a formatter bug.
        /// </remarks>
        private PipEffectDescriptionFormatter Make(string allData, bool hardInventory = false,
                                                  string description = "DESC", bool alicorn = false,
                                                  System.Func<string, string> rainbow = null)
        {
            string document = allData == null ? null : "<all>" + allData + "</all>";

            return new PipEffectDescriptionFormatter(
                stats:         _stats,
                resTxt:        (alias, id, razd) => razd == 1 ? description + ":" + id : "NAME:" + id,
                label:         key => key.ToUpperInvariant(),
                yellow:        text => Y + text,
                red:           text => R + text,
                massSpan:      text => M + text,
                hardInventory: () => hardInventory,
                allData:       () => document,
                alicorn:       () => alicorn,
                rainbow:       rainbow);
        }

        [SetUp]
        public void SetUp() => _stats = new StubStats();

        // ── The `<eff>` block: what the perk actually does ────────────────────────────────────────

        /// <summary>
        /// A perk the player <b>owns at rank 1</b> prints one line per <c>&lt;eff&gt;</c>, each reading
        /// the <c>n1</c> attribute — the rank's own value, not a generic one.
        /// </summary>
        [Test]
        public void AnOwnedPerk_PrintsEachEffectLineAtItsRank()
        {
            _stats.Perks["bigsize"] = 1;

            string all =
                "<perk id='bigsize'><eff id='damage' n1='+15%'/><eff id='prec' n1='+25%'/></perk>";

            string s = Make(all).Describe("perk", "bigsize");

            StringAssert.Contains("DESC:bigsize", s, "the element's own description comes first.");
            StringAssert.Contains("DAMAGE: " + Y + "+15%", s, "the first effect at n1, yellow.");
            StringAssert.Contains("PREC: " + Y + "+25%", s, "…and the second.");
        }

        /// <summary>
        /// <b>A perk at rank 0 prints no effect lines — and that is the oracle, not a gap.</b>
        /// <c>PipPage.as:311</c> gates the block on <c>lvl &gt; 0</c> and a perk's level is
        /// <c>pers.perks[id]</c>, which is 0 for a perk the player has not bought. So the Pip-Boy shows
        /// a requirement block and no effect lines for an unowned perk. Pinned because it is
        /// counter-intuitive and an "obvious improvement" here would be a divergence.
        /// </summary>
        /// <remarks>
        /// <b>Both the label and the value are asserted absent, and that is not belt-and-braces.</b> The
        /// first version of this test only forbade <c>"+15%"</c>, and a mutant that removed the
        /// <c>lvl &gt; 0</c> gate survived it: at level 0 the value read is <c>n0</c>, which no row
        /// authors, so the line came out as <c>"DAMAGE: &lt;y&gt;"</c> — an empty effect line, wrong on
        /// screen and invisible to a value-only assertion. The gate's job is to omit the <i>line</i>.
        /// </remarks>
        [Test]
        public void AnUnownedPerk_PrintsNoEffectLines()
        {
            _stats.Perks.Remove("bigsize");   // rank 0

            string all = "<perk id='bigsize'><eff id='damage' n1='+15%'/></perk>";

            string s = Make(all).Describe("perk", "bigsize");

            StringAssert.Contains("DESC:bigsize", s);
            StringAssert.DoesNotContain("+15%", s,
                "lvl == 0 must skip the whole <eff> block (PipPage.as:311).");
            StringAssert.DoesNotContain("DAMAGE", s,
                "…and the label must be absent too: with the gate removed the line still prints, just " +
                "with an empty n0 value, so a value-only assertion cannot see it.");
        }

        /// <summary>
        /// Rank 2 reads <c>n2</c>, not <c>n1</c> — the per-rank value is the whole reason the block is
        /// inside a level computation.
        /// </summary>
        [Test]
        public void ARankTwoPerk_ReadsN2()
        {
            _stats.Perks["fortune"] = 2;

            string all =
                "<perk id='fortune'><eff id='bits' n1='+50%' n2='+100%'/></perk>";

            string s = Make(all).Describe("perk", "fortune");

            StringAssert.Contains("BITS: " + Y + "+100%", s);
            StringAssert.DoesNotContain("+50%", s, "rank 2 must not fall back to n1.");
        }

        /// <summary>
        /// The picker's <c>dlvl = 1</c> makes a rank-0 perk read as rank 1, so its <c>&lt;eff&gt;</c>
        /// block is rendered with <c>n1</c>; the default <c>dlvl = 0</c> keeps the rank-0 behaviour
        /// (no effect lines). PipPageStat.as:728-735.
        /// </summary>
        [Test]
        public void PickerDlvlOne_ShowsTheNextRanksEffectsForAnUnownedPerk()
        {
            _stats.Perks.Remove("oak");   // rank 0
            string all = "<perk id='oak'><eff id='damage' n1='+10%' n2='+20%'/></perk>";

            string picker = Make(all).Describe("perk", "oak", 1);
            StringAssert.Contains("DAMAGE: " + Y + "+10%", picker,
                "lvl = 0 + 1 = 1, so the <eff> block renders n1.");
            StringAssert.DoesNotContain("+20%", picker, "The picker previews the NEXT rank only.");

            string held = Make(all).Describe("perk", "oak");
            StringAssert.DoesNotContain("DAMAGE", held,
                "dlvl 0 on rank 0 must omit the whole <eff> block (existing behaviour).");
        }

        /// <summary>
        /// <c>dlvl = 1</c> also advances the requirement math: <c>lvl--</c> leaves the current held
        /// rank, and a <c>dlvl</c> attribute multiplies that rank. For rank 1 → preview rank 2, the
        /// requirement is one tier above the held-rank listing.
        /// </summary>
        [Test]
        public void PickerDlvlOne_AdvancesEffectValuesAndRequirementMath()
        {
            _stats.Perks["oak"] = 1;
            _stats.Skills["melee"] = 5;   // tier 2
            string all = "<perk id='oak'><eff id='damage' n1='+10%' n2='+20%'/>" +
                         "<req id='melee' lvl='2' dlvl='1'/></perk>";

            string picker = Make(all).Describe("perk", "oak", 1);
            StringAssert.Contains("DAMAGE: " + Y + "+20%", picker, "rank 1 + dlvl 1 reads n2.");
            StringAssert.Contains(R + "\nNAME:melee: 3", picker,
                "lvl-- leaves 1, and 1 * dlvl 1 adds 1 to the base 2 — tier 2 is therefore short.");

            string held = Make(all).Describe("perk", "oak");
            StringAssert.Contains("DAMAGE: " + Y + "+10%", held, "The held-rank listing reads n1.");
            StringAssert.Contains(Y + "\nNAME:melee: 2", held,
                "lvl-- leaves 0, so the requirement stays at its base 2 — tier 2 meets it.");
        }

        // ── `<textvar>` and the #1 substitution ───────────────────────────────────────────────────

        /// <summary>
        /// <c>addVar</c> (<c>PipPage.as:217-229</c>) substitutes <c>s1</c>…<c>s5</c> into
        /// <c>#1</c>…<c>#5</c>, each wrapped in the yellow span. This is how "restores <c>#1</c> units
        /// per second" becomes a number, and it is the single most visible thing in the pane.
        /// </summary>
        [Test]
        public void TextVar_SubstitutesThePlaceholdersInYellow()
        {
            _stats.Perks["metabol"] = 1;

            string all =
                "<perk id='metabol'><textvar s1='10%' s2='2.5'/><eff id='meta' n1='2.5'/></perk>";

            string s = Make(all, description: "heals #1 faster, x#2").Describe("perk", "metabol");

            StringAssert.Contains("heals " + Y + "10%" + " faster", s);
            StringAssert.Contains("x" + Y + "2.5", s);
            StringAssert.DoesNotContain("#1", s, "no placeholder may survive a substitution.");
        }

        /// <summary>
        /// A rank above the authored <c>&lt;textvar&gt;</c> count falls back to the first one — the
        /// oracle's <c>else if(dp.textvar.length())</c> arm.
        /// </summary>
        [Test]
        public void ARankBeyondTheTextVars_FallsBackToTheFirst()
        {
            _stats.Perks["fortune"] = 3;   // only two textvars authored

            string all =
                "<perk id='fortune'><textvar s1='one' s2='two'/><eff id='bits' n3='+200%'/></perk>";

            string s = Make(all, description: "#1").Describe("perk", "fortune");

            StringAssert.Contains(Y + "one", s, "the fallback is textvar[0], not an empty string.");
        }

        /// <summary>
        /// An element with no <c>&lt;textvar&gt;</c> keeps its description verbatim — including a
        /// literal <c>#1</c>, which the oracle also leaves alone. Faithful, not improved.
        /// </summary>
        [Test]
        public void WithoutATextVar_TheDescriptionIsUntouched()
        {
            _stats.Perks["plain"] = 1;
            string all = "<perk id='plain'><eff id='damage' n1='+1'/></perk>";

            string s = Make(all, description: "literal #1 stays").Describe("perk", "plain");

            StringAssert.Contains("literal #1 stays", s);
        }

        // ── `<req>`: the requirement block, and its two colours ───────────────────────────────────

        /// <summary>
        /// An <b>unmet</b> level requirement is red; meeting it turns the same line yellow. The pair is
        /// the whole point of the colour, and asserting only one side would pass with a constant.
        /// </summary>
        [Test]
        public void AnUnmetRequirement_IsRed_AndAMetOneIsYellow()
        {
            _stats.Perks["bigsize"] = 1;
            string all = "<perk id='bigsize'><req id='level' lvl='10'/></perk>";

            _stats.Level = 9;
            string unmet = Make(all).Describe("perk", "bigsize");
            StringAssert.Contains(R + "\nLEVEL: 10", unmet);

            _stats.Level = 10;
            string met = Make(all).Describe("perk", "bigsize");
            StringAssert.Contains(Y + "\nLEVEL: 10", met);
            StringAssert.DoesNotContain(R, met);
        }

        /// <summary>
        /// A skill requirement prints the skill's <b>name</b> (the <c>e</c> table, razd 0) and compares
        /// the player's <b>tier</b> — not raw points. <c>oak</c> needs melee tier 1, i.e. raw 2.
        /// </summary>
        [Test]
        public void ASkillRequirement_ComparesTheTierNotThePoints()
        {
            _stats.Perks["oak"] = 1;
            string all = "<perk id='oak'><req id='melee' lvl='1'/></perk>";

            _stats.Skills["melee"] = 1;   // raw 1 -> tier 0
            StringAssert.Contains(R + "\nNAME:melee: 1", Make(all).Describe("perk", "oak"));

            _stats.Skills["melee"] = 2;   // raw 2 -> tier 1
            StringAssert.Contains(Y + "\nNAME:melee: 1", Make(all).Describe("perk", "oak"));
        }

        /// <summary>
        /// The <c>guns</c> requirement is satisfied by <b>either</b> smallguns or energy — the oracle's
        /// one two-skill arm. Getting this wrong makes a guns perk unreadable as "and".
        /// </summary>
        [Test]
        public void TheGunsRequirement_IsSatisfiedByEitherSkill()
        {
            _stats.Perks["gunslinger"] = 1;
            string all = "<perk id='gunslinger'><req id='guns' lvl='2'/></perk>";

            _stats.Skills["smallguns"] = 0;
            _stats.Skills["energy"] = 5;   // tier 2 — energy alone satisfies it
            string s = Make(all).Describe("perk", "gunslinger");

            StringAssert.Contains(Y, s, "either skill reaching the level satisfies the row.");
            StringAssert.DoesNotContain(R, s);
        }

        // ── `<sk tip='m'>`: the hard-mode mass lines ─────────────────────────────────────────────

        /// <summary>
        /// The mass lines appear <b>only</b> when <c>World.w.hardInv</c> is on. The gate is asserted in
        /// both directions, because a line that always printed would be a hard-mode leak and one that
        /// never printed would be a dead branch.
        /// </summary>
        [Test]
        public void TheMassLines_AreGatedOnHardInventory()
        {
            _stats.Perks["bigsize"] = 1;
            string all = "<perk id='bigsize'><sk tip='m' id='maxm2' v1='100'/><eff id='damage' n1='+1'/></perk>";

            string soft = Make(all, hardInventory: false).Describe("perk", "bigsize");
            StringAssert.DoesNotContain("ADD_MAXM2", soft, "off in normal mode.");

            string hard = Make(all, hardInventory: true).Describe("perk", "bigsize");
            StringAssert.Contains("ADD_MAXM2 " + M + "+100", hard, "on in hard mode, with its v1.");
        }

        /// <summary>
        /// A <c>tip='m'</c> row with no <c>v1</c> but a <c>vd</c> prints the per-level form; one with
        /// neither prints a bare <c>+1</c>. Three shapes, three different strings.
        /// </summary>
        [Test]
        public void AMassRowWithNoValue_PrintsTheBarePlusOne()
        {
            _stats.Perks["plain"] = 1;
            string all = "<perk id='plain'><sk tip='m' id='maxmW'/><eff id='damage' n1='+1'/></perk>";

            string s = Make(all, hardInventory: true).Describe("perk", "plain");

            StringAssert.Contains("ADD_MAXMW " + M + "+1", s);
        }

        // ── The absent-element path ──────────────────────────────────────────────────────────────

        /// <summary>
        /// An id that is not in <c>AllData</c> returns the bare description — <b>not</b> an empty
        /// string and not a throw. That is <c>PipPage.as:260-269</c>'s early return, and it is the path
        /// every Main/Health row on the STAT page takes, which is why those rows correctly describe
        /// nothing rather than erroring.
        /// </summary>
        [Test]
        public void AnUnknownElement_ReturnsTheBareDescription()
        {
            string s = Make("<perk id='other'/>", description: "ONLY THIS")
                .Describe("perk", "not_a_perk");

            Assert.AreEqual("ONLY THIS:not_a_perk", s);
        }

        /// <summary>
        /// A null or empty AllData source is the same early return, so a page whose asset failed to
        /// load degrades to descriptions rather than throwing.
        /// </summary>
        [Test]
        public void ANullAllData_ReturnsTheBareDescription()
        {
            Assert.AreEqual("ONLY THIS:x", Make(null, description: "ONLY THIS").Describe("perk", "x"));
        }

        /// <summary>
        /// The <c>_ad</c> suffix is stripped for the <b>lookup only</b> — the description still reads
        /// the full id. That is <c>PipPage.as:256-259</c>, and it is how an addiction's own variant row
        /// finds the parent chem's element.
        /// </summary>
        [Test]
        public void AnAddictionVariantId_StripsTheSuffixForTheLookupOnly()
        {
            string all = "<eff id='jet' him='1'><eff id='speed' n1='+10%' n2='+20%'/></eff>";
            _stats.himLevel = 2;

            string s = Make(all, description: "DESC").Describe("eff", "jet_ad");

            StringAssert.Contains("DESC:jet_ad", s, "the description reads the FULL id.");
            StringAssert.Contains("SPEED: " + Y + "+20%", s,
                "…but the element lookup used the stripped one, and himLevel 2 read n2 — which also " +
                "proves the `him='1'` level branch ran instead of the default of 1.");
        }

        // ── Skills: getSkLevel's capped 0..5 tier, and the Alicorn variant ────────────────────────

        /// <summary>
        /// <c>effStr</c> computes a skill's description level with <c>getSkLevel</c>, which tops out at
        /// 5 even for a post skill. <c>CharacterStats.GetSkillTier</c> returns the 0..10 post ladder,
        /// so using it here picks the wrong <c>n&lt;lvl&gt;</c> effect line.
        /// </summary>
        [Test]
        public void APostSkillDescription_UsesTheCappedZeroToFiveTier()
        {
            _stats.Skills["attack"] = 30;   // post tier 5 or 6, but getSkLevel(30) == 5
            string all = "<skill id='attack'><textvar s1='x'/><eff id='flight' n5='capped' n10='post'/></skill>";

            string s = Make(all, description: "DESC").Describe("skill", "attack");

            StringAssert.Contains("FLIGHT: " + Y + "capped", s,
                "PipPage.as:283 uses Pers.getSkLevel, whose ladder caps at 5.");
            StringAssert.DoesNotContain("post", s,
                "The post-skill 0..10 ladder (GetSkillTier) must not select n10 for a description.");
        }

        [Test]
        public void APostSkillRequirement_ComparesTheCappedZeroToFiveTier()
        {
            _stats.Perks["sorted"] = 1;
            _stats.Skills["attack"] = 30;   // getSkLevel == 5, post tier is above 5
            string all = "<perk id='sorted'><req id='attack' lvl='6'/></perk>";

            string s = Make(all).Describe("perk", "sorted");

            StringAssert.Contains(R + "\nNAME:attack: 6", s,
                "5 < 6, so the requirement must be unmet; the 0..10 post tier would have passed it.");
        }

        [Test]
        public void AlicornSkillDescription_PrependsTheRainbowName_AndTheVariantText()
        {
            _stats.Skills["tele"] = 2;
            string all = "<skill id='tele'><eff id='wings' n1='fast'/></skill>";

            string s = Make(all, alicorn: true, rainbow: t => "<RAINBOW>" + t)
                .Describe("skill", "tele");

            StringAssert.StartsWith("<RAINBOW>NAME:tele_al\n\nDESC:tele_al", s,
                "PipPageStat.as:718-722 wraps the `e` table's id_al name and shows its id_al description.");
            StringAssert.DoesNotContain("wings", s,
                "The `id_al` row is not an AllData skill element, so no effect lines follow.");
        }

        [Test]
        public void WithoutAlicorn_TheSkillDescriptionUsesTheOrdinaryElement()
        {
            _stats.Skills["tele"] = 2;
            string all = "<skill id='tele'><eff id='wings' n1='fast'/></skill>";

            string s = Make(all, alicorn: false).Describe("skill", "tele");

            StringAssert.Contains("DESC:tele", s);
            StringAssert.Contains("WINGS: " + Y + "fast", s);
            StringAssert.DoesNotContain("tele_al", s);
        }
    }
}
