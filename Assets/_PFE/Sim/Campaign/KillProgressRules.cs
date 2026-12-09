using System;

namespace PFE.Sim.Campaign
{
    /// <summary>
    /// What one enemy death has to tell the campaign, resolved to primitives.
    ///
    /// <para><b>Why a struct and not three side effects.</b> The oracle's death tail
    /// (<c>Unit.as:4483-4520</c>) touches three independent tables — <c>triggers["frag_"+id]</c>,
    /// <c>incQuests(questId)</c> and <c>incQuests("kill_"+dieWeap)</c> — and each has its own guard.
    /// Splitting the <i>decision</i> from the <i>write</i> is what makes the guards testable offline:
    /// <c>AreaTriggerSystem</c> owns the tables, this owns the arithmetic, and a fixture can assert on
    /// the projection without a room, a campaign or a player.</para>
    /// </summary>
    public readonly struct KillProgress
    {
        /// <summary>AS3 <c>"frag_" + this.id</c> — the Bestiary key. Null when nothing is written.</summary>
        public readonly string BestiaryTrigger;

        /// <summary>The value to store in <see cref="BestiaryTrigger"/>; meaningless when it is null.</summary>
        public readonly int BestiaryCount;

        /// <summary>AS3 <c>this.questId</c> — the placement's <c>qid</c>. Null when absent.</summary>
        public readonly string QuestId;

        /// <summary>AS3 <c>"kill_" + this.dieWeap</c>. Null when the arm's three guards are not all met.</summary>
        public readonly string KillWeaponQuestId;

        public KillProgress(string bestiaryTrigger, int bestiaryCount, string questId, string killWeaponQuestId)
        {
            BestiaryTrigger = bestiaryTrigger;
            BestiaryCount = bestiaryCount;
            QuestId = questId;
            KillWeaponQuestId = killWeaponQuestId;
        }

        /// <summary>Whether this death changes anything at all. A fixture's "nothing happened" case.</summary>
        public bool IsEmpty => BestiaryTrigger == null && QuestId == null && KillWeaponQuestId == null;
    }

    /// <summary>
    /// The pure half of AS3 <c>Unit.incStat</c> (<c>Unit.as:4507-4521</c>) and <c>Unit.runScript</c>
    /// (<c>:4483-4506</c>).
    ///
    /// <para><b>The two methods are separate in the oracle and stay separate here.</b>
    /// <c>runScript()</c> runs from <c>die()</c>'s tail (<c>:4392</c>) and <c>incStat()</c> runs two lines
    /// later (<c>:4394</c>), inside the <c>lootIsDrop</c> latch. They are folded into one projection
    /// because the port reaches both from the same <c>Died</c> event, which is already once-per-death —
    /// the latch the oracle spends <c>lootIsDrop</c> on. Nothing else is folded in: the death script
    /// stays on <c>AreaTriggerSystem.OnUnitDestroyed</c>, because it needs the room.</para>
    /// </summary>
    public static class KillProgressRules
    {
        /// <summary>AS3 <c>UnitBloat.incStat</c> (<c>UnitBloat.as:188-194</c>): <c>tr &gt;= 7 &amp;&amp; tr &lt; 10</c>.</summary>
        public const int BestiaryExemptMinVariant = 7;

        /// <summary>The exclusive upper bound of <see cref="BestiaryExemptMinVariant"/>.</summary>
        public const int BestiaryExemptMaxVariant = 10;

        /// <summary>
        /// AS3 <c>if(World.w.game.triggers["frag_" + this.id] &gt; 0) ++…; else … = 1;</c>
        /// (<c>Unit.as:4511-4518</c>).
        ///
        /// <para><b>A stored <c>0</c> restarts at <c>1</c>, and that is the oracle's own behaviour.</b>
        /// <c>UnitPhoenix.as:51/141/157</c> writes <c>triggers["frag_"+id] = 0</c> to clear a phoenix's
        /// count, and the <c>&gt; 0</c> test then treats it exactly like an absent key. A reader that
        /// preserved the zero would leave the Bestiary at 0 forever.</para>
        /// </summary>
        public static int NextFragCount(int current) => current > 0 ? current + 1 : 1;

