using System;

namespace PFE.Systems.RPG
{
    /// <summary>
    /// The decisions inside AS3 <c>Pers.autoPump()</c> (<c>Pers.as:1326-1391</c>) — the engine behind
    /// the "Random skills" new-game rule (<c>opt.rndpump</c>, <c>Pers.as:671-673</c>).
    ///
    /// <para><b>Why the dice are here and the mutation is not.</b> The oracle's loop reads and writes
    /// <c>Pers</c> directly, so it can only ever be exercised by starting a game and watching. Every
    /// probability in it (20 % post-skill branch, 50/50 one-or-two points, 15 % three) is a constant a
    /// reader needs to be able to check, and every clamp is a place a port drifts. Keeping the
    /// arithmetic in a pure class means a fixture can pin the thresholds and the clamps against the
    /// oracle's text; <c>CharacterStats.AutoPump</c> keeps only the loop and the mutations.</para>
    ///
    /// <para><b>The rules, in the oracle's own terms</b> (<c>Pers.as:1334-1391</c>):</para>
    /// <list type="number">
    /// <item>While a skill point remains: build the pool of non-post skills below 20. If that pool is
    /// empty, <i>or</i> the character is level 20+ and a roll is under 0.2, rebuild the pool from the
    /// post skills below 100 instead. An empty pool ends the loop.</item>
    /// <item>Pick uniformly from the pool; grant 2 points on a roll under 0.5, else 1; a second roll
    /// under 0.15 upgrades it to 3.</item>
    /// <item>Clamp to the points left and to the skill's own cap (20 normal, 100 post).</item>
    /// <item>When the skills are done, spend every perk point on a uniformly chosen
    /// <b>player-selectable</b> perk whose prerequisites are met.</item>
    /// </list>
    /// </summary>
    public static class AutoPumpRules
    {
        /// <summary>AS3 <c>Pers.maxSkLvl</c> (<c>Pers.as:11</c>).</summary>
        public const int MaxSkillLevel = 20;

        /// <summary>AS3 <c>Pers.maxPostSkLvl</c> (<c>Pers.as:13</c>).</summary>
        public const int MaxPostSkillLevel = 100;

        /// <summary>AS3 <c>Pers.postPersLevel</c> (<c>Pers.as:17</c>) — from this level the post-skill
        /// pool can be drawn from even while normal skills remain.</summary>
        public const int PostLevelThreshold = 20;

        /// <summary>AS3's <c>Math.random() &lt; 0.2</c> on the post-skill branch (<c>:1344</c>).</summary>
        public const float PostSkillChance = 0.2f;

        /// <summary>AS3's <c>Math.random() &lt; 0.5 ? 2 : 1</c> (<c>:1359</c>).</summary>
        public const float TwoPointChance = 0.5f;

        /// <summary>AS3's <c>Math.random() &lt; 0.15</c> upgrade to three points (<c>:1360-1363</c>).</summary>
        public const float ThreePointChance = 0.15f;

        /// <summary>AS3's <c>_loc1_ = 1000</c> skill-loop guard (<c>:1333</c>).</summary>
        public const int SkillIterationGuard = 1000;

        /// <summary>AS3's <c>_loc1_ = 100</c> perk-loop guard (<c>:1378</c>).</summary>
        public const int PerkIterationGuard = 100;

        /// <summary>
        /// Which pool this iteration draws from — <c>:1344</c>:
        /// <c>if(pool.length == 0 || level &gt;= postPersLevel &amp;&amp; Math.random() &lt; 0.2)</c>.
        ///
        /// <para><b>The short-circuit is load-bearing.</b> The oracle only rolls the 20 % when the
        /// normal pool is non-empty, so an empty pool never consumes a random number. Reproducing that
        /// matters because the roll is part of one ordered stream: a port that rolled first and then
        /// checked would desynchronise every later draw in the run.</para>
        /// </summary>
        public static bool UsePostSkillPool(int level, int normalPoolCount, Func<float> nextRoll)
        {
            if (normalPoolCount == 0) return true;
            if (level < PostLevelThreshold) return false;
            return nextRoll() < PostSkillChance;
        }

        /// <summary>
        /// AS3's point roll (<c>:1359-1363</c>): <c>amount = roll &lt; 0.5 ? 2 : 1</c>, then
        /// <c>if (roll2 &lt; 0.15) amount = 3</c>. Two draws, in that order.
        /// </summary>
        public static int RollAmount(float twoOrOneRoll, float threePointRoll)
        {
            int amount = twoOrOneRoll < TwoPointChance ? 2 : 1;
            if (threePointRoll < ThreePointChance) amount = 3;
            return amount;
        }

        /// <summary>
        /// AS3's clamp (<c>:1364-1371</c>): <c>Math.min(skillPoint, amount, cap - current)</c>. Returns
        /// a value &lt;= 0 when the skill is already at its cap, which the caller must treat as "pick
        /// again" rather than "grant zero".
        /// </summary>
        public static int ClampAmount(int pointsLeft, int amount, int currentLevel, int maxLevel)
        {
            return Math.Min(pointsLeft, Math.Min(amount, maxLevel - currentLevel));
        }

        /// <summary>
        /// A uniform index in <c>[0, count)</c> from a <c>[0,1)</c> roll, clamped so a generator that
        /// can return 1.0 (none in this port, but the guard is cheap) cannot index past the end.
        /// </summary>
        public static int PickIndex(float roll, int count)
        {
            if (count <= 0) return -1;
            int index = (int)(roll * count);
            if (index < 0) return 0;
            return index >= count ? count - 1 : index;
        }
    }
}
