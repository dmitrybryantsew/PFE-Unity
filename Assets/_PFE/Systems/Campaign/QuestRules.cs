using System;
using System.Collections.Generic;

namespace PFE.Systems.Campaign
{
    /// <summary>
    /// AS3 <c>Quest.state</c> (<c>Quest.as:71</c>). Three values, and the port used to conflate the
    /// first two: a quest the game has never heard of and a quest that is in progress are different
    /// answers, and <c>closeQuest</c> branches on exactly that difference (<c>Game.as:620</c>).
    /// </summary>
    public enum QuestState
    {
        /// <summary>Known but not begun. <c>addQuest(noVis:true)</c> parks a quest here
        /// (<c>Game.as:562-565</c>), and <c>showQuest</c>/<c>closeQuest</c> promote it.</summary>
        NotStarted = 0,

        /// <summary>In progress.</summary>
        Active = 1,

        /// <summary>Done. <c>close()</c> is idempotent on this (<c>Quest.as:608-611</c>).</summary>
        Done = 2,
    }

    /// <summary>
    /// The immutable half of one sub-objective — a projection of the authored
    /// <c>&lt;q&gt;</c> row (<c>Quest.as:85-269</c>), so the rules below can run with no
    /// <c>ScriptableObject</c> in sight.
    ///
    /// <para><b>Why a projection and not the asset.</b> Unity cannot construct a <c>ScriptableObject</c>
    /// outside the editor, so a rule written against <c>QuestStageDefinition</c> is untestable offline.
    /// This is the same split <c>TravelMapModel</c> uses for <c>LandDefinition</c>
    /// (<c>TravelMapModel.cs:103-123</c>), and for the same reason.</para>
    /// </summary>
    public sealed class QuestSubFacts
    {
        /// <summary>AS3 <c>&lt;q id="…"&gt;</c> — a <b>string</b>, and the key <c>closeSub</c> looks up
        /// (<c>Quest.as:579</c>). The port stores it as the stage's index rendered as a string.</summary>
        public string SubId = "";

        /// <summary>AS3 <c>nn</c> — an optional sub. The parent auto-closes without it
        /// (<c>Quest.as:426</c>).</summary>
        public bool Optional;

        /// <summary>AS3 <c>result</c> — revealed only once every earlier sub is done
        /// (<c>isResult</c>, <c>Quest.as:549-575</c>).</summary>
        public bool IsResult;

        /// <summary>AS3 <c>invis</c> — the objective is <b>not listed</b> in the journal at all until
        /// something opens it (<c>Quest.showSub</c>, <c>Quest.as:594-601</c>; the journal skips it at
        /// <c>PipPage.as:1326</c>).</summary>
        public bool Invis;

        /// <summary>AS3 <c>hidden</c> — the objective <b>is</b> listed, but its text is replaced by
        /// <c>?????</c> until it is either revealed or counted (<c>PipPage.as:1334-1341</c>).
        ///
        /// <para><b>Not the same flag as <see cref="Invis"/>, and the two were merged until
        /// 2026-10-14.</b> <c>GameData.as:1713-1722</c> documents them on consecutive lines and the
        /// shipped data uses both: 45 objectives carry <c>invis='1'</c> and 13 carry <c>hidden='1'</c>,
        /// with no overlap in intent. The importer read <c>invis</c> into this field, which would have
        /// put <c>?????</c> on the invisible rows and the real text on the hidden ones — wrong in both
        /// directions at once.</para>
        /// </summary>
        public bool Hidden;

        /// <summary>AS3 <c>collect</c> — the item id this sub counts.</summary>
        public string Collect = "";

        /// <summary>AS3 <c>kol</c> — how many are needed.</summary>
        public int Kol = 1;

        /// <summary>AS3 <c>give</c> — the sub is a hand-in, not a pickup.</summary>
        public string Give = "";

        /// <summary>AS3 <c>del</c> — the collected items are removed when the parent closes
        /// (<c>Quest.as:617-642</c>).</summary>
        public bool DeleteOnClose;

        /// <summary>AS3 <c>coltip</c> — 1 means the target is a weapon rather than an item
        /// (<c>Quest.as:396-410</c>).</summary>
        public int ColTip;

        /// <summary>AS3 <c>report</c> — the NPC this stage is reported to (<c>Quest.chReport</c>).</summary>
        public string ReportNpcId = "";

        /// <summary>AS3 <c>pay</c> — caps paid per unit handed in by this give stage.</summary>
        public int Pay;

        /// <summary>AS3 <c>us</c> — <c>canBeUse</c>: a completed collect stage stays done when the
        /// item is consumed instead of reopening (<c>Quest.as:371-381</c>).</summary>
        public bool CanBeUse;
    }

    /// <summary>One <c>&lt;deposit&gt;</c> row — applied when a quest is granted or reactivated.</summary>
    public struct QuestDeposit
    {
        public string ItemId;
        public int Count;
        public string Trigger;
        public string Set;
    }

    /// <summary>
    /// One <c>&lt;reward&gt;</c> row, projected off the authored quest
    /// (<c>Quest.as:661-689</c>).
    ///
    /// <para><b>Both halves can be present on the same row and each is independently optional.</b> The
    /// Oracle's loop is two consecutive <c>if(@x.length())</c> tests, so a row with neither is inert and
    /// a row with both does both. Keeping it one record rather than two lists preserves the authored
    /// order, which is the only thing that makes the two halves observable together.</para>
    /// </summary>
    public struct QuestReward
    {
        /// <summary>AS3 <c>@id</c> — the item (or weapon) granted. Empty on a trigger-only row.</summary>
        public string ItemId;