        /// <summary>
        /// <c>"frag_" + id</c>, or <c>null</c> when the unit has no id to key on.
        ///
        /// <para><b>The id must be the <i>resolved</i> one.</b> AS3 resolves a random/variant group
        /// before <c>Unit.create</c> is called (<c>Location.createUnit</c>), so <c>this.id</c> is always a
        /// concrete row — <c>ebloat</c>, never the <c>bloat</c> family header. The roll-up into a family
        /// total is the <i>reader's</i> job (<c>PipPageInfo.as:250-290</c> sums every <c>cat='3'</c> row
        /// into the preceding <c>cat='2'</c> one), so writing the family id here would double-count.</para>
        /// </summary>
        public static string BestiaryTriggerFor(string unitId)
            => string.IsNullOrEmpty(unitId) ? null : "frag_" + unitId;

        /// <summary>
        /// <c>UnitBloat</c>'s override — a bloat in the <c>tr 7..9</c> range does not count toward the
        /// Bestiary at all. <c>tr</c> is the variant selector the placement authored.
        /// </summary>
        public static bool CountsTowardBestiary(int variant)
            => variant < BestiaryExemptMinVariant || variant >= BestiaryExemptMaxVariant;

        /// <summary>
        /// AS3 <c>if(this.dieWeap != null &amp;&amp; triggers["look_" + this.dieWeap] &gt; 0 &amp;&amp; this.xp &gt; 0)</c>
        /// (<c>Unit.as:4501</c>) — three guards, all required.
        ///
        /// <para><b>Why the <c>look_</c> guard exists at all.</b> It is the "this quest is tracking kills
        /// with weapon X" latch: <c>GameData.as:1988-1999</c> has the only writer
        /// (<c>&lt;deposit trigger='look_cryogr' set='1'/&gt;</c> on <c>testCryo</c>, cleared again by its
        /// <c>&lt;reward&gt;</c>), so the arm is inert for every other quest. The <c>xp &gt; 0</c> guard
        /// excludes scenery: a prop with no XP is not a kill worth counting.</para>
        /// </summary>
        /// <param name="dieWeap">The weapon that last damaged the unit — AS3 <c>this.dieWeap</c>.</param>
        /// <param name="lookTriggerSet">Whether <c>triggers["look_"+dieWeap] &gt; 0</c>.</param>
        /// <param name="xpReward">AS3 <c>this.xp</c> — the corpse's own reward, not the player's gain.</param>
        public static string KillWeaponQuestIdFor(string dieWeap, bool lookTriggerSet, int xpReward)
        {
            if (string.IsNullOrEmpty(dieWeap)) return null;
            if (!lookTriggerSet) return null;
            if (xpReward <= 0) return null;
            return "kill_" + dieWeap;
        }

        /// <summary>
        /// The whole projection for one death.
        /// </summary>
        /// <param name="unitId">The resolved unit id — AS3 <c>this.id</c>.</param>
        /// <param name="questId">The placement's <c>qid</c> — AS3 <c>this.questId</c>.</param>
        /// <param name="dieWeap">The weapon that last damaged the unit — AS3 <c>this.dieWeap</c>.</param>
        /// <param name="lookTriggerSet">Whether <c>triggers["look_"+dieWeap] &gt; 0</c>.</param>
        /// <param name="xpReward">AS3 <c>this.xp</c>.</param>
        /// <param name="currentFragCount">The stored <c>frag_</c> value, or <c>0</c> when absent.</param>
        /// <param name="variant">AS3 <c>tr</c> — the placement's variant selector.</param>
        public static KillProgress Resolve(
            string unitId,
            string questId,
            string dieWeap,
            bool lookTriggerSet,
            int xpReward,
            int currentFragCount,
            int variant)
        {
            string fragTrigger = CountsTowardBestiary(variant) ? BestiaryTriggerFor(unitId) : null;

            return new KillProgress(
                fragTrigger,
                fragTrigger == null ? 0 : NextFragCount(currentFragCount),
                string.IsNullOrEmpty(questId) ? null : questId,
                KillWeaponQuestIdFor(dieWeap, lookTriggerSet, xpReward));
        }
    }
}
