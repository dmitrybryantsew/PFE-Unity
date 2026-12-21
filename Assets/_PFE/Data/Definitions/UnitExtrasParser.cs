using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// Reads the unit's <c>&lt;un&gt;</c> element вЂ” AS3's "unit extras" node вЂ” out of the unit's
    /// <c>AllData.as</c> text.
    ///
    /// <para>Exists for the same reason <see cref="UnitVulnerabilityParser"/> does: <c>PFE.Tests</c>
    /// references <c>PFE.Data</c> but <b>not</b> <c>PFE.Editor</c>, so a parse that lives only inside
    /// <c>UnitDataImporter</c> can be tested only by running Unity. The one thing this parse has to get
    /// right is a <em>guard</em>, and a wrong guard is wrong <b>silently</b> вЂ” exactly the class of
    /// defect that needs a test rather than a careful reading.</para>
    ///
    /// <para><b>Nine attributes are read here; the node carries twenty-two.</b> The remaining thirteen
    /// (<c>ss</c> 9, <c>skill</c> 7, <c>attr</c> 4, <c>attch</c> 4, <c>enclweap</c> 3,
    /// <c>chootch</c> 3, <c>robot</c> 1, <c>plate</c> 1, <c>one</c> 1, <c>gryz</c> 1, <c>gren</c> 1,
    /// <c>glow</c> 1, <c>drop</c> 1, <c>bulb</c> 1 вЂ” the counts are over the 52 <c>&lt;un&gt;</c> nodes
    /// in <c>AllData.as</c>) are deliberately left unwritten: closing the node is its own workstream, and
    /// giving an attribute a writer before anything reads it is the trap
    /// <see cref="UnitDefinition.canResurrect"/> was already in.</para>
    ///
    /// <para><b>Why these nine are different.</b> <c>res</c>, <c>walker</c>, <c>sniper</c>, <c>stay</c>,
    /// <c>och</c>, <c>dist</c>, <c>stalk</c>, <c>grenader</c> and <c>tip</c> are each read by a ported
    /// code path, so an unread attribute here is a live divergence rather than a dormant one: <c>zebra3</c>
    /// alone authors <c>walker='1' sniper='1' stay='1'</c> (<c>AllData.as:361</c>) and the port dropped all
    /// three. <c>och</c>/<c>dist</c>/<c>stalk</c>/<c>grenader</c> were added on 2026-10-19 with their
    /// readers вЂ” <c>ArmedShooterBrain</c>'s burst cadence and commit range, the flyer's hover radius, and
    /// the mercenary/enclave secondary weapon. <c>tip</c> was added 2026-11-05 with
    /// <see cref="ParseDamagerTip"/>: the three <c>UnitDamager</c> rows are a shooter, a grenade thrower
    /// and a satchel charge, and with the attribute unread all three were the same weaponless unit.</para>
    /// </summary>
    public static class UnitExtrasParser
    {
        public sealed class BloatExtras
        {
            public int AttackRange = 400;
            public float CommitChance = 0.4f;
            public float ShootChance = 0.1f;
            public bool IsEmit;
            public bool Gryz;
        }

        public sealed class PhysicsOverlay
        {
            public bool Found;
            public float? Width;
            public float? Height;
            public float? SitHeight;
            public float? Mass;
            public float? Massafix;
        }

        private static readonly Regex AttributePattern = new Regex(
            @"([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?:'([^']*)'|""([^""]*)"")",
            RegexOptions.Compiled);

        /// <summary>
        /// The zombie family id (<c>AllData.as:768</c>) вЂ” the <c>parent=</c> every <c>zombie0..9</c>
        /// variant carries, and the only family whose controller reads <c>res</c>.
        /// </summary>
        public const string ZombieFamilyId = "zombie";

        public const string BloatFamilyId = "bloat";

        public static bool IsBloatVariantId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId) ||
                !unitId.StartsWith(BloatFamilyId, StringComparison.Ordinal) ||
                unitId.Length == BloatFamilyId.Length)
            {
                return false;
            }

            for (int i = BloatFamilyId.Length; i < unitId.Length; i++)
            {
                if (unitId[i] < '0' || unitId[i] > '9') return false;
            }

            return true;
        }

        public static string ResolveFamilyParentId(string unitId, string explicitParentId)
        {
            if (!string.IsNullOrEmpty(explicitParentId)) return explicitParentId;
            return IsBloatVariantId(unitId) ? BloatFamilyId : null;
        }

        public static bool IsBloatFamily(string unitId, string explicitParentId)
        {
            if (string.Equals(unitId, BloatFamilyId, StringComparison.Ordinal)) return true;
            return string.Equals(ResolveFamilyParentId(unitId, explicitParentId), BloatFamilyId,
                StringComparison.Ordinal);
        }

        public static List<string> BuildFamilyFirstChain(
            string unitId,
            string ownContent,
            IReadOnlyDictionary<string, string> nodeContents,
            IReadOnlyDictionary<string, string> explicitParents)
        {
            var chain = new List<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string currentId = unitId;
            string currentContent = ownContent;

            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(currentId); depth++)
            {
                if (!visited.Add(currentId)) break;
                chain.Add(currentContent);

                string explicitParent = null;
                if (explicitParents != null) explicitParents.TryGetValue(currentId, out explicitParent);
                string next = ResolveFamilyParentId(currentId, explicitParent);
                if (string.IsNullOrEmpty(next)) break;
                if (nodeContents == null || !nodeContents.TryGetValue(next, out string nextContent)) break;

                currentId = next;
                currentContent = nextContent;
            }

            chain.Reverse();
            return chain;
        }

        public static string MergeElementAttributes(IReadOnlyList<string> familyFirstContents, string elementName)
        {
            if (familyFirstContents == null || string.IsNullOrEmpty(elementName)) return null;

            bool found = false;
            var ordered = new List<string>();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string content in familyFirstContents)
            {
                string attrs = ElementAttributes(content, elementName);
                if (attrs == null) continue;

                found = true;
                foreach (Match match in AttributePattern.Matches(attrs))
                {
                    string name = match.Groups[1].Value;
                    string value = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                    if (!values.ContainsKey(name)) ordered.Add(name);
                    values[name] = value;
                }
            }

            if (!found) return null;

            var parts = new List<string>(ordered.Count);
            foreach (string name in ordered)
            {
                parts.Add(name + "='" + values[name] + "'");
            }

            return string.Join(" ", parts);
        }

        public static PhysicsOverlay ParsePhysicsOverlay(IReadOnlyList<string> familyFirstContents)
        {
            var result = new PhysicsOverlay();
            if (familyFirstContents == null) return result;

            foreach (string content in familyFirstContents)
            {
                string attrs = ElementAttributes(content, "phis");
                if (attrs == null) continue;

                result.Found = true;

                float? sx = ReadFloat(attrs, "sX");
                if (sx.HasValue) result.Width = sx.Value / 100f;

                float? sy = ReadFloat(attrs, "sY");
                if (sy.HasValue) result.Height = sy.Value / 100f;

                float? sitY = ReadFloat(attrs, "sitY");
                if (sitY.HasValue) result.SitHeight = sitY.Value / 100f;
                else if (result.Height.HasValue) result.SitHeight = result.Height.Value / 2f;

                float? massa = ReadFloat(attrs, "massa");
                if (massa.HasValue) result.Mass = massa.Value;

                result.Massafix = ReadFloat(attrs, "massafix");
            }

            return result;
        }

        public static BloatExtras ParseBloatExtras(string unitContent)
            => ParseBloatExtras(new[] { unitContent });

        public static BloatExtras ParseBloatExtras(IReadOnlyList<string> familyFirstContents)
        {
            var result = new BloatExtras();
            if (familyFirstContents == null) return result;

            foreach (string content in familyFirstContents)
            {
                string attrs = UnAttributes(content);
                if (attrs == null) continue;

                int? attackRange = ReadInt(attrs, "attr");
                if (attackRange.HasValue) result.AttackRange = attackRange.Value;

                float? commitChance = ReadFloat(attrs, "attch");
                if (commitChance.HasValue) result.CommitChance = commitChance.Value;

                float? shootChance = ReadFloat(attrs, "shootch");
                if (shootChance.HasValue) result.ShootChance = shootChance.Value;

                if (Declares(attrs, "bulb")) result.IsEmit = true;
                if (Declares(attrs, "gryz")) result.Gryz = true;
            }

            return result;
        }

        private static string ElementAttributes(string content, string elementName)
        {
            if (string.IsNullOrEmpty(content)) return null;

            Match match = Regex.Match(content, @"<" + Regex.Escape(elementName) + @"\b([^>]*?)/?>");
            return match.Success ? match.Groups[1].Value : null;
        }

        private static float? ReadFloat(string attrs, string name)
        {
            if (attrs == null) return null;

            Match match = Regex.Match(attrs,
                @"(?:^|\s)" + Regex.Escape(name) + @"='(-?[0-9]+(?:\.[0-9]+)?)'");
            if (!match.Success) return null;

            return float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out float value) ? value : (float?)null;
        }

        /// <summary>
        /// True when this unit's <c>&lt;un&gt;</c> element declares <c>res</c> вЂ” AS3
        /// <c>UnitZombie.isRes</c> (<c>UnitZombie.as:161-164</c>).
        ///
        /// <para><b>The guard is the whole point, because <c>res</c> has two owners in AS3 and they
        /// disagree about what it means.</b></para>
        /// <list type="bullet">
        /// <item><description><c>UnitZombie.getXmlParam()</c> (<c>UnitZombie.as:161-164</c>) tests
        /// <b>presence only</b> вЂ” <c>if(node0.un.@res.length()) isRes = true</c> вЂ” and ignores the value,
        /// which happens to be the literal <c>'1'</c>.</description></item>
        /// <item><description><c>UnitTrigger.getXmlParam()</c> (<c>UnitTrigger.as:117-119</c>) reads the
        /// <b>same attribute on the same node</b> as a resource NAME:
        /// <c>this.res = node0.un.@res</c>. Its four units (<c>trigcans</c>, <c>trigridge</c>,
        /// <c>trigplate</c>, <c>triglaser</c>) author <c>res='noise'</c>, <c>'damgren'</c>,
        /// <c>'damshot'</c>, <c>'hturret2'</c>.</description></item>
        /// </list>
        /// <para>So an unguarded read would mark those four traps as resurrecting units вЂ” a silent, wrong
        /// write. The discriminator is the unit's class, so <paramref name="parentId"/> decides: only the
        /// family whose controller owns the read gets it.</para>
        ///
        /// <para><b>Presence, not value.</b> AS3 never compares <c>res</c> against anything, so
        /// <c>res='1'</c> and <c>res='2'</c> mean the same thing. Testing the value instead would be a
        /// divergence that merely happens to agree with today's data вЂ” <c>res='1'</c> is authored by
        /// <c>zombie7/8/9</c> and by no other unit. (The remaining six <c>res='1'</c> hits in
        /// <c>AllData.as</c> are <c>&lt;upd&gt;</c> armour rows, which are not units at all.)</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text, as sliced by
        /// the importer. A <c>&lt;un&gt;</c> node declared only on a <c>parent=</c> ancestor is therefore
        /// not seen вЂ” the same recorded inheritance divergence as
        /// <see cref="UnitVulnerabilityParser"/>.</param>
        /// <param name="parentId">The unit's <c>parent=</c> attribute; the family whose controller reads
        /// <c>res</c>.</param>
        public static bool ParseCanResurrect(string unitContent, string parentId)
        {
            if (string.IsNullOrEmpty(unitContent)) return false;

            // Ownership guard first: cheaper than the match, and it is the part that must never be
            // dropped. Ordinal because a unit id is an identifier, not display text.
            if (!string.Equals(parentId, ZombieFamilyId, StringComparison.Ordinal)) return false;

            return Declares(UnAttributes(unitContent), "res");
        }

        /// <summary>
        /// True when this unit's <c>&lt;un&gt;</c> element declares <c>walker</c> вЂ” AS3
        /// <c>UnitRaider.walker</c> (<c>UnitRaider.as:331-334</c>: <c>if(node0.un.@walker.length())
        /// this.walker = true;</c>).
        ///
        /// <para><b>23 unit rows author it, and the port read none of them.</b> The flag's two consumers
        /// are <c>UnitRaider.as:151-155</c> (<c>walkSpeed = 2.5</c> instead of <c>maxSpeed</c>) and
        /// <c>:434</c> (the <c>walk</c> rather than <c>trot</c> animation), and the port has both of those
        /// paths already вЂ” <c>ArmedShooterBrain.ApplyDefinitionTuning</c> reads
        /// <see cref="UnitDefinition.isWalker"/> into <c>_isWalker</c> and uses it for the speed and the
        /// animation. Only the importer half was missing, so every one of those 23 units walked at its
        /// own <c>maxSpeed</c> and played <c>trot</c>.</para>
        ///
        /// <para><b>No ownership guard, unlike <c>res</c>.</b> <c>walker</c> has one owner in AS3 and no
        /// second meaning on another node вЂ” the <c>res</c> guard exists because two classes read one name
        /// with two meanings, and duplicating that machinery here would imply a hazard that is not
        /// present. The field is declared <i>on</i> <c>UnitRaider</c> (<c>:25</c>) and the attribute is
        /// read in the same constructor (<c>:331</c>); neither <c>Unit.as</c> nor <c>UnitPon.as</c>
        /// mentions <c>walker</c> at all. <c>UnitEncl</c> and <c>UnitRanger</c> only <i>consume</i> the
        /// inherited flag (<c>UnitEncl.as:148</c>, <c>UnitRanger.as:120</c>).</para>
        ///
        /// <para><b>Not the same as <c>&lt;move&gt;</c>.</b> <c>walker</c> is a boolean that pins the walk
        /// speed to a literal 2.5; <c>speed</c> on the <c>&lt;move&gt;</c> node is the authored maximum.
        /// They are read from two different elements and the port keeps them in two different fields
        /// (<see cref="UnitDefinition.isWalker"/> and <see cref="UnitDefinition.moveSpeed"/>).</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text.</param>
        public static bool ParseWalker(string unitContent) => Declares(UnAttributes(unitContent), "walker");

        /// <summary>
        /// True when this unit's <c>&lt;un&gt;</c> element declares <c>sniper</c> вЂ” AS3
        /// <c>UnitRaider.sniper</c> (<c>UnitRaider.as:335-338</c>: <c>if(node0.un.@sniper.length())
        /// this.sniper = true;</c>).
        ///
        /// <para><b>17 unit rows author it.</b> The flag has two consumers in the oracle, both inside
        /// <c>UnitRaider.attack()</c>'s ranged arm: <c>:1509</c> вЂ” <c>if(!this.sniper) mazil = aiState == 4
        /// ? 5 : 16;</c> вЂ” and <c>:1525</c> вЂ” <c>if(this.aiAttackOch &gt; 0 &amp;&amp; (!this.sniper ||
        /// celUnit))</c>. So a sniper shoots with no aim jitter and only holds its burst cadence while it
        /// has a target in view.</para>
        ///
        /// <para><b>Presence, not value, exactly as <c>res</c>.</b> Every one of the 17 authors the
        /// literal <c>'1'</c>, and AS3 never compares it, so testing the value would be a divergence that
        /// merely happens to agree with today's data.</para>
        ///
        /// <para><b>It is not the same flag as the placement's <c>ai="sniper"</c>.</b> They are two
        /// different switches that happen to share a word: this one is the unit row's own
        /// (<c>node0.un</c>, read by <c>UnitRaider</c>'s constructor) and only suppresses jitter; the
        /// placement one is the room's (<c>param3.@ai</c>, read by <c>UnitRaider.as:236-241</c>) and also
        /// clears <c>stroll</c> and <c>moving</c> and raises <c>weaponSkill</c> to 2. <c>zebra3</c> authors
        /// this one; <c>RoomsSerial2.as:2151</c>'s <c>zebra</c> placement authors the other.</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text.</param>
        public static bool ParseSniper(string unitContent) => Declares(UnAttributes(unitContent), "sniper");

        /// <summary>
        /// True when this unit's <c>&lt;un&gt;</c> element declares <c>stay</c> вЂ” AS3
        /// <c>UnitRaider.stroll</c>'s second writer (<c>UnitRaider.as:351-354</c>:
        /// <c>if(node0.un.@stay.length()) this.stroll = false;</c>).
        ///
        /// <para><b>Exactly one unit row authors it вЂ” <c>zebra3</c></b> (<c>AllData.as:361</c>, the same
        /// row that carries <c>walker='1' sniper='1'</c>). So the attribute is one unit's worth of
        /// behaviour, and it is the only unit-row writer of <c>stroll</c>: the other four are the
        /// <i>placement's</i> <c>ai</c> spellings (<c>:227-241</c>).</para>
        ///
        /// <para><b>This is the unit row's <c>stay</c>, not the room's.</b> <c>RoomsSerial2.as:3061</c>
        /// authors <c>stay="1"</c> on an <c>&lt;obj&gt;</c> placement, and nothing in AS3 reads
        /// <c>param3.@stay</c> вЂ” the only read anywhere is <c>node0.un.@stay</c>. That placement attribute
        /// is dead data in the oracle, and the port must not "fix" it by reading it: an <c>&lt;obj&gt;</c>
        /// <c>stay</c> means nothing to the original game.</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text.</param>
        public static bool ParseStaysPut(string unitContent) => Declares(UnAttributes(unitContent), "stay");

        /// <summary>
        /// The unit's <c>&lt;un och='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitRaider.aiAttackOch</c>
        /// (<c>UnitRaider.as:319-321</c>) and <c>UnitAIRobot.aiAttackOch</c> (declared <c>100</c>,
        /// <c>UnitAIRobot.as:31</c>), or <c>null</c> when the row does not author it.
        ///
        /// <para><b>Null is not zero, and that distinction is the whole rule.</b> AS3 assigns only
        /// inside <c>if(node0.un.@och.length())</c>, so an absent attribute leaves the class default in
        /// place вЂ” and for the raider that default is <c>0</c>, which is not "fire as fast as possible"
        /// but a <i>different branch</i>: <c>aiAttackOch == 0</c> is the 10 %-per-frame trigger, and
        /// <c>UnitRaider</c>'s constructor then overwrites it from the rolled weapon's magazine
        /// (<c>:217-219</c>, <c>holder &gt; 10</c>). Collapsing "absent" into <c>0</c> would be correct
        /// for the raider by luck and wrong for the robot, whose default is <c>100</c>.</para>
        ///
        /// <para><b>11 rows author it</b>, and the shipped values are far from the port's old constant
        /// of 30: <c>raider1</c>/<c>raider5</c> 60, <c>raider3</c> 120, <c>merc2</c> 3, <c>merc3</c> 45,
        /// <c>slaver4</c> 25, the three <c>zebra</c> snipers 16.</para>
        /// </summary>
        public static int? ParseAttackOch(string unitContent) => ReadInt(UnAttributes(unitContent), "och");

        /// <summary>
        /// The unit's <c>&lt;un dist='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitRaider.aiDist</c>
        /// (<c>UnitRaider.as:323-326</c>), the range at which the ranged arm commits
        /// (<c>:756</c>). Absent leaves the class default <c>1000</c>.
        ///
        /// <para><b>Not the same quantity as <see cref="UnitDefinition.detectionDistance"/>.</b> That
        /// one comes from <c>&lt;vis observ&gt;</c> (<c>Unit.as</c>'s observation power) and the port
        /// used it as a stand-in for <c>aiDist</c> вЂ” 400 for every unit in the game, because
        /// <c>UnitDataImporter</c> writes 400 as the default and <c>observ</c> writes a different field
        /// entirely. 8 rows author <c>dist</c>: 500, 600 and 700.</para>
        /// </summary>
        public static int? ParseAiDistance(string unitContent) => ReadInt(UnAttributes(unitContent), "dist");

        /// <summary>
        /// The unit's <c>&lt;un stalk='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitRaider.stalkDist</c>
        /// (<c>UnitRaider.as:327-330</c>), the radius inside which a <b>flying</b> unit stops
        /// approaching and hovers (<c>:1291-1299</c>). Absent leaves the class default <c>500</c>;
        /// <c>UnitRaider</c>'s constructor forces it to <c>0</c> for a contact attacker
        /// (<c>:275-278</c>), which is a separate rule and belongs to the brain.
        ///
        /// <para>6 rows author it: 500 (<c>merc1</c>, <c>merc2</c>, <c>slaver4</c>), 1000
        /// (<c>merc3</c>, <c>encl1</c>), 1500 (<c>merc4</c>).</para>
        /// </summary>
        public static int? ParseStalkDistance(string unitContent) => ReadInt(UnAttributes(unitContent), "stalk");

        /// <summary>
        /// The unit's <c>&lt;un grenader='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitRaider.grenader</c>
        /// (<c>UnitRaider.as:343-346</c>), the number of secondary-weapon rounds a mercenary or
        /// enclave soldier carries.
        ///
        /// <para><b>It gates the secondary weapon, it does not merely size it.</b>
        /// <c>UnitMerc.as:30</c> and <c>UnitEncl.as:29</c> both wrap the whole
        /// <c>Weapon.create(this,"mercgr")</c> in <c>if(grenader &gt; 0)</c>, so <c>merc1</c>,
        /// <c>merc2</c> and <c>merc4</c> вЂ” which author no <c>grenader</c> вЂ” have <b>no</b> rocket in the
        /// oracle, even though their rows carry the <c>f='1'</c> <c>mercgr</c> candidate. 4 rows author
        /// it: <c>merc3</c> 4, <c>merc5</c> 2, <c>encl2</c> 2, <c>encl3</c> 4.</para>
        ///
        /// <para><b>The anchor matters here.</b> <c>&lt;un gren='1'/&gt;</c> also exists
        /// (<c>raider9</c>) and is a different attribute with no reader; <c>(?:^|\s)gren=</c> does not
        /// match inside <c>grenader=</c> and vice versa.</para>
        /// </summary>
        public static int? ParseGrenadeCount(string unitContent) => ReadInt(UnAttributes(unitContent), "grenader");

        /// <summary>
        /// True when the unit's <c>&lt;un&gt;</c> element declares <c>gren</c> вЂ” AS3
        /// <c>UnitRaider.as:339-342</c>.
        /// </summary>
        public static bool ParseHasGrenades(string unitContent) => Declares(UnAttributes(unitContent), "gren");

        /// <summary>
        /// The unit's <c>&lt;un tip='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitDamager.tipDamager</c>
        /// (<c>UnitDamager.as:107</c>, declared <c>= 1</c> at <c>:32</c>).
        ///
        /// <para><b>Presence, then value вЂ” the value is the dispatch.</b> <c>1</c> is a hidden shooter
        /// (<c>setWeapon</c> builds <c>lshot</c>/<c>hunt</c>/<c>assr</c>/<c>dartgun</c>/<c>flamer</c> from
        /// <c>tr</c>), <c>2</c> a hidden grenade thrower (<c>hgren</c>, <c>och = 3</c>), <c>3</c> a satchel
        /// charge (<c>damageExpl 250</c>, <c>destroy 1000</c>, <c>explRadius 200</c>, one round). Only
        /// three rows in <c>AllData.as</c> author it вЂ” <c>damshot</c> 1, <c>damgren</c> 2,
        /// <c>damexpl1</c> 3 вЂ” so an absent attribute leaves the oracle's own default of 1 in place,
        /// which is what every non-damager row needs.</para>
        ///
        /// <para><b>Not gated on a family id, unlike <c>res</c>/<c>ss</c>.</b> The attribute has exactly
        /// one reader in the oracle and the field has exactly one consumer, so there is no second
        /// meaning to defend against вЂ” and gating it would need the unit's class, which is the thing
        /// this attribute helps decide.</para>
        /// </summary>
        public static int? ParseDamagerTip(string unitContent) => ReadInt(UnAttributes(unitContent), "tip");

        /// <summary>
        /// The unit's <c>&lt;un ss='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitZombie.superSilaTip</c>
        /// (<c>UnitZombie.as:151-156</c>), which <c>setSuper()</c> turns into the super-attack ladder
        /// (<c>:954-1037</c>).
        ///
        /// <para><b>Nine rows author it and every one is a zombie variant</b> вЂ” <c>zombie1..zombie9</c>
        /// (<c>AllData.as:793, 803, 813, 828, 838, 849, 865, 881, 896</c>). <c>zombie0</c>, the plain
        /// ghoul, authors none and has no super at all.</para>
        ///
        /// <para><b>Ownership guard, unlike <c>walker</c>.</b> <c>ss</c> is read by exactly one class in
        /// the oracle, so there is no second meaning to defend against вЂ” but the value is a
        /// <i>dispatch index</i>, and writing it onto a unit whose class never reads it would leave a
        /// number that looks meaningful and is inert. The same family gate as
        /// <see cref="ParseCanResurrect"/>, for the same reason: the zombie controller is the only
        /// reader.</para>
        ///
        /// <para><b>The value is kept, not just its presence</b> вЂ” unlike <c>res</c>. Each index selects
        /// a different effect, so collapsing them to a boolean would make all nine variants identical.</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text.</param>
        /// <param name="parentId">The unit's <c>parent=</c>; must be <c>zombie</c>.</param>
        public static int? ParseSuperSkill(string unitContent, string parentId)
        {
            if (!string.Equals(parentId, ZombieFamilyId, StringComparison.Ordinal)) return null;

            return ReadInt(UnAttributes(unitContent), "ss");
        }

        /// <summary>
        /// True when the unit's <c>&lt;un&gt;</c> element declares <c>glow</c> вЂ” AS3
        /// <c>UnitZombie.glowTip</c> (<c>UnitZombie.as:157-160</c>), the radiating light that
        /// <c>visZombieLight</c> draws and whose strength <c>animate()</c> fades
        /// (<c>:110-117</c>, <c>:251-254</c>).
        ///
        /// <para><b>Exactly one row authors it вЂ” <c>zombie4</c></b>, the "РЎРІРµС‚СЏС‰РёР№СЃСЏ РіСѓР»СЊ", and it is
        /// also the radiation variant. No ownership guard: <c>glow</c> has one owner in the oracle and no
        /// second meaning anywhere.</para>
        ///
        /// <para><b>Presence, not value.</b> AS3 stores the number (<c>glowTip</c>) but only ever tests
        /// <c>&gt; 0</c>; the one shipped author writes <c>'1'</c>.</para>
        /// </summary>
        public static bool ParseGlows(string unitContent) => Declares(UnAttributes(unitContent), "glow");

        /// <summary>
        /// False when the unit's <c>&lt;param&gt;</c> element declares <c>sats='0'</c> вЂ” AS3
        /// <c>Unit.isSats</c> (<c>Unit.as:432</c>, default <c>true</c>), the flag that keeps a unit out
        /// of the S.A.T.S. target set (<c>Sats.as:464</c>).
        ///
        /// <para><b>It lives on <c>&lt;param&gt;</c>, not <c>&lt;un&gt;</c>.</b> The five friendly NPC
        /// rows author it there вЂ” <c>npc</c>, <c>vendor</c>, <c>doctor</c>, <c>captive</c>,
        /// <c>ponpon</c> (<c>AllData.as:36-64</c>,
        /// <c>&lt;param invulner='1' acttrap='0' sats='0' npc='1'/&gt;</c>) вЂ” alongside the other
        /// <c>&lt;param&gt;</c> flags the importer already reads (<c>blood</c>, <c>trup</c>,
        /// <c>hero</c>). This is the one read here that is not on the <c>&lt;un&gt;</c> node.</para>
        ///
        /// <para><b>Value-tested, not presence-tested, and that is the oracle's own asymmetry.</b>
        /// <c>Unit.as:432</c> declares <c>isSats = true</c> and the only writer anywhere is the
        /// <c>sats='0'</c> on those five rows, so the attribute's <i>presence</i> always means "cannot
        /// target". Reading the value rather than the presence is what keeps a hypothetical
        /// <c>sats='1'</c> from being misread as a ban вЂ” the same call <c>blood</c> makes and the
        /// opposite of <c>trup</c>, whose default is the other way up.</para>
        /// </summary>
        /// <param name="unitContent">The unit's own <c>&lt;unit&gt;вЂ¦&lt;/unit&gt;</c> text.</param>
        public static bool ParseSatsTargetable(string unitContent)
        {
            if (string.IsNullOrEmpty(unitContent)) return true;

            Match paramMatch = Regex.Match(unitContent, @"<param\s+([^>]*)/>");
            if (!paramMatch.Success) return true;

            string attrs = paramMatch.Groups[1].Value;
            // `sats='0'` is the only writer in the shipped data, and it means "cannot target". Any
            // other value (or its absence) leaves AS3's declared default of true.
            return !Regex.IsMatch(attrs, @"(?:^|\s)sats='0'");
        }

        /// <summary>
        /// <summary>
        /// The unit's <c>&lt;param acttrap='вЂ¦'&gt;</c> вЂ” AS3 <c>Unit.activateTrap</c>
        /// (<c>Unit.as:430</c> declares <c>2</c>; <c>:1353</c> reads <c>node.@acttrap</c>).
        ///
        /// <para><b>Three values, and the middle one is a real rule.</b> <c>0</c> never trips a trap,
        /// <c>1</c> trips only the heavy kinds, <c>2</c> trips everything вЂ” see
        /// <see cref="UnitDefinition.activateTrap"/>. 48 rows author it: 18 at <c>0</c> (the five
        /// invulnerable NPCs and the four <c>trig*</c> traps) and 30 at <c>1</c>.</para>
        ///
        /// <para><b>Lives on <c>&lt;param&gt;</c>, not <c>&lt;un&gt;</c></b> вЂ” the same node as
        /// <c>blood</c>/<c>trup</c>/<c>hero</c>, and the same node as <c>sats</c> in
        /// <see cref="ParseSatsTargetable"/>. Reading it off <c>&lt;un&gt;</c> would find nothing on any
        /// row and leave every unit at the default.</para>
        /// </summary>
        public static int? ParseActivateTrap(string unitContent)
            => ReadInt(ParamAttributes(unitContent), "acttrap");

        /// <summary>
        /// The unit's <c>&lt;param blood='вЂ¦'&gt;</c> вЂ” AS3 <c>Unit.blood</c>
        /// (<c>Unit.as:416</c>, read at <c>:1363-1366</c>), or <c>null</c> when absent.
        /// </summary>
        public static int? ParseBlood(string unitContent)
            => ReadInt(ParamAttributes(unitContent), "blood");

        /// <summary>
        /// The unit's <c>&lt;param hero='вЂ¦'&gt;</c> hero-name key вЂ” AS3 <c>Unit.id_name</c>
        /// (<c>Unit.as:1371-1375</c>), or <c>null</c> when absent.
        /// </summary>
        public static string ParseHero(string unitContent)
            => ReadString(ParamAttributes(unitContent), "hero");

        /// <summary>
        /// True when <c>&lt;param&gt;</c> declares <c>hbonus</c> вЂ” AS3 <c>opt.hbonus</c>
        /// (<c>Unit.as:1407-1410</c>, presence-tested).
        /// </summary>
        public static bool ParseHasHeroBonus(string unitContent)
            => Declares(ParamAttributes(unitContent), "hbonus");

        /// <summary>
        /// True when <c>&lt;param&gt;</c> declares <c>izvrat</c> вЂ” AS3 <c>opt.izvrat</c>
        /// (<c>Unit.as:1411-1414</c>, presence-tested).
        /// </summary>
        public static bool ParseIzvrat(string unitContent)
            => Declares(ParamAttributes(unitContent), "izvrat");

        /// <summary>
        /// The <c>&lt;param invulner='вЂ¦'&gt;</c> flag вЂ” AS3 <c>Unit.invulner</c>
        /// (<c>Unit.as:1339-1342</c>), or <c>null</c> when absent.
        /// </summary>
        public static bool? ParseInvulnerable(string unitContent)
        {
            int? value = ReadInt(ParamAttributes(unitContent), "invulner");
            return value.HasValue ? value.Value > 0 : (bool?)null;
        }

        /// <summary>
        /// The <c>&lt;param npc='вЂ¦'&gt;</c> flag вЂ” AS3 <c>Unit.npc</c>
        /// (<c>Unit.as:1355-1358</c>), or <c>null</c> when absent.
        /// </summary>
        public static bool? ParseIsNpc(string unitContent)
        {
            int? value = ReadInt(ParamAttributes(unitContent), "npc");
            return value.HasValue ? value.Value > 0 : (bool?)null;
        }

        /// <summary>
        /// The <c>&lt;param acttrap='вЂ¦'&gt;</c> flag as a bool вЂ” true for any positive value.
        /// </summary>
        public static bool? ParseCanActivateTraps(string unitContent)
        {
            int? value = ReadInt(ParamAttributes(unitContent), "acttrap");
            return value.HasValue ? value.Value > 0 : (bool?)null;
        }

        /// <summary>
        /// The unit's <c>&lt;param retdam='вЂ¦'&gt;</c> вЂ” AS3 <c>Unit.retDamage</c>
        /// (<c>Unit.as:190</c> declares <c>false</c>; <c>:1367-1369</c> reads <c>node.@retdam</c> and
        /// assigns <c>node.@retdam &gt; 0</c>). Returns <c>null</c> when the attribute is absent so the
        /// caller can leave the field at its AS3 default; otherwise <c>true</c> for a positive value.
        /// </summary>
        public static bool? ParseRetDamage(string unitContent)
        {
            int? value = ReadInt(ParamAttributes(unitContent), "retdam");
            return value.HasValue ? value.Value > 0 : (bool?)null;
        }

        /// <summary>
        /// The unit's <c>&lt;un res='вЂ¦'&gt;</c> вЂ” AS3 <c>UnitTrigger.res</c>
        /// (<c>UnitTrigger.as:117-119</c>), the id of the <c>UnitDamager</c> the trigger builds for
        /// itself at <c>putLoc</c>.
        ///
        /// <para><b>Guarded to the four trigger rows, because <c>res</c> has two owners.</b> This is the
        /// same hazard <see cref="ParseCanResurrect"/> documents: <c>UnitZombie</c> reads the attribute's
        /// <i>presence</i> as "is a resurrecting unit", <c>UnitTrigger</c> reads its <i>value</i> as a
        /// unit id. Four rows author it, all of them triggers вЂ” <c>trigcans</c> <c>'noise'</c>,
        /// <c>trigridge</c> <c>'damgren'</c>, <c>trigplate</c> <c>'damshot'</c>, <c>triglaser</c>
        /// <c>'hturret2'</c> (<c>AllData.as:1893, 1901, 1909, 1919</c>).</para>
        ///
        /// <para><b>The value is the dispatch, so it is kept verbatim</b> вЂ” unlike the zombie's presence
        /// read. An empty value is authored on purpose by the procedural rooms
        /// (<c>RRContentPlan</c> writes <c>res=""</c> when it has paired the trigger with a gun by
        /// <c>allid</c> instead), and <c>UnitTrigger.setDamager</c> returns early on it.</para>
        /// </summary>
        public static string ParseTriggerRes(string unitContent, string unitId)
        {
            if (!IsTriggerId(unitId)) return null;

            return ReadString(UnAttributes(unitContent), "res");
        }

        /// <summary>
        /// True when the unit's <c>&lt;un&gt;</c> element declares <c>one='1'</c> вЂ” AS3
        /// <c>UnitTrigger.one</c> (<c>UnitTrigger.as:34</c>, set at <c>:125-128</c>), the single-use
        /// latch.
        ///
        /// <para><b>Exactly one row authors it</b> вЂ” <c>trigridge</c>, the tripwire
        /// (<c>AllData.as:1899</c>). That is the mechanic that separates a tripwire from a laser: the
        /// wire snaps and stays snapped, the laser fires again as soon as you step out of the beam.</para>
        ///
        /// <para>Presence, not value: AS3 only ever tests <c>this.one</c>.</para>
        /// </summary>
        public static bool ParseTriggerOne(string unitContent, string unitId)
            => IsTriggerId(unitId) && Declares(UnAttributes(unitContent), "one");

        /// <summary>
        /// True when the unit's <c>&lt;un&gt;</c> element declares <c>plate='1'</c> вЂ” AS3
        /// <c>UnitTrigger.trapL = 1</c> (<c>UnitTrigger.as:129-132</c>).
        ///
        /// <para><b>Exactly one row authors it</b> вЂ” <c>trigplate</c> (<c>AllData.as:1907</c>) вЂ” and it
        /// is what makes the plate ignore light units and <c>activateTrap='1'</c> units
        /// (<c>:487</c>). See <see cref="UnitDefinition.activateTrap"/>.</para>
        /// </summary>
        public static bool ParseTriggerPlate(string unitContent, string unitId)
            => IsTriggerId(unitId) && Declares(UnAttributes(unitContent), "plate");

        /// <summary>
        /// True when <paramref name="unitId"/> is one of the four <c>UnitTrigger</c> rows вЂ” the
        /// ownership guard for the three <c>&lt;un&gt;</c> reads above.
        /// </summary>
        /// <remarks>
        /// The ids are the <c>cid</c> values on the four <c>&lt;obj cl='UnitTrigger'&gt;</c> rows
        /// (<c>AllData.as:4991-4994</c>) вЂ” <c>trcans</c>/<c>trridge</c>/<c>trplate</c>/<c>trlaser</c> are
        /// the object ids the rooms place, and <c>trigcans</c>/<c>trigridge</c>/<c>trigplate</c>/
        /// <c>triglaser</c> the unit rows they resolve to. Both are accepted because a room may name
        /// either.
        /// </remarks>
        public static bool IsTriggerId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return false;

            switch (unitId)
            {
                case "trigcans":
                case "trigridge":
                case "trigplate":
                case "triglaser":
                case "trcans":
                case "trridge":
                case "trplate":
                case "trlaser":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when <paramref name="unitId"/> is one of the three <c>UnitDamager</c> rows вЂ”
        /// <c>UnitDamager.as:60</c> sets <c>noBox = true</c> in its constructor, exactly like
        /// <see cref="IsTriggerId"/>'s <c>UnitTrigger.as:63</c>. The ids are the <c>cid</c> values on
        /// the three <c>&lt;obj cl='UnitDamager'&gt;</c> rows (<c>AllData.as:4995-4997</c>):
        /// <c>damshot</c>, <c>damgren</c>, <c>damexpl1</c>.
        /// </summary>
        public static bool IsDamagerId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return false;

            switch (unitId)
            {
                case "damshot":
                case "damgren":
                case "damexpl1":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when the unit's <c>&lt;param&gt;</c> element declares <c>mech='N'</c> with a positive
        /// value вЂ” AS3 <c>Unit.mech</c> (<c>Unit.as:1400-1406</c>).
        ///
        /// <para><b><c>mech</c> is not <c>robot</c>.</b> <c>robot</c> is <c>opt.robot</c>, the creature
        /// family that selects the Robot Expert multiplier and the electrical stun; <c>mech</c> is the
        /// machine-class guard that refuses freezing, blindness, cut, contusion and a weapon stun.
        /// Thirteen rows author <c>mech='1'</c> and four of them вЂ” <c>thunderhead</c>, <c>mwall</c>,
        /// <c>scythe</c> and <c>destr1</c> вЂ” author no <c>robot</c> at all, which is exactly why one
        /// merged flag cannot express the data.</para>
        ///
        /// <para><b>Positive-value read rather than a bare presence test.</b> AS3 tests
        /// <c>node.@mech.length()</c>, so a literal <c>mech='0'</c> would also set it; no shipped row
        /// writes anything but <c>'1'</c>, and the family-flag block in <c>UnitDataImporter</c> already
        /// reads this way. The two must agree or a re-import would disagree with this helper.</para>
        /// </summary>
        public static bool ParseMech(string unitContent)
            => DeclaresPositive(ParamAttributes(unitContent), "mech");

        /// <summary>
        /// True when the unit is one of AS3's <c>doop</c> (non-living) classes вЂ” the projection the
        /// importer needs because <c>doop</c> is set per <i>class</i> in the constructors, not by an
        /// XML attribute (<c>Unit.as:436</c>).
        ///
        /// <para><b>Also honours <c>&lt;param doop='1'&gt;</c></b> so a future re-export that writes the
        /// flag explicitly is picked up without another code change.</para>
        ///
        /// <para><b>The id list is measured from the constructors, not guessed.</b> <c>mtrap</c>
        /// (<c>UnitTrap.as:28</c>), <c>trigcans</c>/<c>trigridge</c>/<c>trigplate</c>/<c>triglaser</c>
        /// (<c>UnitTrigger.as:61</c>), <c>damshot</c>/<c>damgren</c>/<c>damexpl1</c>
        /// (<c>UnitDamager.as:58</c>), <c>transmitter</c> (<c>UnitTransmitter.as:34</c>),
        /// <c>mwall</c> (<c>UnitMWall.as:29</c>), <c>scythe</c> (<c>UnitScythe.as:43</c>),
        /// <c>destr1</c> (<c>UnitDestr.as:55</c>), <c>training</c> (<c>UnitTrain.as:51</c>),
        /// <c>slime</c>/<c>cryoslime</c>/<c>pinkslime</c> (<c>UnitSlime.as:63</c>), <c>spectre</c>
        /// (<c>UnitSpectre.as:32</c>), <c>phoenix</c> (<c>UnitPhoenix.as:22</c>) and <c>necros</c>
        /// (<c>UnitNecros.as:28</c>). <c>UnitPlayer</c> also sets it (<c>UnitPlayer.as:383</c>), but the
        /// player is deliberately not listed: its definition never passes through the NPC spawn path,
        /// and marking the player non-living from data would be a second, untested source for a flag
        /// the player class already owns.</para>
        /// </summary>
        public static bool ParseNonLiving(string unitContent, string unitId)
            => DeclaresPositive(ParamAttributes(unitContent), "doop") || IsNonLivingClassId(unitId);

        /// <summary>
        /// Whether <paramref name="unitId"/> is one of the class rows whose AS3 constructor sets
        /// <c>doop = true</c>. See <see cref="ParseNonLiving"/> for the measured list.
        /// </summary>
        public static bool IsNonLivingClassId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return false;

            switch (unitId)
            {
                case "mtrap":
                case "trigcans":
                case "trigridge":
                case "trigplate":
                case "triglaser":
                case "trcans":
                case "trridge":
                case "trplate":
                case "trlaser":
                case "damshot":
                case "damgren":
                case "damexpl1":
                case "transmitter":
                case "mwall":
                case "scythe":
                case "destr":
                case "destr1":
                case "training":
                case "slime":
                case "cryoslime":
                case "pinkslime":
                case "spectre":
                case "phoenix":
                case "necros":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The integer value of <paramref name="name"/> on the <c>&lt;un&gt;</c> attribute run, or
        /// <c>null</c> when the attribute is absent.
        /// </summary>
        /// <remarks>
        /// <para><b>The leading anchor is the trap this guards.</b> An unanchored
        /// <c>och='([0-9]+)'</c> would also match the tail of any future <c>boch=</c>; more immediately,
        /// <c>dist='вЂ¦'</c> unanchored would match nothing today but <c>stalk='вЂ¦'</c> unanchored is a
        /// prefix-match hazard in the other direction. <see cref="Declares"/> already anchors this way
        /// for the four presence reads, and the two helpers must agree or one of them is wrong.</para>
        /// <para>AS3's values are all non-negative, but the pattern admits a sign so a malformed row
        /// fails loudly at parse time rather than being silently clamped.</para>
        /// </remarks>
        private static int? ReadInt(string unAttributes, string name)
        {
            if (unAttributes == null) return null;

            Match match = Regex.Match(unAttributes, @"(?:^|\s)" + Regex.Escape(name) + "='(-?[0-9]+)'");
            if (!match.Success) return null;

            return int.TryParse(match.Groups[1].Value, out int value) ? value : (int?)null;
        }

        /// <summary>
        /// The string value of <paramref name="name"/> on the <c>&lt;un&gt;</c> attribute run, or
        /// <c>null</c> when the attribute is absent.
        /// </summary>
        /// <remarks>
        /// <para><b>An empty value returns an empty string, not <c>null</c>.</b> That distinction is
        /// load-bearing for <c>res</c>: <c>RRContentPlan</c> authors <c>res=""</c> on purpose to say
        /// "this trigger has no companion gun", and <c>UnitTrigger.setDamager</c> branches on it
        /// (<c>:173</c>). Folding it into <c>null</c> would work by accident today and stop working the
        /// moment a caller tests for "absent".</para>
        /// <para>The same leading anchor as <see cref="ReadInt"/>, for the same reason.</para>
        /// </remarks>
        private static string ReadString(string unAttributes, string name)
        {
            if (unAttributes == null) return null;

            Match match = Regex.Match(
                unAttributes, @"(?:^|\s)" + Regex.Escape(name) + "='([^']*)'");
            if (!match.Success) return null;

            return match.Groups[1].Value;
        }

        /// <summary>
        /// The attribute text of this unit's <c>&lt;param&gt;</c> element, or <c>null</c> when it has
        /// none.
        /// </summary>
        /// <remarks>
        /// <c>&lt;param\s</c> rather than <c>&lt;param\b</c>: every one of the 148 rows that has a
        /// <c>&lt;param&gt;</c> node writes at least one attribute, so the looser anchor buys nothing
        /// here and the stricter one cannot be fooled by a hypothetical <c>&lt;params&gt;</c>.
        /// </remarks>
        private static string ParamAttributes(string unitContent)
        {
            if (string.IsNullOrEmpty(unitContent)) return null;

            Match paramMatch = Regex.Match(unitContent, @"<param\s+([^>]*)/>");
            return paramMatch.Success ? paramMatch.Groups[1].Value : null;
        }

        /// <summary>
        /// The attribute text of this unit's <c>&lt;un&gt;</c> element, or <c>null</c> when it has none.
        /// </summary>
        /// <remarks>
        /// Shared by every read above so the anchor is decided once rather than four times.
        ///
        /// <para><c>&lt;un\b</c>, not <c>&lt;un\s</c>: a word boundary also admits <c>&lt;un/&gt;</c> and
        /// <c>&lt;un&gt;</c>, while still refusing <c>&lt;unit вЂ¦&gt;</c> вЂ” between <c>n</c> and <c>i</c>
        /// there is no boundary. All 52 nodes in <c>AllData.as</c> are self-closing today, but AS3 is E4X,
        /// where <c>&lt;un&gt;</c> and <c>&lt;un/&gt;</c> are equivalent, so the looser anchor costs
        /// nothing and cannot silently skip a row.</para>
        /// </remarks>
        private static string UnAttributes(string unitContent)
        {
            if (string.IsNullOrEmpty(unitContent)) return null;

            Match unMatch = Regex.Match(unitContent, @"<un\b([^>]*)>");
            return unMatch.Success ? unMatch.Groups[1].Value : null;
        }

        /// <summary>
        /// True when <paramref name="unAttributes"/> declares <paramref name="name"/> at all вЂ” AS3's
        /// <c>node.@x.length()</c> presence test, with the value deliberately ignored.
        /// </summary>
        /// <remarks>
        /// <c>(?:^|\s)</c> is not decoration: it is what stops <c>stay='вЂ¦'</c> from also matching the tail
        /// of a hypothetical <c>xstay='вЂ¦'</c>. No such attribute exists today; the anchor keeps that true.
        /// <see cref="Regex.Escape"/> is belt-and-braces вЂ” every name passed in is <c>[a-z]+</c> вЂ” but the
        /// helper is the one place a caller could hand it something else, and a mis-escaped name would
        /// silently match the wrong attribute rather than fail.
        /// </remarks>
        private static bool Declares(string unAttributes, string name)
        {
            if (unAttributes == null) return false;

            return Regex.IsMatch(unAttributes, @"(?:^|\s)" + Regex.Escape(name) + "='");
        }

        /// <summary>
        /// True when <paramref name="attributes"/> declares <paramref name="name"/> with a positive
        /// integer value. The <c>&lt;param&gt;</c> family flags use this shape (see
        /// <c>UnitDataImporter.ParseParams</c>), and <see cref="ParseMech"/>/<see cref="ParseNonLiving"/>
        /// must read the same way or a re-import and this helper would disagree.
        /// </summary>
        private static bool DeclaresPositive(string attributes, string name)
        {
            if (attributes == null) return false;

            Match match = Regex.Match(
                attributes, @"(?:^|\s)" + Regex.Escape(name) + "='(-?[0-9]+)'");
            return match.Success && int.TryParse(match.Groups[1].Value, out int value) && value > 0;
        }
    }
}