        /// <summary>AS3 <c>@kol</c>, defaulting to <c>1</c> when absent (<c>Quest.as:667-674</c>).</summary>
        public int Count;

        /// <summary>AS3 <c>@trigger</c> — written instead of, or as well as, granting an item.</summary>
        public string Trigger;

        /// <summary>AS3 <c>@set</c>, defaulting to <c>"1"</c> when absent (<c>Quest.as:679-686</c>).</summary>
        public string Set;
    }

    /// <summary>
    /// One withdrawal performed by <c>Quest.close</c> — AS3 <c>Quest.as:613-643</c>, gated on the
    /// parent (<c>!this.sub</c>) and on <c>isDel</c>.
    /// </summary>
    public struct QuestWithdrawal
    {
        /// <summary>AS3 <c>@collect</c> — the id to remove.</summary>
        public string Id;

        /// <summary>AS3 <c>@kol</c> — how many to remove.</summary>
        public int Count;

        /// <summary>AS3 <c>@coltip</c> — <c>1</c> means the id names a weapon, so the removal goes
        /// through <c>remWeapon</c> rather than <c>minusItem</c> (<c>Quest.as:631-641</c>).</summary>
        public int ColTip;
    }

    /// <summary>
    /// The immutable half of one quest — the projection the rules run on. See
    /// <see cref="QuestSubFacts"/> for why the asset itself cannot be used.</summary>
    public sealed class QuestFacts
    {
        public string QuestId = "";
        public string Title = "";
        public List<QuestSubFacts> Subs = new List<QuestSubFacts>();

        /// <summary>
        /// AS3 <c>Quest.empl</c> — the unit id of whoever gives the quest
        /// (<c>&lt;quest empl="guide"&gt;</c>, <c>Quest.as:120-123</c>).
        ///
        /// <para>The journal renders it as <c>Res.txt("u", empl)</c> under the synopsis
        /// (<c>PipPage.as:1318-1321</c>), so it is a <b>unit id</b>, not a display name.</para>
        /// </summary>
        public string Empl = "";

        /// <summary>AS3 <c>xp</c> / <c>sp</c> / <c>rep</c> — paid on close (<c>Quest.as:645-656</c>).</summary>
        public int Xp;
        public int Sp;
        public int Rep;

        /// <summary>AS3 <c>trigger</c> + <c>triggerset</c> — written on close
        /// (<c>Quest.as:657-660</c>). The set value defaults to <c>"1"</c> (<c>:214</c>).</summary>
        public string Trigger = "";
        public string TriggerSet = "1";

        /// <summary>AS3 <c>enddial</c> — played on close when dialogue is on
        /// (<c>Quest.as:699-703</c>).</summary>
        public string EndDial = "";

        /// <summary>AS3 <c>endscr</c> — an authored script run on close (<c>Quest.as:704-707</c>).</summary>
        public string EndScript = "";

        /// <summary>AS3 <c>begdial</c> — played when the quest is granted (<c>Game.as:575-579</c>).</summary>
        public string BegDial = "";

        /// <summary>AS3 <c>auto</c> — when false, <c>addQuest(noVis)</c> parks the quest at state 0
        /// (<c>Game.as:562-565</c>).</summary>
        public bool Auto = true;

        /// <summary>AS3 <c>main</c> — a mainline quest. Not a gate; the journal uses it.</summary>
        public bool IsMain = true;

        /// <summary>AS3 <c>isCheck</c> — whether any sub counts an item, which is what makes
        /// <c>checkQuests</c>/<c>incQuests</c> visit this quest at all (<c>Game.as:641</c>).</summary>
        public bool IsCheck;

        /// <summary>Legacy single next id (the first entry of <see cref="NextQuestIds"/>).</summary>
        public string NextQuestId = "";

        /// <summary>AS3 <c>@next</c> — every quest granted when this one closes.</summary>
        public List<string> NextQuestIds = new List<string>();

        /// <summary>AS3 <c>xml.deposit</c> — item/trigger grants applied on accept.</summary>
        public List<QuestDeposit> Deposits = new List<QuestDeposit>();

        /// <summary>
        /// AS3 <c>this.xml.reward</c> — the parent's <c>&lt;reward&gt;</c> children, paid on close
        /// (<c>Quest.as:661-689</c>). Only the parent's own rows are read: <c>close()</c> runs on the
        /// parent instance, so a <c>&lt;reward&gt;</c> authored inside a <c>&lt;q&gt;</c> is never paid.
        /// </summary>
        public List<QuestReward> Rewards = new List<QuestReward>();

        public QuestSubFacts FindSub(string subId)
        {
            if (string.IsNullOrEmpty(subId) || Subs == null) return null;
            for (int i = 0; i < Subs.Count; i++)
            {
                QuestSubFacts sub = Subs[i];
                if (sub != null && string.Equals(sub.SubId, subId, StringComparison.Ordinal)) return sub;
            }

            return null;
        }

