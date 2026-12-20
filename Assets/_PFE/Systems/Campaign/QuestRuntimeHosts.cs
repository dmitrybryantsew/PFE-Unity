using System;
using PFE.Systems.Map.Scripting;
using PFE.UI.Common;
using PFE.UI.HUD;
using PFE.UI.PipBuck;

namespace PFE.Systems.Campaign
{
    /// <summary>Local HUD feed for quest <c>infoText</c> lines.</summary>
    public static class QuestFeedbackFeed
    {
        public static event Action<string> LineShown;

        public static int ListenerCount => LineShown?.GetInvocationList().Length ?? 0;

        public static void ShowLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            LineShown?.Invoke(line);
        }
    }

    public sealed class ScriptQuestDialogueHost : IQuestDialogueHost
    {
        public bool PlayDialogue(string dialogueId)
        {
            if (string.IsNullOrEmpty(dialogueId)) return false;
            ScriptSystem system = ScriptSystem.Current;
            return system != null && system.PlayDialogue(dialogueId);
        }
    }

    public sealed class QuestFeedbackHost : IQuestFeedbackHost
    {
        private readonly PipTextTable _text;

        public QuestFeedbackHost(PipTextTable text = null)
        {
            _text = text ?? PipTextTable.Empty;
        }

        public void AddTask(string questId)
            => Show("addTask", QuestTitle(questId), null);

        public void DoneTask(string questId)
            => Show("doneTask", QuestTitle(questId), null);

        public void DoneStage(string questId, string subId)
            => Show("doneStage", StageTitle(questId, subId), null);

        public void Withdraw(string itemId, int count)
            => Show("withdraw", ItemName(itemId), count);

        public void Reward(string itemId, int count)
        {
            if (count > 1) Show("reward", ItemName(itemId), count);
            else Show("reward2", ItemName(itemId), null);
        }

        public void TakeMoney(int amount)
            => Show("takeMoney", amount, null);

        private void Show(string key, object first, object second)
        {
            string line = PickupFeedbackRules.InfoLine(
                _text, key,
                first?.ToString(),
                second?.ToString());
            if (line != null) QuestFeedbackFeed.ShowLine(line);
        }

        private string QuestTitle(string questId)
        {
            string title = _text != null ? _text.TextInTable("txt", questId, 0) : null;
            return string.IsNullOrEmpty(title) ? questId ?? string.Empty : title;
        }

        private string StageTitle(string questId, string subId)
        {
            string key = (questId ?? string.Empty) + (subId ?? string.Empty);
            string title = _text != null ? _text.TextInTable("txt", key, 0) : null;
            return string.IsNullOrEmpty(title) ? "[" + (subId ?? string.Empty) + "]" : title;
        }

        private string ItemName(string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;
            if (_text != null)
            {
                string name = _text.TextInTable("i", id, 0);
                if (string.IsNullOrEmpty(name)) name = _text.TextInTable("w", id, 0);
                if (string.IsNullOrEmpty(name)) name = _text.TextInTable("a", id, 0);
                if (!string.IsNullOrEmpty(name)) return name;
            }

            return id;
        }
    }
}
