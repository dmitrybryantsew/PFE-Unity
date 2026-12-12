using System;
using System.Collections.Generic;

namespace PFE.Sim.RPG
{
    /// <summary>Which family of healing item is being chosen.</summary>
    public enum PotionNeed
    {
        /// <summary><c>usePotion()</c> with no id — <c>@heal == "hp"</c> rows.</summary>
        Health = 0,

        /// <summary><c>usePotion("mana")</c> — <c>@heal == "mana"</c> rows.</summary>
        Mana = 1,

        /// <summary><c>getMed(1|2|3)</c> — <c>@heal == "organ"</c> rows.</summary>
        Organ = 2,
    }

    /// <summary>
    /// One <c>&lt;item&gt;</c> row as the medicine selector sees it. Numbers are the <b>raw</b> XML
    /// attributes; the rule applies <c>healMult</c> itself, because forgetting to is the defect this
    /// struct exists to prevent.
    /// </summary>
    public readonly struct PotionCandidate
    {
        /// <summary><c>@id</c>.</summary>
        public readonly string Id;

        /// <summary><c>@heal</c> — <c>"hp"</c>, <c>"mana"</c>, <c>"organ"</c>, or something else
        /// (rad/poison/cut/blood/pet/detoxin), which no selector here ever picks.</summary>
        public readonly string Heal;

        /// <summary><c>@hhp</c>, 0 when absent.</summary>
        public readonly float Hhp;

        /// <summary><c>@hhplong</c>, 0 when absent.</summary>
        public readonly float Hhplong;

        /// <summary><c>@hmana</c>, 0 when absent.</summary>
        public readonly float Hmana;

        /// <summary><c>@horgan</c>, 0 when absent.</summary>
        public readonly float Horgan;

        /// <summary><c>@minmed</c> as an int, 0 when absent. Only the organ selector reads it.</summary>
        public readonly int MinMedic;

        /// <summary><c>items[id].kol</c> — how many the player is carrying.</summary>
        public readonly int Held;

        public PotionCandidate(string id, string heal, float hhp, float hhplong, float hmana,
            float horgan, int minMedic, int held)
        {
            Id = id;
            Heal = heal;
            Hhp = hhp;
            Hhplong = hhplong;
            Hmana = hmana;
            Horgan = horgan;
            MinMedic = minMedic;
            Held = held;
        }
    }

    /// <summary>
    /// The "best potion" selector — AS3 <c>Invent.usePotion()</c> with no id
    /// (<c>Invent.as:231-260</c>), <c>usePotion("mana")</c> (<c>:268-296</c>) and <c>Invent.getMed</c>
    /// (<c>:152-196</c>).
    ///
    /// <para><b>All three are the same rule with three different numbers, and that is why this is one
    /// function.</b> Each iterates <c>AllData.d.item</c> in document order, keeps the row whose healing
    /// value is <i>closest</i> to what the player is missing, and takes the first on a tie. The
    /// differences are only: which <c>@heal</c> value admits a row, what "how much is missing" means,
    /// and one bias.</para>
    ///
    /// <para><b>The four details a naive port gets wrong, in order of how silently they fail:</b></para>
    /// <list type="number">
    /// <item><b><c>@hhplong</c> counts toward the health value.</b> <c>usePotion</c> adds both halves
    /// (<c>:236-243</c>), so <c>pot1</c> is worth 100 raw, not 40. A selector that looked at
    /// <c>@hhp</c> alone would hand a nearly-full player the biggest potion in the bag.</item>
    /// <item><b><c>healMult</c> is applied, <c>healManaMult</c> is not.</b> The health value is
    /// <c>(@hhp + @hhplong) * healMult</c> (<c>:239,242</c>); the mana value is <b>bare</b>
    /// <c>@hmana</c> (<c>:286</c>). That is not an oversight in the oracle — <c>healManaMult</c>
    /// exists and is simply not read here.</item>
    /// <item><b>The organ selector's <c>+ 25</c> sits <i>inside</i> the absolute value.</b>
    /// <c>Math.abs(horgan - need + 25)</c> (<c>:179</c>) is <c>|horgan - (need - 25)|</c>: the game
    /// deliberately picks a stim that heals <i>slightly less</i> than the deficit, so a nearly-whole
    /// organ does not burn a 1000-point surgeon kit. Moving the 25 outside — the "obvious" reading —
    /// makes it prefer the <i>largest</i> kit instead.</item>
    /// <item><b><c>minmed</c> gates the organ selector only.</b> <c>@minmed</c> absent means "any
    /// Medic level"; otherwise the player's <c>medic</c> must reach it (<c>:179</c>). The health and
    /// mana selectors ignore it entirely, because the refusal for those is the caller's
    /// <c>minmed</c> check inside <c>usePotion</c>.</item>
    /// </list>
    ///
    /// <para><b>The <c>10000</c> sentinel is kept.</b> AS3 seeds <c>minRazn = 10000</c> and requires
    /// <c>razn &lt; minRazn</c>, so a row whose distance is <i>exactly</i> 10000 is never picked and a
    /// family with no close row returns "". No shipped row is within an order of magnitude of that, so
    /// it is unreachable in practice — but it is the oracle's answer for "nothing suitable", and the
    /// caller prints <c>noSuitablePot</c> on it.</para>
    ///
    /// <para><b>Unity-free on purpose</b> (it lives in <c>PFE.Sim</c>), so the wall can pin the
    /// tie-break, the bias and the scaling without a bag, a player or a frame loop.
    /// <c>PlayerInventory</c> builds the candidate list and carries out the answer.</para>
    /// </summary>
    public static class PotionChoiceRules
    {
        /// <summary>
        /// AS3's <c>minRazn</c> seed — a row must be <b>strictly</b> closer than this to be chosen
        /// (<c>Invent.as:175,236,281</c>). See the class remarks for why it is kept.
        /// </summary>
        public const float Unreachable = 10000f;