        /// <summary>Index of a sub, or -1. <c>isResult</c> needs the position, not just the node.</summary>
        public int IndexOfSub(string subId)
        {
            if (string.IsNullOrEmpty(subId) || Subs == null) return -1;
            for (int i = 0; i < Subs.Count; i++)
            {
                if (Subs[i] != null && string.Equals(Subs[i].SubId, subId, StringComparison.Ordinal)) return i;
            }

            return -1;
        }
    }

    /// <summary>The mutable half of one sub-objective — AS3 <c>Quest</c>'s per-node fields.</summary>
    public sealed class QuestSubState
    {
        public string SubId = "";
        public int State;
        public int Est;
        public int Gived;
        public bool Invis;
    }

    /// <summary>
    /// The mutable half of one quest. AS3 keeps this on the <c>Quest</c> instance it rebuilds from XML on
    /// every load; the port keeps it beside the (immutable, cached) <see cref="QuestFacts"/>.
    /// </summary>
    public sealed class QuestRuntimeState
    {
        public string QuestId = "";
        public int State;
        public List<QuestSubState> Subs = new List<QuestSubState>();

        public QuestSubState FindSub(string subId)
        {
            if (string.IsNullOrEmpty(subId)) return null;
            for (int i = 0; i < Subs.Count; i++)
            {
                QuestSubState sub = Subs[i];
                if (sub != null && string.Equals(sub.SubId, subId, StringComparison.Ordinal)) return sub;
            }

            return null;
        }

        public static QuestRuntimeState CreateFrom(QuestFacts facts, QuestState state)
        {
            var runtime = new QuestRuntimeState
            {
                QuestId = facts?.QuestId ?? "",
                State = (int)state,
            };

            if (facts?.Subs != null)
            {
                for (int i = 0; i < facts.Subs.Count; i++)
                {
                    QuestSubFacts sub = facts.Subs[i];
                    if (sub == null) continue;
                    runtime.Subs.Add(new QuestSubState
                    {
                        SubId = sub.SubId,
                        // AS3's Quest constructor sets `state = 1` on every node, parent and sub alike
                        // (Quest.as:109), and `invis` comes from the authored `@invis` (Quest.as:177-184).
                        State = (int)QuestState.Active,
                        Invis = sub.Invis,
                    });
                }
            }

            return runtime;
        }
    }

    /// <summary>
    /// What a close did, so the caller can apply the side effects through its own seams.
    ///
    /// <para><b>Why an outcome rather than doing the work here.</b> The oracle's <c>close()</c> reaches
    /// straight into <c>World.w.invent</c>, <c>World.w.pers</c>, <c>World.w.gui</c> and <c>Snd</c>
    /// (<c>Quest.as:603-708</c>) — none of which exist as injectable seams in the port, and all of which
    /// would make this class untestable. The rules decide; <c>CampaignManager</c> applies. That is the
    /// same split <c>CheckpointRules</c> already uses, and it is what keeps the whole decision table
    /// runnable on the offline wall.</para>
    /// </summary>
    public struct QuestCloseOutcome
    {
        /// <summary>Whether anything actually closed (AS3 <c>close()</c> early-returns on state 2).</summary>
        public bool Closed;

        /// <summary>True when the parent closed, false when only a sub did.</summary>
        public bool IsParent;

        /// <summary>The parent quest that closed, or the parent of the sub that closed.</summary>
        public string QuestId;

        /// <summary>The sub that closed, when <see cref="IsParent"/> is false.</summary>
        public string SubId;

        /// <summary>Rewards to pay — AS3 <c>Quest.as:645-656</c>. Only the parent ever carries these.</summary>
        public int Xp;
        public int Sp;
        public int Rep;
        /// <summary>Trigger to write — AS3 <c>Quest.as:657-660</c>.</summary>
        public string Trigger;
        public string TriggerSet;

        /// <summary>Dialogue to play on close — AS3 <c>Quest.as:699-703</c>.</summary>
        public string EndDial;

        /// <summary>Authored script to run on close — AS3 <c>Quest.as:704-707</c>.</summary>
        public string EndScript;

        /// <summary>The chained quest to grant — AS3 <c>@next</c> (first of the list).</summary>
        public string NextQuestId;

        /// <summary>Every chained quest to grant — AS3 <c>@next</c> children.</summary>
        public List<string> NextQuestIds;

        /// <summary>
        /// The <c>&lt;reward&gt;</c> rows to pay — AS3 <c>Quest.as:661-689</c>. Applied by the caller
        /// through <c>IQuestRewardHost</c> (items) and <c>SetTrigger</c> (trigger rows), because neither
        /// the inventory nor the trigger table exists at this layer.
        /// </summary>
        public List<QuestReward> Rewards;

        /// <summary>
        /// The <c>del</c> withdrawals to perform — AS3 <c>Quest.as:613-643</c>. Only a parent close ever
        /// produces these (<c>if(!this.sub)</c>), which is why they are computed in
        /// <see cref="QuestRules.CloseParent"/> and not in <c>CloseSub</c>.
        /// </summary>
        public List<QuestWithdrawal> Withdrawals;
    }

    /// <summary>Result of a <c>chReport</c> probe or commit.</summary>
    public struct QuestReportResult
    {
        public bool Reportable;
        public bool Closed;
        public string QuestId;
        public string SubId;
        public bool ParentClosed;
        public QuestCloseOutcome Outcome;
    }

