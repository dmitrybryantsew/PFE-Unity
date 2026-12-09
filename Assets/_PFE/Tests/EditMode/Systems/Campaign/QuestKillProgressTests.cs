using NUnit.Framework;
using PFE.Systems.Campaign;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Pins the <b>presence guard</b> in <c>QuestRules.Check</c> — the one line that decides whether a
    /// kill quest can progress at all.
    ///
    /// <para><b>The defect this exists for.</b> <c>Game.incQuests</c> is <c>inc</c>-then-<c>check</c>
    /// (<c>Game.as:653-664</c>), and <c>check</c> recomputes each sub's progress from the inventory
    /// (<c>Quest.as:352-356</c>). A kill sub's <c>collect</c> is a <b>unit</b> id — <c>antF1</c>,
    /// <c>capt_raiders</c> — which no inventory row ever carries. The oracle's recompute is inside
    /// <c>if(World.w.invent.items[this.collect])</c>, so for a kill sub it is skipped and the
    /// <c>est</c> that <c>Quest.inc</c> just wrote survives. Recomputing unconditionally, which is what
    /// this method did, resets the sub to <c>0</c> inside the very call that incremented it — so killing
    /// five ants left the objective at zero and nothing anywhere went red.</para>
    ///
    /// <para><b>Why the first case asserts the broken behaviour.</b> A fixture that only checked "the
    /// guard works" would pass against an implementation that ignored <c>hasItem</c> entirely and
    /// recomputed from a count the caller happened to get right. Asserting that the <i>absent</i> probe
    /// still clobbers is what makes the parameter load-bearing.</para>
    /// </summary>
    [TestFixture]
    public sealed class QuestKillProgressTests
    {
        /// <summary>A kill objective: <c>collect</c> is a unit id, never an inventory row.</summary>
        private static QuestFacts KillQuest(int kol = 5)
        {
            var facts = new QuestFacts { QuestId = "killAnthills" };
            facts.Subs.Add(new QuestSubFacts { SubId = "1", Collect = "antF1", Kol = kol });
            return facts;
        }

        private static QuestSubState SubOf(QuestRuntimeState runtime, string subId = "1")
        {
            QuestSubState sub = runtime.FindSub(subId);
            Assert.IsNotNull(sub, "the fixture's own sub is missing from the runtime state");
            return sub;
        }

        /// <summary>
        /// <b>The control: without a presence probe, the re-check undoes the increment.</b> This is the
        /// behaviour that made every kill quest dead, kept as an assertion so that removing the guard
        /// fails here rather than silently in a play-test.
        /// </summary>
        [Test]
        public void Check_WithoutAPresenceProbe_ClobbersTheKillIncrement()
        {
            QuestFacts facts = KillQuest();
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            QuestRules.Inc(facts, runtime, "antF1", 1);
            Assert.AreEqual(1, SubOf(runtime).Est, "inc must have written the count");

            QuestRules.Check(facts, runtime, countOf: _ => 0, changedItem: "antF1");

            Assert.AreEqual(0, SubOf(runtime).Est,
                "the null probe keeps the old unconditional recompute — this is the defect the " +
                "`hasItem` parameter exists to remove");
        }

        /// <summary>
        /// The fix: a kill sub's <c>collect</c> has no inventory row, so the recompute is skipped and the
        /// increment survives — exactly <c>if(invent.items[collect]) { est = … }</c>.
        /// </summary>
        [Test]
        public void Check_WithNoInventoryRow_LeavesTheKillIncrement()
        {
            QuestFacts facts = KillQuest();
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            QuestRules.Inc(facts, runtime, "antF1", 1);
            QuestRules.Check(facts, runtime, countOf: _ => 0, changedItem: "antF1", hasItem: _ => false);

            Assert.AreEqual(1, SubOf(runtime).Est,
                "a kill sub's progress must survive the re-check that follows its own increment");
        }

        /// <summary>
        /// And it accumulates: five kills close the objective, which is what
        /// <c>&lt;q id='1' collect='antF1' kol='5'/&gt;</c> in <c>killAnthills</c> asks for.
        /// </summary>
        [Test]
        public void Check_FiveKills_CloseTheObjective()
        {
            QuestFacts facts = KillQuest(kol: 5);
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            for (int i = 0; i < 5; i++)
            {
                QuestRules.Inc(facts, runtime, "antF1", 1);
                QuestRules.Check(facts, runtime, countOf: _ => 0, changedItem: "antF1", hasItem: _ => false);
            }

            Assert.AreEqual(5, SubOf(runtime).Est);
            Assert.AreEqual((int)QuestState.Done, SubOf(runtime).State,
                "five of five must complete the objective");
            Assert.AreEqual((int)QuestState.Done, runtime.State,
                "the only required sub is done, so the parent closes (Quest.as:426)");
        }

        /// <summary>
        /// Four of five is not five. The negative control on the case above — otherwise a
        /// <c>Check</c> that marked every sub done would satisfy it.
        /// </summary>
        [Test]
        public void Check_FourKills_LeaveTheObjectiveOpen()
        {
            QuestFacts facts = KillQuest(kol: 5);
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            for (int i = 0; i < 4; i++)
            {
                QuestRules.Inc(facts, runtime, "antF1", 1);
                QuestRules.Check(facts, runtime, countOf: _ => 0, changedItem: "antF1", hasItem: _ => false);
            }

            Assert.AreEqual(4, SubOf(runtime).Est);
            Assert.AreEqual((int)QuestState.Active, SubOf(runtime).State);
            Assert.AreEqual((int)QuestState.Active, runtime.State);
        }

        /// <summary>
        /// The guard must not disable the recompute for a real item. A <c>collect='col1'</c> sub whose
        /// row exists still reads the count — otherwise the fix would break every pickup quest to save
        /// the kill ones.
        /// </summary>
        [Test]
        public void Check_WithAnInventoryRow_StillRecomputesFromTheCount()
        {
            var facts = new QuestFacts { QuestId = "collectHS" };
            facts.Subs.Add(new QuestSubFacts { SubId = "1", Collect = "col1", Kol = 20 });
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            QuestRules.Check(facts, runtime, countOf: _ => 7, changedItem: "col1", hasItem: _ => true);

            Assert.AreEqual(7, SubOf(runtime).Est);
        }

        /// <summary>
        /// And it still clamps to <c>kol</c>. AS3 does that outside the presence test
        /// (<c>Quest.as:357-360</c>), so it applies to a kill sub too.
        ///
        /// <para><b>The increment is a single over-count, not eleven kills.</b> <c>inc(param1, param2)</c>
        /// takes a delta, and <c>Game.incQuests</c> passes it through, so a call may overshoot in one
        /// step. Eleven separate kills would <i>not</i> exercise the clamp: the quest reaches state 2 at
        /// the fifth, and <c>Game.incQuests</c> only walks quests in state 1
        /// (<c>Game.as:655</c>) — so the later ones never reach <c>check</c> at all. The clamp is
        /// <c>check</c>'s, and this is the shape that reaches it.</para>
        /// </summary>
        [Test]
        public void Check_ClampsToTheRequiredCount()
        {
            QuestFacts facts = KillQuest(kol: 5);
            QuestRuntimeState runtime = QuestRuntimeState.CreateFrom(facts, QuestState.Active);

            QuestRules.Inc(facts, runtime, "antF1", 9);
            Assert.AreEqual(9, SubOf(runtime).Est, "inc itself does not clamp — it is a plain add");

            QuestRules.Check(facts, runtime, countOf: _ => 0, changedItem: "antF1", hasItem: _ => false);

            Assert.AreEqual(5, SubOf(runtime).Est, "est must not exceed kol after the check");
        }
    }
}
