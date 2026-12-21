using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// Family-node inheritance for unit definitions — the port of the double
    /// <c>getXmlParam(parentId); super.getXmlParam();</c> call in <c>UnitRaider.as:298-303</c>.
    ///
    /// <para>Walks the <c>parentId</c> chain (depth capped at 8) and merges each inherited element's
    /// attributes root-first so the variant's own attributes always win. Lives in <c>PFE.Data</c> so
    /// the importer and the EditMode tests share the exact same merge and field parsers.</para>
    /// </summary>
    public static class UnitFamilyInheritance
    {
        public const int MaxParentDepth = 8;

        /// <summary>AS3 <c>Unit.levitAttack</c> (<c>Unit.as:200</c>) — the field default is 1.</summary>
        public const float DefaultLevitAttack = 1f;

        private static readonly string[] InheritedElements = { "move", "comb", "vis", "un", "param" };

        /// <summary>Read <c>parent='…'</c> from a unit node's opening tag, or null when absent.</summary>
        public static string ReadParentId(string nodeContent)
        {
            if (string.IsNullOrEmpty(nodeContent)) return null;

            Match unit = Regex.Match(nodeContent, @"<unit\b([^>]*)>");
            if (!unit.Success) return null;

            Match parent = Regex.Match(unit.Groups[1].Value, @"(?:^|\s)parent='([^']+)'");
            return parent.Success ? parent.Groups[1].Value : null;
        }

        /// <summary>
        /// The node chain from the root ancestor to <paramref name="ownContent"/>, capped at
        /// <see cref="MaxParentDepth"/> ancestors. Cycles and missing parents terminate the walk.
        /// </summary>
        public static List<string> BuildNodeChain(
            string unitId,
            string parentId,
            string ownContent,
            IReadOnlyDictionary<string, string> nodeContents)
        {
            var chain = new List<string>();

            if (!string.IsNullOrEmpty(ownContent))
            {
                chain.Add(ownContent);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(unitId))
            {
                seen.Add(unitId);
            }

            string currentParent = !string.IsNullOrEmpty(parentId)
                ? parentId
                : ReadParentId(ownContent);

            for (int depth = 0; depth < MaxParentDepth && !string.IsNullOrEmpty(currentParent); depth++)
            {
                if (!seen.Add(currentParent)) break;
                if (nodeContents == null ||
                    !nodeContents.TryGetValue(currentParent, out string parentContent) ||
                    string.IsNullOrEmpty(parentContent))
                {
                    break;
                }

                chain.Add(parentContent);
                currentParent = ReadParentId(parentContent);
            }

            chain.Reverse();
            return chain;
        }

        /// <summary>The attribute text of one element inside a node, or null when the node has none.</summary>
        public static string ReadElementAttributes(string nodeContent, string element)
        {
            if (string.IsNullOrEmpty(nodeContent) || string.IsNullOrEmpty(element)) return null;

            Match match = Regex.Match(nodeContent, "<" + Regex.Escape(element) + @"\b([^>]*?)/?>");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Merge attribute blocks in order, with later blocks overriding earlier ones — the oracle's
        /// family-first, own-node-second order.
        /// </summary>
        public static string MergeAttributeBlocks(IReadOnlyList<string> blocks)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var order = new List<string>();

            for (int i = 0; i < blocks.Count; i++)
            {
                string block = blocks[i];
                if (string.IsNullOrEmpty(block)) continue;

                foreach (Match match in Regex.Matches(block, @"([A-Za-z_][A-Za-z0-9_]*)='([^']*)'"))
                {
                    string name = match.Groups[1].Value;
                    if (!values.ContainsKey(name)) order.Add(name);
                    values[name] = match.Groups[2].Value;
                }
            }

            var builder = new StringBuilder();
            for (int i = 0; i < order.Count; i++)
            {
                string name = order[i];
                builder.Append(' ').Append(name).Append("='").Append(values[name]).Append('\'');
            }

            return builder.ToString();
        }

        /// <summary>
        /// Build synthetic unit content carrying the merged <c>move</c>, <c>comb</c>, <c>vis</c>,
        /// <c>un</c> and <c>param</c> tags for the unit's family chain.
        /// </summary>
        public static string BuildMergedContent(
            string unitId,
            string parentId,
            string ownContent,
            IReadOnlyDictionary<string, string> nodeContents)
        {
            // The chain is resolved through UnitExtrasParser.BuildFamilyFirstChain so the importer and
            // these helpers agree on one walk: it honours the explicit `parent=` chain AND the implicit
            // family parents the bloat variants rely on (bloat7..bloat10 -> bloat). BuildNodeChain is
            // kept for callers that only have an explicit parent id.
            var explicitParents = new Dictionary<string, string>(StringComparer.Ordinal);
            if (nodeContents != null)
            {
                foreach (KeyValuePair<string, string> entry in nodeContents)
                {
                    string declared = ReadParentId(entry.Value);
                    if (!string.IsNullOrEmpty(declared)) explicitParents[entry.Key] = declared;
                }
            }
            if (!string.IsNullOrEmpty(parentId)) explicitParents[unitId] = parentId;

            List<string> chain = UnitExtrasParser.BuildFamilyFirstChain(
                unitId, ownContent, nodeContents, explicitParents);
            var builder = new StringBuilder();
            var blocks = new List<string>();

            for (int elementIndex = 0; elementIndex < InheritedElements.Length; elementIndex++)
            {
                string element = InheritedElements[elementIndex];
                blocks.Clear();

                for (int chainIndex = 0; chainIndex < chain.Count; chainIndex++)
                {
                    string attributes = ReadElementAttributes(chain[chainIndex], element);
                    if (!string.IsNullOrEmpty(attributes))
                    {
                        blocks.Add(attributes);
                    }
                }

                if (blocks.Count == 0) continue;

                builder.Append('\n')
                    .Append('<').Append(element).Append(MergeAttributeBlocks(blocks)).Append("/>");
            }

            return builder.ToString();
        }

        /// <summary>Integer attribute value, or null when absent or not an integer.</summary>
        public static int? ParseIntAttribute(string attributes, string name)
        {
            string raw = ParseStringAttribute(attributes, name);
            if (raw == null) return null;

            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value
                : (int?)null;
        }

        /// <summary>Invariant-culture float attribute value, or null when absent or not a number.</summary>
        public static float? ParseFloatAttribute(string attributes, string name)
        {
            string raw = ParseStringAttribute(attributes, name);
            if (raw == null) return null;

            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                ? value
                : (float?)null;
        }

        /// <summary>String attribute value, or null when the attribute is absent.</summary>
        public static string ParseStringAttribute(string attributes, string name)
        {
            if (string.IsNullOrEmpty(attributes) || string.IsNullOrEmpty(name)) return null;

            Match match = Regex.Match(
                attributes, @"(?:^|\s)" + Regex.Escape(name) + "='([^']*)'");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Parse a <c>&lt;vis telecolor&gt;</c> value — <c>0xRRGGBB</c> or <c>0xAARRGGBB</c>.
        /// </summary>
        public static bool TryParseHexColor(string raw, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrEmpty(raw)) return false;

            string hex = raw.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                hex = hex.Substring(2);
            }
            else if (hex.StartsWith("#", StringComparison.Ordinal))
            {
                hex = hex.Substring(1);
            }

            if (hex.Length != 6 && hex.Length != 8) return false;

            if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
            {
                return false;
            }

            float a = hex.Length == 8 ? ((value >> 24) & 0xFF) / 255f : 1f;
            float r = ((value >> 16) & 0xFF) / 255f;
            float g = ((value >> 8) & 0xFF) / 255f;
            float b = (value & 0xFF) / 255f;
            color = new Color(r, g, b, a);
            return true;
        }

        /// <summary>
        /// Apply the inherited <c>move</c>/<c>comb</c>/<c>vis</c>/<c>un</c>/<c>param</c> fields the
        /// shipped unit assets carry. The importer writes these from the same merged content; the
        /// method is public so the EditMode tests can assert the parse without the Editor assembly.
        /// </summary>
        public static void ApplyToDefinition(UnitDefinition unit, string mergedContent)
        {
            if (unit == null || string.IsNullOrEmpty(mergedContent)) return;

            string moveAttributes = ReadElementAttributes(mergedContent, "move");
            if (moveAttributes != null)
            {
                int? wallDamage = ParseIntAttribute(moveAttributes, "damwall");
                if (wallDamage.HasValue) unit.wallDamage = Mathf.Max(0, wallDamage.Value);

                float? brake = ParseFloatAttribute(moveAttributes, "brake");
                if (brake.HasValue) unit.braking = brake.Value;
            }

            string combAttributes = ReadElementAttributes(mergedContent, "comb");
            if (combAttributes != null)
            {
                float? skill = ParseFloatAttribute(combAttributes, "skill");
                if (skill.HasValue) unit.skill = skill.Value;

                float? levitAttack = ParseFloatAttribute(combAttributes, "levitatk");
                if (levitAttack.HasValue) unit.levitAttack = levitAttack.Value;

                float? armourQuality = ParseFloatAttribute(combAttributes, "aqual");
                if (armourQuality.HasValue) unit.armourQuality = armourQuality.Value;
            }

            string visAttributes = ReadElementAttributes(mergedContent, "vis");
            if (visAttributes != null)
            {
                int? noise = ParseIntAttribute(visAttributes, "noise");
                if (noise.HasValue) unit.noiseRun = noise.Value;

                string telecolor = ParseStringAttribute(visAttributes, "telecolor");
                if (!string.IsNullOrEmpty(telecolor) &&
                    TryParseHexColor(telecolor, out Color teleportColor))
                {
                    unit.teleportColor = teleportColor;
                }
            }

            int? aiDistance = UnitExtrasParser.ParseAiDistance(mergedContent);
            if (aiDistance.HasValue) unit.aiDistance = aiDistance.Value;

            if (UnitExtrasParser.ParseHasGrenades(mergedContent)) unit.hasGrenades = true;

            int? blood = UnitExtrasParser.ParseBlood(mergedContent);
            if (blood.HasValue) unit.bloodType = (BloodType)blood.Value;

            string hero = UnitExtrasParser.ParseHero(mergedContent);
            if (!string.IsNullOrEmpty(hero)) unit.heroType = hero;

            if (UnitExtrasParser.ParseHasHeroBonus(mergedContent)) unit.hasHeroBonus = true;
            if (UnitExtrasParser.ParseIzvrat(mergedContent)) unit.izvrat = true;

            bool? invulnerable = UnitExtrasParser.ParseInvulnerable(mergedContent);
            if (invulnerable.HasValue) unit.isInvulnerable = invulnerable.Value;

            bool? npc = UnitExtrasParser.ParseIsNpc(mergedContent);
            if (npc.HasValue) unit.isNpc = npc.Value;

            int? activateTrap = UnitExtrasParser.ParseActivateTrap(mergedContent);
            if (activateTrap.HasValue)
            {
                unit.activateTrap = activateTrap.Value;
                unit.canActivateTraps = activateTrap.Value > 0;
            }
        }
    }
}