    /// <summary>Result of a <c>chGive</c> probe or commit.</summary>
    public struct QuestGiveResult
    {
        public bool Giveable;
        public bool Committed;
        public List<QuestWithdrawal> Withdrawals;
        public int CapsPayout;
        public List<string> ClosedSubIds;
        public bool ParentClosed;
        public QuestCloseOutcome Outcome;
    }

    /// <summary>
    /// The quest decision table — a port of <c>fe.loc.Quest</c>'s state machine and of the
    /// <c>Game.addQuest</c> / <c>showQuest</c> / <c>closeQuest</c> wrappers that drive it
    /// (<c>Game.as:527-632</c>).
    ///
    /// <para><b>The model this replaces was wrong in a way that mattered.</b> The port tracked
    /// <c>Dictionary&lt;string,int&gt;</c> — one monotonic index per quest — and exposed
    /// <c>AdvanceQuestStage(questId, nextStage)</c>. The oracle's <c>stage val n</c> means
    /// <b>"mark sub-objective <c>n</c> complete"</b> (<c>Script.as:420-423</c> → <c>Game.closeQuest</c>
    /// <c>:613-632</c> → <c>Quest.closeSub</c> <c>:577-592</c>), which is a different operation in three
    /// observable ways:</para>
    /// <list type="number">
    /// <item>an index cannot express "close sub 3 while 1 and 2 stay open", which the <c>nn</c> optional
    /// subs make routine;</item>
    /// <item>an index never auto-completes the parent — the oracle's <c>isClosed()</c> does
    /// (<c>Quest.as:532-547</c>), and it is what makes <c>stage</c> on the last sub finish the quest;</item>
    /// <item>an index cannot go backwards, and <c>closeQuest</c> with an absent or negative <c>n</c>
    /// completes the <b>whole</b> quest (<c>Game.as:624-627</c>) — a case the old API could not express
    /// at all.</item>
    /// </list>
    ///
    /// <para>Everything here is a pure function of (facts, runtime) so it runs offline.</para>
    /// </summary>
    public static class QuestRules
    {
        /// <summary>
        /// AS3 <c>Quest.isClosed()</c> (<c>Quest.as:532-547</c>): the parent closes when <b>every</b> sub
        /// has reached state 2.
        ///
        /// <para><b>Note what this does not consult.</b> Unlike <c>check()</c>, <c>isClosed</c> ignores
        /// <c>nn</c> entirely — it requires every sub, optional ones included. That asymmetry is the
        /// oracle's, and it is why <c>closeQuest(id)</c> with no <c>n</c> is the way a quest with an
        /// untaken optional objective is finished.</para>
        /// </summary>
        public static bool IsClosed(QuestRuntimeState runtime)
        {
            if (runtime?.Subs == null) return true;

            for (int i = 0; i < runtime.Subs.Count; i++)
            {
                QuestSubState sub = runtime.Subs[i];
                if (sub != null && sub.State < (int)QuestState.Done) return false;
            }

            return true;
        }

        /// <summary>
        /// AS3 <c>Quest.isResult()</c> (<c>Quest.as:549-575</c>): un-hide each <c>result</c> sub whose
        /// <b>earlier</b> siblings are all done.
        ///
        /// <para>The loop is a plain "any earlier sub not done ⇒ keep hidden", so the reveal is
        /// positional — a result sub gates on everything <i>before</i> it, never after.</para>
        /// </summary>
        /// <returns>The sub ids this call revealed, or an empty list.</returns>
        public static List<string> IsResult(QuestFacts facts, QuestRuntimeState runtime)
        {
            var revealed = new List<string>();
            if (facts?.Subs == null || runtime?.Subs == null) return revealed;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null || !factsSub.IsResult) continue;

                QuestSubState stateSub = runtime.FindSub(factsSub.SubId);
                if (stateSub == null) continue;

                bool allEarlierDone = true;
                for (int earlier = 0; earlier < i; earlier++)
                {
                    QuestSubState previous = runtime.FindSub(facts.Subs[earlier]?.SubId);
                    if (previous == null) continue;
                    if (previous.State < (int)QuestState.Done) allEarlierDone = false;
                }

                if (allEarlierDone && stateSub.Invis)
                {
                    stateSub.Invis = false;
                    revealed.Add(stateSub.SubId);
                }
            }

