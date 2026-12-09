using NUnit.Framework;
using PFE.Sim.Campaign;

namespace PFE.Tests.EditMode.Sim.Campaign
{
    /// <summary>
    /// Pins the guards on a death's campaign half — AS3 <c>Unit.incStat</c> (<c>Unit.as:4507-4521</c>)
    /// and <c>Unit.runScript</c> (<c>:4483-4506</c>).
    ///
    /// <para><b>Why the guards and not "a kill counts".</b> Each of the four arms has a condition that
    /// is easy to get wrong in a way nothing observes: a family id instead of a resolved one, a stored
    /// zero treated as a count, the bloat variant range off by one, and three separate guards on the
    /// <c>kill_&lt;weapon&gt;</c> arm that are all silent when missed. A fixture that only asserted
    /// "killing an ant makes <c>frag_ant</c> 1" would be green against every one of those defects.</para>
    /// </summary>
    [TestFixture]
    public sealed class KillProgressRulesTests
    {
        // ── The Bestiary counter ──────────────────────────────────────────────

        /// <summary>AS3 <c>"frag_" + this.id</c> (<c>Unit.as:4511</c>).</summary>
        [Test]
        public void BestiaryTriggerFor_PrefixesTheResolvedId()
        {
            Assert.AreEqual("frag_ebloat", KillProgressRules.BestiaryTriggerFor("ebloat"));
        }

        /// <summary>
        /// A unit with no id writes nothing. <c>frag_</c> alone would be a key every nameless unit
        /// shares, and the Bestiary reader looks up <c>"frag_" + xml.@id</c> for a real row, so the
        /// shared key is unreachable and the write would be pure noise.
        /// </summary>
        [Test]
        public void BestiaryTriggerFor_WithoutAnId_WritesNothing()
        {
            Assert.IsNull(KillProgressRules.BestiaryTriggerFor(null));
            Assert.IsNull(KillProgressRules.BestiaryTriggerFor(""));
        }

        /// <summary>
        /// <c>if(triggers[k] &gt; 0) ++k; else k = 1;</c> — a first kill starts at one, and a later one
        /// increments.
        /// </summary>
        [Test]
        public void NextFragCount_StartsAtOneAndIncrements()
        {
            Assert.AreEqual(1, KillProgressRules.NextFragCount(0), "an absent count must become 1");
            Assert.AreEqual(1, KillProgressRules.NextFragCount(1 - 1), "a stored zero is still 'first kill'");
            Assert.AreEqual(2, KillProgressRules.NextFragCount(1));
            Assert.AreEqual(6, KillProgressRules.NextFragCount(5));
        }

        /// <summary>
        /// <b>A stored zero restarts at one, and that is the oracle's own behaviour.</b>
        /// <c>UnitPhoenix.as:51/141/157</c> writes <c>triggers["frag_"+id] = 0</c> to clear a phoenix's
        /// count; the <c>&gt; 0</c> test then treats the zero exactly like an absent key. A reader that
        /// preserved the zero would leave that phoenix at 0 in the Bestiary for ever.
        /// </summary>
        [Test]
        public void NextFragCount_TreatsAStoredZeroAsAbsent()
        {
            Assert.AreEqual(1, KillProgressRules.NextFragCount(0));
        }

        /// <summary>
        /// <c>UnitBloat.incStat</c> (<c>UnitBloat.as:188-194</c>): <c>if(this.tr &gt;= 7 &amp;&amp; this.tr &lt; 10) return;</c>
        /// — so variants 7, 8 and 9 are excluded and 6 and 10 are not.
        /// </summary>
        [Test]
        public void CountsTowardBestiary_ExcludesTheBloatVariantRange()
        {
            Assert.IsTrue(KillProgressRules.CountsTowardBestiary(0));
            Assert.IsTrue(KillProgressRules.CountsTowardBestiary(6), "tr 6 is below the excluded range");
            Assert.IsFalse(KillProgressRules.CountsTowardBestiary(7), "tr 7 is the first excluded variant");
            Assert.IsFalse(KillProgressRules.CountsTowardBestiary(8));
            Assert.IsFalse(KillProgressRules.CountsTowardBestiary(9));
            Assert.IsTrue(KillProgressRules.CountsTowardBestiary(10), "tr 10 is the first variant back in");
        }