        /// <summary>
        /// The organ selector's bias, <c>Math.abs(horgan - need + 25)</c> — see behaviour 3.
        /// </summary>
        public const float OrganBias = 25f;

        /// <summary>
        /// What the player is still missing, after the potion bank is taken into account —
        /// <c>need1 - gg.healhp</c>, i.e. <c>maxhp - hp - rad - healhp</c>
        /// (<c>Invent.as:219-220</c>).
        ///
        /// <para><b>The <c>healhp</c> term is the one that matters.</b> A bank already draining is
        /// health the player is going to get; counting it again would have the selector hand out a
        /// second potion for a deficit that is already covered. It is also the only place in the game
        /// where the bank changes a <i>decision</i> rather than a number.</para>
        /// </summary>
        public static float HealthNeed(float maxHp, float hp, float rad, float bank)
            => maxHp - hp - rad - bank;

        /// <summary>
        /// <c>if(ci == null &amp;&amp; need2 &lt; 1)</c> — the refusal that stops the auto-selector
        /// consuming a potion when there is nothing to heal (<c>Invent.as:221-230</c>). Strict: a need
        /// of exactly 1 is still a need.
        /// </summary>
        public static bool CanAutoHeal(float need) => need >= 1f;

        /// <summary>
        /// The closest-held item of <paramref name="need"/>'s family, or <see cref="string.Empty"/>
        /// when the player holds nothing suitable — AS3 returns <c>""</c> and the caller prints
        /// <c>noSuitablePot</c>.
        /// </summary>
        /// <param name="items">Every <c>&lt;item&gt;</c> row, in document order. The order is
        /// load-bearing: it decides ties.</param>
        /// <param name="need">Which family to choose from.</param>
        /// <param name="amount">What the player is missing, in the family's own units — the health
        /// value from <see cref="HealthNeed"/>, the mana-organ deficit, or the wounded organ's
        /// deficit.</param>
        /// <param name="healMult"><c>Pers.healMult</c>; applied to the health family only.</param>
        /// <param name="medic"><c>Pers.medic</c>; the organ family's <c>@minmed</c> gate.</param>
        public static string Nearest(IReadOnlyList<PotionCandidate> items, PotionNeed need,
            float amount, float healMult, int medic)
        {
            if (items == null) return string.Empty;

            // `Math.abs(horgan - need + 25)` — the bias is part of the target, not of the result.
            float target = need == PotionNeed.Organ ? amount - OrganBias : amount;

            string best = string.Empty;
            float bestDistance = Unreachable;

            for (int i = 0; i < items.Count; i++)
            {
                PotionCandidate row = items[i];

                // `this.items[pot.@id].kol > 0` — held only. A row the player has none of is not a
                // candidate however well it fits.
                if (row.Held <= 0) continue;

                if (!Admits(row, need, medic)) continue;

                float value;
                if (need == PotionNeed.Health)
                {
                    // Both halves, scaled — behaviours 1 and 2.
                    value = (row.Hhp + row.Hhplong) * healMult;
                }
                else if (need == PotionNeed.Mana)
                {
                    // Bare `@hmana` — `healManaMult` is deliberately not applied here.
                    value = row.Hmana;
                }
                else
                {
                    value = row.Horgan;
                }

                float distance = Math.Abs(value - target);

                // Strict `<`: on a tie the FIRST row in document order wins, which is the oracle's
                // answer and the only thing keeping the choice stable across runs.
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = row.Id;
                }
            }

            return best ?? string.Empty;
        }

        /// <summary>
        /// Whether a row belongs to <paramref name="need"/>'s family — the <c>@heal</c> test plus, for
        /// organs, the <c>@minmed</c> gate.
        /// </summary>
        private static bool Admits(PotionCandidate row, PotionNeed need, int medic)
        {
            if (need == PotionNeed.Health) return row.Heal == "hp";
            if (need == PotionNeed.Mana) return row.Heal == "mana";
            if (row.Heal != "organ") return false;

            // `(_loc6_.@minmed.length() == 0 || _loc6_.@minmed <= this.gg.pers.medic)` — absent means
            // "no requirement", which is why the port's 0 stands for absent rather than for "needs
            // Medic 0" (those are the same answer, so the distinction is only in the reading).
            return row.MinMedic <= 0 || row.MinMedic <= medic;
        }
    }
}