            return revealed;
        }

        /// <summary>AS3 <c>Quest.showSub(id)</c> (<c>Quest.as:594-601</c>).</summary>
        /// <returns><c>true</c> when a sub was actually un-hidden.</returns>
        public static bool ShowSub(QuestFacts facts, QuestRuntimeState runtime, string subId)
        {
            if (runtime == null || string.IsNullOrEmpty(subId)) return false;
            if (runtime.State == (int)QuestState.Done) return false;

            QuestSubState sub = runtime.FindSub(subId);
            if (sub == null) return false;

            if (!sub.Invis) return false;
            sub.Invis = false;
            return true;
        }

        /// <summary>
        /// AS3 <c>Quest.closeSub(id)</c> (<c>Quest.as:577-592</c>), including the two follow-ups that make
        /// it more than "set one node to 2": the result reveal, and the parent auto-close.
        /// </summary>
        public static QuestCloseOutcome CloseSub(QuestFacts facts, QuestRuntimeState runtime, string subId)
        {
            var outcome = new QuestCloseOutcome();

            if (facts == null || runtime == null) return outcome;

            // `if(this.state == 2 || param1 == null || param1 == "" || this.subsId[param1] == null) return;`
            if (runtime.State == (int)QuestState.Done) return outcome;
            if (string.IsNullOrEmpty(subId)) return outcome;

            QuestSubState sub = runtime.FindSub(subId);
            if (sub == null) return outcome;

            outcome.QuestId = facts.QuestId;
            outcome.SubId = subId;

            if (sub.State < (int)QuestState.Done)
            {
                sub.State = (int)QuestState.Done;
                outcome.Closed = true;
            }

            if (facts.Subs != null && HasResultSub(facts))
            {
                IsResult(facts, runtime);
            }

            // `if(this.state == 1) this.isClosed();` — a quest already at state 2 was returned above, and
            // one at state 0 stays parked: closing a sub of an unstarted quest must not start it.
            if (runtime.State == (int)QuestState.Active && IsClosed(runtime))
            {
                QuestCloseOutcome parent = CloseParent(facts, runtime);
                // Merge: the caller wants one outcome, and the parent's rewards are the ones that pay.
                outcome.Closed = outcome.Closed || parent.Closed;
                outcome.IsParent = parent.IsParent;
                outcome.Xp = parent.Xp;
                outcome.Sp = parent.Sp;
                outcome.Rep = parent.Rep;
                outcome.Trigger = parent.Trigger;
                outcome.TriggerSet = parent.TriggerSet;
                outcome.EndDial = parent.EndDial;
                outcome.EndScript = parent.EndScript;
                outcome.NextQuestId = parent.NextQuestId;
                outcome.NextQuestIds = parent.NextQuestIds;
                outcome.Rewards = parent.Rewards;
                outcome.Withdrawals = parent.Withdrawals;
            }

            return outcome;
        }

        private static bool HasResultSub(QuestFacts facts)
        {
            for (int i = 0; i < facts.Subs.Count; i++)
            {
                if (facts.Subs[i] != null && facts.Subs[i].IsResult) return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>Quest.close()</c> (<c>Quest.as:603-708</c>) — mark done and compute the payout.
        ///
        /// <para><b>The item halves are computed here; they are applied elsewhere.</b> The <c>isDel</c>
        /// withdrawal (<c>:613-643</c>) and the <c>&lt;reward&gt;</c> grants (<c>:661-689</c>) are
        /// <i>decided</i> on the outcome — as <see cref="QuestCloseOutcome.Withdrawals"/> and
        /// <see cref="QuestCloseOutcome.Rewards"/> — and <i>performed</i> by
        /// <c>CampaignManager.ApplyQuestClose</c>, which is the layer that has the inventory and the
        /// trigger table. Deciding them here is what keeps this file Unity-free and offline-testable;
        /// leaving them out entirely, which is what this method used to do, made the two halves
        /// indistinguishable from a quest that pays nothing.</para>
        /// </summary>
        public static QuestCloseOutcome CloseParent(QuestFacts facts, QuestRuntimeState runtime)
        {
            var outcome = new QuestCloseOutcome();
            if (facts == null || runtime == null) return outcome;

            // `if(this.state == 2) return;`
            if (runtime.State == (int)QuestState.Done) return outcome;

            runtime.State = (int)QuestState.Done;
            return ParentPayout(facts);
        }

        /// <summary>
        /// The parent's payout — every field <c>close()</c> reads — <b>without</b> touching state.
        ///
        /// <para><b>Why this is separate from <see cref="CloseParent"/>.</b> <c>Quest.check</c> closes the
        /// parent from inside itself (<c>Quest.as:426</c> → <c>close()</c>) and returns only the changed
        /// sub id, so the callers that need the payout — <c>CampaignManager.IncQuests</c> and
        /// <c>CheckQuests</c> — cannot call <see cref="CloseParent"/> again: the quest is already at
        /// state 2 and it would early-return an empty outcome. They used to build the struct literal by
        /// hand instead, in two places, and adding a field to <see cref="QuestCloseOutcome"/> left both
        /// of them silently dropping it — which is precisely the shape of the <c>&lt;reward&gt;</c> and
        /// <c>del</c> halves before this existed. One projection, three callers.</para>
        /// </summary>
        public static QuestCloseOutcome ParentPayout(QuestFacts facts)
        {
            var outcome = new QuestCloseOutcome();
            if (facts == null) return outcome;

            outcome.Closed = true;
            outcome.IsParent = true;
            outcome.QuestId = facts.QuestId;
            outcome.Xp = facts.Xp;
            outcome.Sp = facts.Sp;
            outcome.Rep = facts.Rep;
            outcome.Trigger = facts.Trigger;
            outcome.TriggerSet = facts.TriggerSet;
            outcome.EndDial = facts.EndDial;
            outcome.EndScript = facts.EndScript;
            outcome.NextQuestId = facts.NextQuestId;
            outcome.NextQuestIds = facts.NextQuestIds ?? new List<string>();
            outcome.Rewards = facts.Rewards ?? new List<QuestReward>();
            outcome.Withdrawals = CollectWithdrawals(facts);
            return outcome;
        }

        /// <summary>
        /// AS3 <c>close()</c>'s first loop — the <c>del</c> withdrawals (<c>Quest.as:613-643</c>).
        ///
        /// <para><b>Three gates, all of them the Oracle's.</b> The loop only runs for a parent
        /// (<c>if(!this.sub)</c>), only for a sub with <c>isDel</c>, and <c>isDel</c> itself is only ever
        /// set inside <c>if(this.xml.@collect.length())</c> (<c>:140-156</c>) — so a <c>del</c> without a
        /// <c>collect</c> is unreachable data, which is why the <c>Collect</c> test below is a faithful
        /// restatement rather than defensive padding.</para>
        ///
        /// <para><b>What is deliberately not decided here.</b> Whether <c>colTip</c> means
        /// <c>minusItem</c> or <c>remWeapon</c> is the inventory's business; the value is carried through
        /// so the host can branch on it. The Oracle's <c>try/catch</c> around the <c>infoText</c> call
        /// (<c>:622-628</c>) exists only to swallow a missing display name, and the withdrawal itself is
        /// outside it.</para>
        /// </summary>
        private static List<QuestWithdrawal> CollectWithdrawals(QuestFacts facts)
        {
            var withdrawals = new List<QuestWithdrawal>();
            if (facts?.Subs == null) return withdrawals;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts sub = facts.Subs[i];
                if (sub == null || !sub.DeleteOnClose) continue;
                if (string.IsNullOrEmpty(sub.Collect)) continue;

                withdrawals.Add(new QuestWithdrawal
                {
                    Id = sub.Collect,
                    Count = sub.Kol,
                    ColTip = sub.ColTip,
                });
            }

            return withdrawals;
        }

        /// <summary>
        /// AS3 <c>Game.closeQuest(id, n)</c> (<c>Game.as:613-632</c>): with an absent, empty or negative
        /// <c>n</c> the <b>whole</b> quest closes; otherwise only that sub.
        ///
        /// <para><b>The negative case is the one the old port could not express.</b> <c>int(param2) &lt; 0</c>
        /// closes everything, and <c>n</c> arrives as a string from <c>analiz</c> — so <c>"-1"</c> is the
        /// documented default an authored <c>&lt;s act="stage" val="x"/&gt;</c> carries
        /// (<c>Script.as:71</c>), and a bare <c>stage</c> therefore <i>completes</i> the quest rather than
        /// advancing it. The port's <c>AdvanceQuestStage(questId, 0)</c> did the opposite.</para>
        /// </summary>
        public static QuestCloseOutcome CloseQuest(QuestFacts facts, QuestRuntimeState runtime, string n)
        {
            var outcome = new QuestCloseOutcome();
            if (facts == null || runtime == null) return outcome;

            if (runtime.State == (int)QuestState.Done) return outcome;

            if (string.IsNullOrEmpty(n) || ParseIntOrDefault(n, -1) < 0)
            {
                return CloseParent(facts, runtime);
            }

            return CloseSub(facts, runtime, n);
        }

        /// <summary>
        /// AS3 <c>Game.showQuest(id, n)</c> (<c>Game.as:583-611</c>): un-hide a sub of an in-progress
        /// quest. A quest that is done is left alone, and a quest that does not exist is granted first
        /// (the caller's job — <c>addQuest(id, null, noVis:true)</c>).
        /// </summary>
        public static bool ShowQuest(QuestFacts facts, QuestRuntimeState runtime, string n)
        {
            if (runtime == null || runtime.State == (int)QuestState.Done) return false;
            return ShowSub(facts, runtime, n);
        }

        /// <summary>
        /// AS3 <c>Game.addQuest(id)</c>'s state half (<c>Game.as:537-552</c>): a quest already known at
        /// state 0 is promoted to 1 and its auto-close is re-tested.
        /// </summary>
        /// <returns><c>true</c> when this call promoted the quest.</returns>
        public static bool Activate(QuestRuntimeState runtime)
        {
            if (runtime == null) return false;
            if (runtime.State != (int)QuestState.NotStarted) return false;

            runtime.State = (int)QuestState.Active;
            return true;
        }

        /// <summary>
        /// AS3 <c>Quest.inc(itemId, delta)</c> (<c>Quest.as:292-306</c>) — the collect counter.
        /// </summary>
        public static void Inc(QuestFacts facts, QuestRuntimeState runtime, string itemId, int delta)
        {
            if (facts?.Subs == null || runtime?.Subs == null || string.IsNullOrEmpty(itemId)) return;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null || !string.Equals(factsSub.Collect, itemId, StringComparison.Ordinal))
                {
                    continue;
                }

                QuestSubState sub = runtime.FindSub(factsSub.SubId);
                if (sub != null) sub.Est += delta;
            }
        }

        /// <summary>
        /// AS3 <c>Quest.check(itemId)</c> (<c>Quest.as:343-442</c>) — recompute a sub's progress from how
        /// many of the item the inventory actually holds, and auto-close the parent when every non-<c>nn</c>
        /// sub is done.
        ///
        /// <para><b>The parent rule here is <i>not</i> <c>isClosed()</c>.</b> <c>check</c> skips
        /// <c>nn</c> subs (<c>:426</c>) while <c>isClosed</c> does not (<c>:538</c>) — two different
        /// completion tests in the same class, and both are live. Getting them the same way round is the
        /// point of keeping them as two named methods.</para>
        /// </summary>
        /// <param name="countOf">How many of an item the inventory holds. A delegate rather than an
        /// inventory reference, so this stays Unity-free and testable.</param>
        /// <param name="changedItem">The item that changed, or null for "recheck everything".</param>
        /// <param name="hasItem">
        /// Whether the inventory holds a <b>row</b> for the id at all — AS3
        /// <c>World.w.invent.items[id] != null</c>. Null means "assume it does", which is this method's
        /// behaviour before the parameter existed.
        ///
        /// <para><b>Why presence is a separate question from count, and why that matters.</b> The
        /// oracle recomputes <c>est</c> from the inventory <i>only inside</i>
        /// <c>if(World.w.invent.items[this.collect])</c> (<c>Quest.as:352-356</c>). A kill sub's
        /// <c>collect</c> is a <b>unit</b> id — <c>antF1</c>, <c>capt_raiders</c> — which is never an
        /// inventory row, so the block is skipped and the <c>est</c> that <c>Quest.inc</c> just wrote
        /// survives (<c>:292-299</c>). Recomputing unconditionally, as this method used to, resets every
        /// kill sub to <c>0</c> on the <c>check</c> that <c>Game.incQuests</c> performs immediately after
        /// its own <c>inc</c> (<c>Game.as:653-664</c>) — i.e. the increment is undone in the same call and
        /// no kill quest can ever progress.</para>
        /// </param>
        /// <returns>The sub whose progress text changed, or null — AS3's return is the journal line to
        /// re-render.</returns>
        public static string Check(
            QuestFacts facts,
            QuestRuntimeState runtime,
            Func<string, int> countOf,
            string changedItem = null,
            Func<string, bool> hasItem = null)
        {
            if (facts?.Subs == null || runtime?.Subs == null) return null;
            if (runtime.State == (int)QuestState.Done) return null;

            string changed = null;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null) continue;
                if (string.IsNullOrEmpty(factsSub.Collect)) continue;
                if (factsSub.ColTip != 0) continue; // weapon-collect subs are a separate arm (see below)

                QuestSubState sub = runtime.FindSub(factsSub.SubId);
                if (sub == null) continue;

                // `if(this.collect && this.colTip == 0 && this.gived < this.kol)`
                if (sub.Gived >= factsSub.Kol) continue;

                int held = countOf?.Invoke(factsSub.Collect) ?? 0;

                // `if(World.w.invent.items[this.collect]) { this.est = …kol + this.gived; }` — the guard
                // is the whole point for a kill sub: see the `hasItem` remarks. A caller that supplies no
                // presence probe keeps the unconditional recompute it always had.
                if (hasItem == null || hasItem(factsSub.Collect))
                {
                    sub.Est = held + sub.Gived;
                }

                if (sub.Est > factsSub.Kol) sub.Est = factsSub.Kol;

                bool wasDone = sub.State >= (int)QuestState.Done;

                if (string.IsNullOrEmpty(factsSub.Give))
                {
                    if (sub.Est >= factsSub.Kol)
                    {
                        sub.State = (int)QuestState.Done;
                        if (facts.Subs != null && HasResultSub(facts)) IsResult(facts, runtime);
                    }
                    else if (factsSub.CanBeUse)
                    {
                        if (sub.State < (int)QuestState.Done)
                        {
                            sub.State = (int)QuestState.Active;
                        }
                        else
                        {
                            sub.Est = factsSub.Kol;
                        }
                    }
                    else
                    {
                        sub.State = (int)QuestState.Active;
                    }
                }

                if (!string.IsNullOrEmpty(changedItem) &&
                    string.Equals(factsSub.Collect, changedItem, StringComparison.Ordinal))
                {
                    changed = factsSub.SubId;
                }

                // The oracle re-reads the count after the branch (`:391-394`), which can only differ if
                // the branch changed it — it does not. Kept out rather than copied blind.
                if (!wasDone && sub.State >= (int)QuestState.Done)
                {
                    changed ??= factsSub.SubId;
                }
            }

            // `if(_loc3_) this.close();` — every non-nn sub done ⇒ the parent closes.
            if (runtime.State == (int)QuestState.Active && AllRequiredSubsDone(facts, runtime))
            {
                CloseParent(facts, runtime);
            }

            return changed;
        }

        /// <summary>
        /// AS3 <c>Quest.chReport</c> probe (<c>Quest.as:499-530</c>): whether this NPC can accept the
        /// report for this quest right now.
        /// </summary>
        public static bool CanReport(QuestFacts facts, QuestRuntimeState runtime, string npcId)
        {
            return Report(facts, runtime, npcId, commit: false).Reportable;
        }

        /// <summary>
        /// AS3 <c>Quest.chReport(npcId, commit)</c> (<c>Quest.as:499-530</c>).
        /// </summary>
        public static QuestReportResult Report(QuestFacts facts, QuestRuntimeState runtime, string npcId,
                                               bool commit)
        {
            var result = new QuestReportResult { QuestId = facts?.QuestId ?? "" };
            if (facts?.Subs == null || runtime?.Subs == null || string.IsNullOrEmpty(npcId)) return result;
            if (runtime.State == (int)QuestState.Done) return result;

            bool allDone = true;
            QuestSubFacts candidate = null;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null) continue;

                if (!string.IsNullOrEmpty(factsSub.ReportNpcId) &&
                    string.Equals(factsSub.ReportNpcId, npcId, StringComparison.Ordinal))
                {
                    candidate = factsSub;
                }
                else
                {
                    QuestSubState sub = runtime.FindSub(factsSub.SubId);
                    if (sub != null && sub.State < (int)QuestState.Done && !factsSub.Optional)
                    {
                        allDone = false;
                    }
                }
            }

            if (!allDone || candidate == null) return result;

            result.Reportable = true;
            result.SubId = candidate.SubId;
            if (!commit) return result;

            QuestSubState candidateState = runtime.FindSub(candidate.SubId);
            if (candidateState != null)
            {
                if (candidateState.State < (int)QuestState.Done)
                {
                    candidateState.State = (int)QuestState.Done;
                }

                result.Closed = true;
            }

            if (runtime.State == (int)QuestState.Active && AllRequiredSubsDone(facts, runtime))
            {
                QuestCloseOutcome parent = CloseParent(facts, runtime);
                result.ParentClosed = parent.Closed;
                result.Outcome = parent;
                result.Closed = result.Closed || parent.Closed;
            }
            else
            {
                result.Outcome = new QuestCloseOutcome
                {
                    Closed = result.Closed,
                    IsParent = false,
                    QuestId = facts.QuestId,
                    SubId = result.SubId,
                };
            }

            return result;
        }

        /// <summary>
        /// AS3 <c>Quest.chGive</c> probe (<c>Quest.as:444-497</c>): whether any give stage can accept
        /// items right now. Side-effect free.
        /// </summary>
        public static bool CanGive(QuestFacts facts, QuestRuntimeState runtime, Func<string, int> countOf)
        {
            return Give(facts, runtime, countOf, commit: false).Giveable;
        }

        /// <summary>
        /// AS3 <c>Quest.chGive(param1, commit)</c> (<c>Quest.as:444-497</c>). A single commit hands in
        /// every available give stage, pays <c>pay * count</c> caps and closes the completed stages.
        /// </summary>
        public static QuestGiveResult Give(QuestFacts facts, QuestRuntimeState runtime,
                                           Func<string, int> countOf, bool commit)
        {
            var result = new QuestGiveResult
            {
                Committed = commit,
                Withdrawals = new List<QuestWithdrawal>(),
                ClosedSubIds = new List<string>(),
            };

            if (facts?.Subs == null || runtime?.Subs == null) return result;
            if (runtime.State == (int)QuestState.Done) return result;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null) continue;
                if (string.IsNullOrEmpty(factsSub.Give)) continue;
                if (string.IsNullOrEmpty(factsSub.Collect)) continue;

                QuestSubState sub = runtime.FindSub(factsSub.SubId);
                if (sub == null) continue;

                int remaining = factsSub.Kol - sub.Gived;
                if (remaining <= 0) continue;

                int held = countOf != null ? countOf(factsSub.Collect) : sub.Est;
                if (held <= 0) continue;

                int amount = held > remaining ? remaining : held;
                if (amount <= 0) continue;

                result.Giveable = true;
                if (!commit) continue;

                result.Withdrawals.Add(new QuestWithdrawal
                {
                    Id = factsSub.Collect,
                    Count = amount,
                    ColTip = 0,
                });

                sub.Gived += amount;
                if (factsSub.Pay > 0) result.CapsPayout += amount * factsSub.Pay;
                sub.Est = 0;

                if (sub.Gived >= factsSub.Kol)
                {
                    sub.State = (int)QuestState.Done;
                    result.ClosedSubIds.Add(sub.SubId);
                }
            }

            if (!commit) return result;

            int before = runtime.State;

            // AS3 parent chGive calls this.check(null). Re-evaluate the other stages against the same
            // inventory probe; a kill/unit sub whose id has no inventory row is left alone (the
            // previous value of incQuests must survive).
            if (countOf != null)
            {
                Check(facts, runtime, countOf, null, id => countOf(id) > 0);
            }

            if (before != (int)QuestState.Done && runtime.State == (int)QuestState.Done)
            {
                result.ParentClosed = true;
                result.Outcome = ParentPayout(facts);
            }
            else
            {
                result.Outcome = new QuestCloseOutcome
                {
                    Closed = result.ClosedSubIds.Count > 0,
                    IsParent = false,
                    QuestId = facts.QuestId,
                    SubId = result.ClosedSubIds.Count > 0
                        ? result.ClosedSubIds[result.ClosedSubIds.Count - 1]
                        : string.Empty,
                };
            }

            return result;
        }

        /// <summary>
        /// The <c>check</c> completion test: every sub that is <b>not</b> <c>nn</c> is done. Distinct from
        /// <see cref="IsClosed"/>, which requires the optional ones too.
        /// </summary>
        public static bool AllRequiredSubsDone(QuestFacts facts, QuestRuntimeState runtime)
        {
            if (facts?.Subs == null || runtime == null) return true;

            for (int i = 0; i < facts.Subs.Count; i++)
            {
                QuestSubFacts factsSub = facts.Subs[i];
                if (factsSub == null || factsSub.Optional) continue;

                QuestSubState sub = runtime.FindSub(factsSub.SubId);
                if (sub != null && sub.State < (int)QuestState.Done) return false;
            }

            return true;
        }

        /// <summary>Invariant-culture parse with a default, so a non-numeric <c>@n</c> cannot throw out of
        /// a script command. <c>int("-1")</c> in AS3 yields <c>-1</c>; <c>int("wait")</c> yields
        /// <c>0</c>, which is why the default is not applied on a successful-but-zero parse.</summary>
        public static int ParseIntOrDefault(string raw, int fallback)
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            return int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out int value)
                ? value
                : 0;
        }
    }
}
