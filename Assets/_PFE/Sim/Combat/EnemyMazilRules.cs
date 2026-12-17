using System;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// AS3 <c>mazil</c> shot-spread penalties for enemies, expressed as stateless rules.
    /// </summary>
    /// <remarks>
    /// <para><b>Oracle mapping.</b> The base raider arm is <c>UnitRaider.as:1507-1516</c>: inside
    /// <c>else if(attackerType == 2 &amp;&amp; isLaz == 0)</c>, a non-sniper gets
    /// <c>mazil = aiState == 4 ? 5 : 16</c> and a levitating unit (<c>levit &gt; 0</c>) gets
    /// <c>mazil = 25</c>. The three attack-overriding families repeat that first assignment
    /// unconditionally on <c>!sniper</c> and <c>aiState</c> — <c>UnitEncl.as:81</c>,
    /// <c>UnitMerc.as:122</c> and <c>UnitRanger.as:45</c> — with no <c>attackerType</c> gate and no
    /// levitation clause. <c>UnitBossRaider.as:517</c> writes <c>mazil = 10</c> once in its
    /// <c>aiState == 3</c> firing arm.</para>
    ///
    /// <para><b>Intentional divergence — stateless reset after levitation.</b> AS3 keeps <c>mazil</c>
    /// on the unit, and for a sniper raider or zebra the <c>!sniper</c> branch never runs, so nothing
    /// overwrites <c>mazil = 25</c> once <c>levit</c> returns to zero: the value latches permanently.
    /// This port derives the value from the current state on every query instead, so the penalty
    /// drops back to <c>0</c> for snipers when levitation ends. That reset is deliberate — spread
    /// should follow the live state rather than remember the last levitation.</para>
    ///
    /// <para><b>Boss latch is explicit.</b> <see cref="BossRaider"/> takes the previous value and
    /// only overwrites it in state 3, so the <c>10</c> persists across states 4 and 5 as AS3's
    /// persistent field does. <c>BossRaiderBrain</c> clears it on (re-)initialization.</para>
    /// </remarks>
    public static class EnemyMazilRules
    {
        public const float DefaultMazil = 0f;
        public const int HoldAiState = 4;
        public const float HoldMazil = 5f;
        public const float MovingMazil = 16f;
        public const float LevitatingMazil = 25f;
        public const int BossFiringAiState = 3;
        public const float BossRaiderMazil = 10f;

        /// <summary>
        /// The <c>mazil</c> for an armed-shooter archetype, dispatching between the base raider arm
        /// (<c>UnitRaider.as:1507-1516</c>), the three attack-overriding families
        /// (<c>UnitEncl.as:81</c>, <c>UnitMerc.as:122</c>, <c>UnitRanger.as:45</c>) and the families
        /// that never write it (<c>necros</c>, and any non-ranged <c>attackerType</c>).
        /// </summary>
        /// <param name="familyId">Archetype family id (<c>raider</c>, <c>slaver</c>, <c>zebra</c>,
        /// <c>encl</c>, <c>merc</c>, <c>ranger</c>, <c>necros</c>).</param>
        /// <param name="isSniper">AS3 <c>sniper</c> — snipers skip the narrow-spread assignment.</param>
        /// <param name="aiState">AS3 <c>aiState</c> (the port's family state); 4 is the holding state.</param>
        /// <param name="attackerType">AS3 <c>attackerType</c>; 2 is the ranged arm that runs the base
        /// raider block.</param>
        /// <param name="levitating">AS3 <c>levit &gt; 0</c>.</param>
        public static float ArmedShooter(
            string familyId, bool isSniper, int aiState, int attackerType, bool levitating)
        {
            if (string.IsNullOrEmpty(familyId)) return DefaultMazil;
            if (string.Equals(familyId, "necros", StringComparison.Ordinal)) return DefaultMazil;

            bool attackOverride =
                string.Equals(familyId, "encl", StringComparison.Ordinal) ||
                string.Equals(familyId, "merc", StringComparison.Ordinal) ||
                string.Equals(familyId, "ranger", StringComparison.Ordinal);

            if (!attackOverride && attackerType != 2) return DefaultMazil;

            return Raider(isSniper, aiState, levitating, levitationRaisesTo25: !attackOverride);
        }

        /// <summary>
        /// The shared raider <c>mazil</c> rule: levitation to <see cref="LevitatingMazil"/> when the
        /// oracle arm applies it, snipers to <see cref="DefaultMazil"/>, otherwise
        /// <see cref="HoldMazil"/> while holding (<c>aiState == 4</c>) and <see cref="MovingMazil"/>
        /// otherwise.
        /// </summary>
        /// <param name="levitationRaisesTo25">
        /// False for the encl/merc/ranger attack overrides, whose own <c>attack()</c> never carries
        /// the levitation clause of <c>UnitRaider.as:1513-1516</c>.
        /// </param>
        public static float Raider(
            bool isSniper, int aiState, bool levitating, bool levitationRaisesTo25)
        {
            if (levitating && levitationRaisesTo25) return LevitatingMazil;
            if (isSniper) return DefaultMazil;
            return aiState == HoldAiState ? HoldMazil : MovingMazil;
        }

        /// <summary>
        /// The boss raider's <c>mazil</c> (<c>UnitBossRaider.as:517</c>): <c>10</c> in the state-3
        /// firing arm, otherwise the previous value — the latch that carries <c>10</c> through states
        /// 4 and 5.
        /// </summary>
        public static float BossRaider(int aiState, float previous)
            => aiState == BossFiringAiState ? BossRaiderMazil : previous;
    }
}
