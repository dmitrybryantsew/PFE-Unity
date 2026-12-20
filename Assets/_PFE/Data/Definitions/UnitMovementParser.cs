using System.Globalization;
using System.Text.RegularExpressions;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// Reads the three <c>&lt;move&gt;</c> attributes the unit importer needs but that had no reader
    /// before — <c>damwall</c>, <c>plav</c>, <c>levitaccel</c> — plus <c>levit_max</c>, which already
    /// had one.
    ///
    /// <para><b>Why this lives in <c>PFE.Data</c> and not in the importer.</b> Same reason as
    /// <see cref="UnitExtrasParser"/> and <see cref="UnitVulnerabilityParser"/>: <c>PFE.Tests</c>
    /// references <c>PFE.Data</c> but not <c>PFE.Editor</c>, so a parse that lives only inside
    /// <c>UnitDataImporter</c> can only be tested by running Unity. These four reads share a node and a
    /// shape and are exactly the kind of "computed then dropped" value that goes wrong silently.</para>
    ///
    /// <para><b>Every method returns <c>null</c> for "the row is silent".</b> That is deliberate and
    /// matches AS3, which wraps each assignment in <c>if(node.@x.length())</c>
    /// (<c>Unit.as:1070-1116</c>): an absent attribute must leave the definition's own default rather
    /// than writing a zero. <c>0</c> is a legal authored value for all four (<c>plav='0'</c> is the
    /// whole point of the attribute, and <c>levitaccel='0'</c> is on <c>roller</c>), so a plain
    /// "default to 0" helper would erase real data.</para>
    /// </summary>
    public static class UnitMovementParser
    {
        /// <summary>
        /// AS3 <c>Unit.damWall</c> — <c>&lt;move damwall='N'&gt;</c> (<c>Unit.as:1114-1116</c>), the
        /// wall-slam damage coefficient read by <c>Unit.damageWall</c>. Authored on 15 robot/turret
        /// rows, from <c>10</c> (mtrap) to <c>90</c> (sentinel). <c>null</c> = not authored.
        /// </summary>
        public static int? ParseWallDamage(string unitContent)
        {
            string value = ReadMoveAttribute(unitContent, "damwall");
            return value != null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : (int?)null;
        }

        /// <summary>
        /// AS3 <c>Unit.plav</c> — <c>&lt;move plav='0'&gt;</c> (<c>Unit.as:1086-1089</c>), the swim
        /// flag. <c>false</c> is authored on the eight ground robots (<c>robobrain</c>, <c>protect</c>,
        /// <c>gutsy</c>, <c>eqd</c>, <c>protect1</c>, <c>gutsy1</c>, <c>sentinel</c>, <c>msp</c>);
        /// every other row keeps AS3's declared default of <c>true</c> (<c>Unit.as:426</c>).
        /// <c>null</c> = not authored.
        /// </summary>
        public static bool? ParseCanSwim(string unitContent)
        {
            string value = ReadMoveAttribute(unitContent, "plav");
            if (value == null || !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                return null;
            }

            return parsed > 0f;
        }

        /// <summary>
        /// AS3 <c>Unit.levit_max</c> — <c>&lt;move levit_max='N'&gt;</c> (<c>Unit.as:1098-1101</c>),
        /// the telekinetic hold budget in ticks. <c>0</c> means unlimited, which is why an absent
        /// attribute and an authored zero are the same answer here — but the raw presence is still
        /// returned as <c>null</c> so the importer can leave the field alone. <c>null</c> = not
        /// authored.
        /// </summary>
        public static float? ParseLevitationMax(string unitContent)
        {
            string value = ReadMoveAttribute(unitContent, "levit_max");
            return value != null && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : (float?)null;
        }

        /// <summary>
        /// AS3 <c>Unit.levitaccel</c> — <c>&lt;move levitaccel='N'&gt;</c>
        /// (<c>Unit.as:1102-1105</c>), the horizontal drift acceleration every flying archetype adds
        /// while hovering (<c>UnitAIRobot.as:427-432</c> and thirteen siblings). The field declares
        /// <c>1.6</c>, and the data authors <c>0</c> through <c>1.6</c>. <c>null</c> = not authored.
        /// </summary>
        public static float? ParseLevitationAcceleration(string unitContent)
        {
            string value = ReadMoveAttribute(unitContent, "levitaccel");
            return value != null && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : (float?)null;
        }

        /// <summary>
        /// The value of <paramref name="name"/> on the unit's self-closing <c>&lt;move …/&gt;</c> node,
        /// or <c>null</c> when the row has no <c>&lt;move&gt;</c> or does not author the attribute.
        ///
        /// <para>The leading <c>(?:^|\s)</c> is load-bearing for the same reason it is in
        /// <see cref="UnitExtrasParser"/>: <c>accel='</c> is a suffix of <c>levitaccel='</c>, and that
        /// exact collision is what made eight units import their levitation acceleration as their
        /// ground acceleration. Any future <c>…damwall='</c> would hit the same trap.</para>
        /// </summary>
        private static string ReadMoveAttribute(string unitContent, string name)
        {
            if (string.IsNullOrEmpty(unitContent)) return null;

            Match moveMatch = Regex.Match(unitContent, @"<move\s+([^>]*)/>");
            if (!moveMatch.Success) return null;

            Match attribute = Regex.Match(
                moveMatch.Groups[1].Value,
                @"(?:^|\s)" + Regex.Escape(name) + @"='(-?[0-9]+(?:\.[0-9]+)?)'");
            return attribute.Success ? attribute.Groups[1].Value : null;
        }
    }
}
