using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.Systems.Campaign
{
    /// <summary>
    /// The real <see cref="IQuestRewardHost"/> — the port of the three payout halves of
    /// <c>Quest.close</c> (<c>Quest.as:613-689</c>).
    ///
    /// <para><b>What this closes.</b> Until now the only registration was a null factory
    /// (<c>GameLifetimeScope.cs:305</c>), so every completed quest logged "owes N xp, but no
    /// IQuestRewardHost is wired, so the payout was dropped" and paid nothing. That is a whole
    /// progression axis — 19 quests carry <c>@xp</c>, 3 carry <c>@sp</c>, 40 carry <c>@rep</c> and 77
    /// <c>&lt;reward&gt;</c> rows exist across the shipped quests — reading as "these quests pay
    /// nothing".</para>
    ///
    /// <para><b>Resolution is per call, and that is load-bearing.</b> <c>PlayerController</c> and its
    /// <c>CharacterStats</c>/<c>PlayerInventory</c> components are scene objects: a respawn, a room
    /// rebuild or a scene reload hands the game different instances. Holding the first one found would
    /// leave quests paying a destroyed object, which throws nothing and changes nothing — the exact
    /// failure shape <see cref="PFE.Systems.Map.Scripting.ScriptPlayerHost"/> documents for the same
    /// reason.</para>
    ///
    /// <para><b>Reputation is reported, not invented.</b> The port has no reputation system
    /// (<c>PipBuckBootstrapper.cs:564</c> records the same absence), so <c>@rep</c> — which 40 quests
    /// carry — cannot be granted. It is reported once by name rather than dropped, so "the quest paid
    /// no reputation" stays distinguishable from "reputation does not exist yet".</para>
    /// </summary>
    public sealed class QuestRewardHost : IQuestRewardHost
    {
        private readonly Func<CharacterStats> _stats;
        private readonly Func<PlayerInventory> _inventory;
        private readonly Action<string> _report;
        private readonly IQuestFeedbackHost _feedback;
        private readonly PipTextTable _text;

        /// <summary>Keys already reported, so a payout that is genuinely unimplemented does not fill the
        /// console once per quest.</summary>
        private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);

        public QuestRewardHost(
            Func<CharacterStats> stats = null,
            Func<PlayerInventory> inventory = null,
            Action<string> report = null,
            IQuestFeedbackHost feedback = null,
            PipTextTable text = null)
        {
            _stats = stats;
            _inventory = inventory;
            _report = report ?? (message => Debug.LogWarning(message));
            _feedback = feedback;
            _text = text;
        }

        /// <summary>XP granted through this host. For tests and the debug overlay.</summary>
        public int XpGranted { get; private set; }

        /// <summary>Skill points granted through this host.</summary>
        public int SkillPointsGranted { get; private set; }

        /// <summary>Item rows handed to the inventory, including ones the inventory then refused.</summary>
        public int ItemsGranted { get; private set; }

        /// <summary>Item rows actually removed. For tests.</summary>
        public int ItemsWithdrawn { get; private set; }

        /// <summary>Reputation granted through this host. For tests.</summary>
        public int ReputationGranted { get; private set; }

        /// <summary>AS3 <c>addSkillPoint</c> / <c>expa</c> / <c>rep +=</c> (<c>Quest.as:645-656</c>).</summary>
        public void GrantQuestRewards(string questId, int xp, int sp, int reputation)
        {
            if (xp == 0 && sp == 0 && reputation == 0) return;

            CharacterStats stats = _stats?.Invoke();
            if (stats == null)
            {
                if (xp != 0 || sp != 0)
                {
                    ReportOnce("(player stats)",
                        $"[QuestRewardHost] quest '{questId}' owes {xp} xp and {sp} sp, but no " +
                        "CharacterStats is reachable, so the payout was dropped.");
                }

                if (reputation != 0)
                {
                    ReportOnce("(reputation)",
                        $"[QuestRewardHost] quest '{questId}' owes {reputation} reputation, but no " +
                        "CharacterStats is reachable, so it was dropped. AS3 adds it to " +
                        "World.w.pers.rep (Quest.as:653-656).");
                }

                return;
            }

            if (xp != 0)
            {
                XpGranted += xp;
                stats.AddXp(xp);
            }

            if (sp != 0)
            {
                SkillPointsGranted += sp;
                stats.GrantSkillPoints(sp);
            }

            if (reputation != 0)
            {
                ReputationGranted += reputation;
                stats.AddReputation(reputation);
            }
        }

        /// <summary>
        /// AS3 <c>World.w.invent.take(new Item("", id, kol), 2)</c> (<c>Quest.as:661-676</c>).
        ///
        /// <para><b>Resolution order is <c>Item.itemTip()</c>'s, not a guess</b> — the id is looked up in
        /// the item table first and the weapon table second, exactly as
        /// <c>ContainerPropPresenter.SpillAuthoredItems</c> does for container rows. It matters for real
        /// data: several reward ids (<c>x37</c>, <c>plagr</c>, <c>pp127mm^1</c>, <c>p50mg</c>, …) are
        /// weapons with no item row, and <c>money</c> — the most common reward of all — is an ordinary
        /// item row, so neither path needs a special case.</para>
        /// </summary>
        public void GrantQuestItems(string questId, IReadOnlyList<QuestReward> rewards)
        {
            if (rewards == null || rewards.Count == 0) return;

            PlayerInventory inventory = _inventory?.Invoke();
            if (inventory == null)
            {
                ReportOnce("(inventory)",
                    $"[QuestRewardHost] quest '{questId}' grants items, but no PlayerInventory is " +
                    "reachable, so they were dropped.");
                return;
            }

            for (int i = 0; i < rewards.Count; i++)
            {
                QuestReward reward = rewards[i];
                if (string.IsNullOrEmpty(reward.ItemId)) continue;

                int count = reward.Count <= 0 ? 1 : reward.Count;
                ItemsGranted++;

                CampaignDataParser.SplitVariant(reward.ItemId, out string baseId, out int variant);

                ItemDefinition item = inventory.ResolveItem(baseId);
                if (item != null)
                {
                    if (item.IsArmour)
                    {
                        EnsureArmorGranted(inventory, baseId, item);
                        _feedback?.Reward(baseId, 1);
                        continue;
                    }

                    inventory.Inventory?.AddItem(item, count);

                    if (string.Equals(item.legacyTip, PFE.Systems.Inventory.InventoryCategoryRules.ExplosiveTip,
                                      StringComparison.Ordinal))
                    {
                        EnsureWeaponGranted(inventory, baseId, 0);
                    }

                    _feedback?.Reward(baseId, count);
                    continue;
                }

                WeaponDefinition weapon = inventory.ResolveWeapon(baseId);
                if (weapon != null)
                {
                    // AS3 hands the weapon to `invent.take`, which routes a weapon id to the weapon
                    // dictionary. `AddWeapon` is the port's equivalent; it takes an id, not a row.
                    // AS3 forces a weapon's kol to 1 regardless of the reward row's @kol.
                    inventory.Inventory?.AddWeapon(baseId, float.MaxValue, 0, WeaponRespect.Active, variant);
                    _feedback?.Reward(baseId, 1);
                    continue;
                }

                ItemDefinition armor = inventory.Inventory?.ArmorDefinitionResolver?.Invoke(baseId);
                if (armor != null && armor.IsArmour)
                {
                    EnsureArmorGranted(inventory, baseId, armor);
                    _feedback?.Reward(baseId, 1);
                    continue;
                }

                // A reward id that resolves to neither table is authored data the port cannot honour.
                // Reported per id rather than per call, because the two halves fail for different
                // reasons and the id is the actionable part.
                ReportOnce("reward:" + reward.ItemId,
                    $"[QuestRewardHost] quest '{questId}' rewards '{reward.ItemId}' x{count}, but no " +
                    "item, weapon or armour definition with that id exists in the port's tables.");
            }
        }

        private void EnsureWeaponGranted(PlayerInventory inventory, string baseId, int variant)
        {
            GameInventory bag = inventory?.Inventory;
            if (bag == null || string.IsNullOrEmpty(baseId)) return;
            if (bag.Weapons.ContainsKey(baseId)) return;
            if (inventory.ResolveWeapon(baseId) == null) return;
            bag.AddWeapon(baseId, float.MaxValue, 0, WeaponRespect.Active, variant);
        }

        private static void EnsureArmorGranted(PlayerInventory inventory, string baseId, ItemDefinition armor)
        {
            GameInventory bag = inventory?.Inventory;
            if (bag == null || armor == null || string.IsNullOrEmpty(baseId)) return;
            if (bag.Armors.ContainsKey(baseId)) return;
            bag.AddArmor(baseId);
        }

        /// <summary>
        /// AS3 <c>minusItem</c> / <c>remWeapon</c> (<c>Quest.as:613-643</c>). The Oracle's branch is on
        /// <c>colTip</c>: <c>0</c> removes from the item dictionary, <c>1</c> from the weapon
        /// dictionary, and any other value removes nothing at all — which is reproduced rather than
        /// widened, because widening it would delete weapons the Oracle leaves alone.
        /// </summary>
        public void WithdrawQuestItems(string questId, IReadOnlyList<QuestWithdrawal> withdrawals)
        {
            if (withdrawals == null || withdrawals.Count == 0) return;

            PlayerInventory inventory = _inventory?.Invoke();
            if (inventory == null)
            {
                ReportOnce("(inventory)",
                    $"[QuestRewardHost] quest '{questId}' withdraws collected items, but no " +
                    "PlayerInventory is reachable, so they were left in place.");
                return;
            }

            for (int i = 0; i < withdrawals.Count; i++)
            {
                QuestWithdrawal withdrawal = withdrawals[i];
                if (string.IsNullOrEmpty(withdrawal.Id)) continue;

                int count = withdrawal.Count <= 0 ? 1 : withdrawal.Count;

                if (withdrawal.ColTip == 0)
                {
                    if (inventory.Inventory != null && inventory.Inventory.RemoveItem(withdrawal.Id, count))
                    {
                        ItemsWithdrawn++;
                        _feedback?.Withdraw(withdrawal.Id, count);
                    }
                }
                else if (withdrawal.ColTip == 1)
                {
                    if (inventory.Inventory != null && inventory.Inventory.RemoveWeapon(withdrawal.Id))
                    {
                        ItemsWithdrawn++;
                        _feedback?.Withdraw(withdrawal.Id, 1);
                    }
                }
                // Any other colTip: the Oracle's two `if`s both fall through, so nothing happens.
            }
        }

        private void ReportOnce(string key, string message)
        {
            if (_reported.Add(key)) _report(message);
        }
    }
}
