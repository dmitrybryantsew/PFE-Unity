namespace PFE.Systems.RPG
{
    /// <summary>
    /// The two level-curve numbers the new-game rules change, and nothing else.
    ///
    /// <para><b>Pure on purpose.</b> The effect is applied by cloning the <c>LevelCurve</c> asset
    /// (<c>CharacterStats.ApplyRunRules</c>), and cloning a <c>ScriptableObject</c> is an ECall — so a
    /// fixture that exercised the clone would not run in the offline wall. Splitting the arithmetic out
    /// means the numbers can be pinned against the oracle without an engine, and the clone is left to
    /// the wiring lint.</para>
    ///
    /// <para><b>The oracle's values</b> (<c>Pers.as:665-676</c>): <c>fastxp</c> sets
    /// <c>xpDelta = 3000</c> against a default of 5000 (<c>:37</c>), and <c>hardskills</c> sets
    /// <c>levelSkAdd = 3</c> against a default of 5 (<c>:15</c>). Both are absolute assignments, not
    /// multipliers — a run with the rule gets 3000/3 even if the asset was authored differently.</para>
    /// </summary>
    public static class LevelCurveRules
    {
        /// <summary>AS3 <c>this.xpDelta = 3000</c> under <c>opt.fastxp</c> (<c>Pers.as:665-668</c>).</summary>
        public const int FastXpDelta = 3000;

        /// <summary>AS3 <c>levelSkAdd = 3</c> under <c>opt.hardskills</c> (<c>Pers.as:673-676</c>).</summary>
        public const int SlowLearnerSkillPoints = 3;

        /// <summary>The XP delta this run uses, given the asset's own value and the rule.</summary>
        public static int ResolveXpDelta(int assetXpDelta, bool fasterLevelUps)
        {
            return fasterLevelUps ? FastXpDelta : assetXpDelta;
        }

        /// <summary>The skill points per level this run uses, given the asset's own value and the rule.</summary>
        public static int ResolveSkillPoints(int assetSkillPoints, bool slowLearner)
        {
            return slowLearner ? SlowLearnerSkillPoints : assetSkillPoints;
        }

        /// <summary>
        /// Whether the resolved pair differs from the asset at all — i.e. whether a runtime copy is
        /// needed. False means <c>Curve</c> can keep pointing at the asset itself, which is what the
        /// inspector and every fixture expect.
        /// </summary>
        public static bool NeedsOverride(int assetXpDelta, int assetSkillPoints, bool fasterLevelUps,
            bool slowLearner)
        {
            return ResolveXpDelta(assetXpDelta, fasterLevelUps) != assetXpDelta ||
                   ResolveSkillPoints(assetSkillPoints, slowLearner) != assetSkillPoints;
        }
    }
}
