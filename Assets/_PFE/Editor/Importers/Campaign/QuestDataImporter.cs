using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using PFE.Data.Definitions.Campaign;

namespace PFE.Editor.Importers
{
    /// <summary>
    /// Imports QuestDefinition assets from GameData.as into Unity.
    /// Creates ScriptableObjects for all main and side quests with their
    /// sub-stages, collection objectives, and reward payoffs.
    /// </summary>
    public static class QuestDataImporter
    {
        public const string QuestsDirectory = "Assets/_PFE/Data/Resources/Campaign/Quests";

        [MenuItem("PFE/Campaign/Import Quests from GameData.as")]
        public static void ImportAllMenu()
        {
            ImportAll(interactive: true);
        }

        public static List<QuestDefinition> ImportAll(bool interactive = false)
        {
            string content = CampaignDataImporter.LoadGameDataContent();
            if (string.IsNullOrEmpty(content))
            {
                Debug.LogError("[QuestDataImporter] Could not load GameData.as content!");
                return new List<QuestDefinition>();
            }

            EnsureDirectories();

            var quests = ImportQuestsFromContent(content);
            CampaignDataImporter.UpdateCatalog(null, quests);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Debug.Log($"[QuestDataImporter] Successfully imported {quests.Count} QuestDefinitions into {QuestsDirectory}.");

            if (interactive)
            {
                EditorUtility.DisplayDialog(
                    "Quest Import Complete",
                    $"Successfully imported {quests.Count} Quest Definitions into {QuestsDirectory}.",
                    "OK"
                );
            }

            return quests;
        }

        private static void EnsureDirectories()
        {
            if (!Directory.Exists("Assets/_PFE/Data/Resources/Campaign"))
            {
                Directory.CreateDirectory("Assets/_PFE/Data/Resources/Campaign");
            }
            if (!Directory.Exists(QuestsDirectory))
            {
                Directory.CreateDirectory(QuestsDirectory);
            }
        }

        public static List<QuestDefinition> ImportQuestsFromContent(string content)
        {
            var parsedQuests = CampaignDataParser.ParseQuests(content);
            var results = new List<QuestDefinition>();

            foreach (var parsed in parsedQuests)
            {
                string id = parsed.questId;
                if (string.IsNullOrEmpty(id)) continue;

                string assetPath = $"{QuestsDirectory}/{id}.asset";
                var questDef = AssetDatabase.LoadAssetAtPath<QuestDefinition>(assetPath);
                if (questDef == null)
                {
                    questDef = ScriptableObject.CreateInstance<QuestDefinition>();
                    AssetDatabase.CreateAsset(questDef, assetPath);
                }

                EditorUtility.CopySerialized(parsed, questDef);
                questDef.schemaVersion = QuestDefinition.CurrentSchemaVersion;
                EditorUtility.SetDirty(questDef);
                results.Add(questDef);
            }

            return results;
        }

        [MenuItem("PFE/Campaign/Validate Quest Assets")]
        public static void ValidateShippedAssetsMenu()
        {
            string content = CampaignDataImporter.LoadGameDataContent();
            List<string> issues = ValidateShippedAssets(content);
            EditorUtility.DisplayDialog(
                issues.Count == 0 ? "Quest Assets OK" : "Quest Assets Stale",
                issues.Count == 0
                    ? "All shipped quest assets match GameData.as and the current schema."
                    : string.Join("\n", issues.GetRange(0, Math.Min(issues.Count, 20))),
                "OK");
        }

        public static List<string> ValidateShippedAssets(string content)
        {
            var issues = new List<string>();
            if (string.IsNullOrEmpty(content))
            {
                issues.Add("GameData.as content is missing.");
                return issues;
            }

            List<QuestDefinition> parsed = CampaignDataParser.ParseQuests(content);
            for (int i = 0; i < parsed.Count; i++)
            {
                QuestDefinition expected = parsed[i];
                string assetPath = $"{QuestsDirectory}/{expected.questId}.asset";
                QuestDefinition actual = AssetDatabase.LoadAssetAtPath<QuestDefinition>(assetPath);
                if (actual == null)
                {
                    issues.Add($"{expected.questId}: asset missing at {assetPath}");
                    continue;
                }

                if (actual.schemaVersion < QuestDefinition.CurrentSchemaVersion)
                {
                    issues.Add($"{expected.questId}: schemaVersion {actual.schemaVersion} < {QuestDefinition.CurrentSchemaVersion}");
                }

                if (actual.stages.Count != expected.stages.Count)
                {
                    issues.Add($"{expected.questId}: stages {actual.stages.Count} != {expected.stages.Count}");
                    continue;
                }

                for (int s = 0; s < expected.stages.Count; s++)
                {
                    QuestStageDefinition a = actual.stages[s];
                    QuestStageDefinition e = expected.stages[s];
                    if (a.isHidden != e.isHidden || a.isInvisible != e.isInvisible ||
                        a.turnInItemId != e.turnInItemId || a.reportNpcId != e.reportNpcId ||
                        a.pay != e.pay || a.canBeUse != e.canBeUse)
                    {
                        issues.Add($"{expected.questId}[{s}]: stale stage fields");
                    }
                }

                if (actual.deposits.Count != expected.deposits.Count)
                {
                    issues.Add($"{expected.questId}: deposits {actual.deposits.Count} != {expected.deposits.Count}");
                }

                if (actual.nextQuestIds.Count != expected.nextQuestIds.Count)
                {
                    issues.Add($"{expected.questId}: nextQuestIds {actual.nextQuestIds.Count} != {expected.nextQuestIds.Count}");
                }
            }

            return issues;
        }
    }
}