        /// <summary>
        /// The exemption is on <c>incStat</c> only — the <c>questId</c> arm is a different method
        /// (<c>runScript</c>, <c>:4489</c>) and an excluded bloat still counts toward
        /// <c>killBloats</c>. Asserting that here keeps a future "just skip the whole death" edit from
        /// looking correct.
        /// </summary>
        [Test]
        public void Resolve_AnExemptVariantStillCountsForTheQuest()
        {
            KillProgress progress = KillProgressRules.Resolve(
                unitId: "ebloat", questId: "bloatF1", dieWeap: null, lookTriggerSet: false,
                xpReward: 100, currentFragCount: 0, variant: 8);

            Assert.IsNull(progress.BestiaryTrigger, "an exempt variant must not touch the Bestiary");
            Assert.AreEqual(0, progress.BestiaryCount);
            Assert.AreEqual("bloatF1", progress.QuestId, "the quest arm is not gated by the variant");
        }

        // ── The kill_<weapon> arm ─────────────────────────────────────────────

        /// <summary>
        /// All three guards met — <c>dieWeap != null</c>, <c>triggers["look_"+dieWeap] &gt; 0</c>,
        /// <c>xp &gt; 0</c> (<c>Unit.as:4501</c>).
        /// </summary>
        [Test]
        public void KillWeaponQuestIdFor_WithAllThreeGuards_NamesTheQuest()
        {
            Assert.AreEqual("kill_cryogr",
                KillProgressRules.KillWeaponQuestIdFor("cryogr", lookTriggerSet: true, xpReward: 100));
        }

        /// <summary>
        /// Each guard alone is enough to stop the arm, and each is asserted separately because the
        /// three are on one line in the oracle and a fixture that only tested "no weapon" would pass
        /// against an implementation that dropped the <c>look_</c> or the <c>xp</c> test.
        /// </summary>
        [Test]
        public void KillWeaponQuestIdFor_AnyOneGuardMissing_NamesNothing()
        {
            Assert.IsNull(KillProgressRules.KillWeaponQuestIdFor(null, true, 100), "no weapon");
            Assert.IsNull(KillProgressRules.KillWeaponQuestIdFor("", true, 100), "empty weapon id");
            Assert.IsNull(KillProgressRules.KillWeaponQuestIdFor("cryogr", false, 100), "no look_ latch");
            Assert.IsNull(KillProgressRules.KillWeaponQuestIdFor("cryogr", true, 0), "scenery is not a kill");
            Assert.IsNull(KillProgressRules.KillWeaponQuestIdFor("cryogr", true, -5), "negative xp");
        }

        // ── The projection as a whole ─────────────────────────────────────────

        /// <summary>
        /// The common case: a quested kill of a countable unit. All three arms fire, and the count is
        /// the incremented one rather than the stored one — the difference a fixture that read
        /// <c>currentFragCount</c> straight through would not notice.
        /// </summary>
        [Test]
        public void Resolve_AQuestedKill_FillsAllThreeArms()
        {
            KillProgress progress = KillProgressRules.Resolve(
                unitId: "ebloat", questId: "bloatF1", dieWeap: null, lookTriggerSet: false,
                xpReward: 100, currentFragCount: 2, variant: 0);

            Assert.AreEqual("frag_ebloat", progress.BestiaryTrigger);
            Assert.AreEqual(3, progress.BestiaryCount, "the count must be the NEXT one, not the stored one");
            Assert.AreEqual("bloatF1", progress.QuestId);
            Assert.IsNull(progress.KillWeaponQuestId);
            Assert.IsFalse(progress.IsEmpty);
        }

        /// <summary>
        /// A nameless, unquested prop with no kill weapon changes nothing at all — the negative control
        /// for the whole projection.
        /// </summary>
        [Test]
        public void Resolve_APlainProp_IsEmpty()
        {
            KillProgress progress = KillProgressRules.Resolve(
                unitId: null, questId: null, dieWeap: null, lookTriggerSet: false,
                xpReward: 0, currentFragCount: 0, variant: 0);

            Assert.IsTrue(progress.IsEmpty);
            Assert.IsNull(progress.BestiaryTrigger);
            Assert.IsNull(progress.QuestId);
            Assert.IsNull(progress.KillWeaponQuestId);
        }

        /// <summary>
        /// An empty <c>qid</c> attribute is not a quest id. The placement parser stores <c>""</c> for an
        /// absent attribute, so this is the shape the real data arrives in.
        /// </summary>
        [Test]
        public void Resolve_AnEmptyQid_IsNotAQuest()
        {
            KillProgress progress = KillProgressRules.Resolve(
                unitId: "ant", questId: "", dieWeap: null, lookTriggerSet: false,
                xpReward: 10, currentFragCount: 0, variant: 0);

            Assert.IsNull(progress.QuestId);
        }
    }
}
