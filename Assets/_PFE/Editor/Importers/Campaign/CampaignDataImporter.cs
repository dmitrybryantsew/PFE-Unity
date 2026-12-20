using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Map;

namespace PFE.Editor.Importers
{
    /// <summary>
    /// Imports LandDefinition assets from GameData.as into Unity.
    /// Generates ScriptableObjects for all 31 lands and associates them
    /// with their corresponding imported RoomTemplate assets.
    /// </summary>
    public static class CampaignDataImporter
    {
        public const string LandsDirectory = "Assets/_PFE/Data/Resources/Campaign/Lands";
        public const string CatalogPath = "Assets/_PFE/Data/Resources/CampaignCatalog.asset";

        [MenuItem("PFE/Campaign/Import Campaign Lands from GameData.as")]
        public static void ImportAllMenu()
        {
            ImportAll(interactive: true);
        }

        public static List<LandDefinition> ImportAll(bool interactive = false)
        {
            string content = LoadGameDataContent();
            if (string.IsNullOrEmpty(content))
            {
                Debug.LogError("[CampaignDataImporter] Could not load GameData.as content!");
                return new List<LandDefinition>();
            }

            EnsureDirectories();

            var lands = ImportLandsFromContent(content);
            UpdateCatalog(lands);

            List<string> scriptIssues = ValidateShippedProbScripts(content);
            if (scriptIssues.Count > 0)
            {
                for (int i = 0; i < scriptIssues.Count; i++)
                {
                    Debug.LogError("[CampaignDataImporter] " + scriptIssues[i]);
                }

                Debug.LogError($"[CampaignDataImporter] {scriptIssues.Count} prob script(s) are missing " +
                               "from the generated Land assets — the import is stale.");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Debug.Log($"[CampaignDataImporter] Successfully imported {lands.Count} LandDefinitions into {LandsDirectory}.");

            if (interactive)
            {
                EditorUtility.DisplayDialog(
                    "Campaign Land Import Complete",
                    $"Successfully imported {lands.Count} Land Definitions.\nLinked to room collections in Assets/_PFE/Data/Resources/Rooms/.",
                    "OK"
                );
            }

            return lands;
        }

        public static string LoadGameDataContent()
        {
            string primaryPath = Path.Combine(SourceImportPaths.FeScriptsRoot, "GameData.as");
            if (File.Exists(primaryPath))
            {
                return File.ReadAllText(primaryPath);
            }

            string[] fallbacks = new[]
            {
                @"C:\Users\User\Documents\rustProjects\pfeToUnity\pfe\scripts\fe\GameData.as",
                @"E:\Games\UnityGames\backup from ralph\New folder\pfeToUnity\pfe\scripts\fe\GameData.as"
            };

            foreach (var fallback in fallbacks)
            {
                if (File.Exists(fallback))
                {
                    return File.ReadAllText(fallback);
                }
            }

            return null;
        }

        private static void EnsureDirectories()
        {
            if (!Directory.Exists("Assets/_PFE/Data/Resources/Campaign"))
            {
                Directory.CreateDirectory("Assets/_PFE/Data/Resources/Campaign");
            }
            if (!Directory.Exists(LandsDirectory))
            {
                Directory.CreateDirectory(LandsDirectory);
            }
        }

        public static List<LandDefinition> ImportLandsFromContent(string content)
        {
            var parsedLands = CampaignDataParser.ParseLands(content);
            var results = new List<LandDefinition>();

            foreach (var parsed in parsedLands)
            {
                string id = parsed.landId;
                if (string.IsNullOrEmpty(id)) continue;

                string assetPath = $"{LandsDirectory}/{id}.asset";
                var landDef = AssetDatabase.LoadAssetAtPath<LandDefinition>(assetPath);
                if (landDef == null)
                {
                    landDef = ScriptableObject.CreateInstance<LandDefinition>();
                    AssetDatabase.CreateAsset(landDef, assetPath);
                }

                EditorUtility.CopySerialized(parsed, landDef);

                // Link corresponding RoomTemplates
                landDef.roomTemplates = LinkRoomTemplates(landDef.sourceFileKey);

                EditorUtility.SetDirty(landDef);
                results.Add(landDef);
            }

            return results;
        }

        public static List<RoomTemplate> LinkRoomTemplates(string sourceFileKey)
        {
            var templates = new List<RoomTemplate>();
            if (string.IsNullOrWhiteSpace(sourceFileKey)) return templates;

            string roomFolder = $"Assets/_PFE/Data/Resources/Rooms/{sourceFileKey}";
            if (!Directory.Exists(roomFolder)) return templates;

            string[] guids = AssetDatabase.FindAssets("t:RoomTemplate", new[] { roomFolder });
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var template = AssetDatabase.LoadAssetAtPath<RoomTemplate>(path);
                if (template != null)
                {
                    templates.Add(template);
                }
            }

            templates.Sort((a, b) => string.CompareOrdinal(a.id ?? string.Empty, b.id ?? string.Empty));
            return templates;
        }

        public static void UpdateCatalog(
            List<LandDefinition> lands = null,
            List<QuestDefinition> quests = null,
            List<NpcDefinition> npcs = null,
            List<CampaignScriptDefinition> scripts = null,
            List<VendorDefinition> vendors = null)
        {
            var catalog = AssetDatabase.LoadAssetAtPath<CampaignCatalog>(CatalogPath);
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<CampaignCatalog>();
                AssetDatabase.CreateAsset(catalog, CatalogPath);
            }

            List<LandDefinition> currentLands = lands != null ? lands : catalog.AllLands.ToList();
            List<QuestDefinition> currentQuests = quests != null ? quests : catalog.AllQuests.ToList();
            List<NpcDefinition> currentNpcs = npcs != null ? npcs : catalog.AllNpcs.ToList();
            List<CampaignScriptDefinition> currentScripts = scripts != null ? scripts : catalog.AllScripts.ToList();
            List<VendorDefinition> currentVendors = vendors != null ? vendors : catalog.AllVendors.ToList();

            catalog.SetEntries(currentLands, currentQuests, currentNpcs, currentScripts, currentVendors);
            catalog.startingLandId = "begin";
            catalog.playerHubLandId = "rbl";

            EditorUtility.SetDirty(catalog);
        }

        /// <summary>
        /// Compares every <c>&lt;prob&gt;</c> event script in the oracle source with the shipped
        /// <see cref="LandDefinition"/> asset, reporting any that the asset does not carry. Used by the
        /// importer and by the validation tests so a source script cannot silently go dead again.
        /// </summary>
        public static List<string> ValidateShippedProbScripts(string content)
        {
            var issues = new List<string>();
            if (string.IsNullOrEmpty(content))
            {
                issues.Add("GameData.as content is missing.");
                return issues;
            }

            List<LandDefinition> parsedLands = CampaignDataParser.ParseLands(content);
            for (int l = 0; l < parsedLands.Count; l++)
            {
                LandDefinition expectedLand = parsedLands[l];
                if (expectedLand?.probRooms == null) continue;

                bool anyScript = false;
                for (int p = 0; p < expectedLand.probRooms.Count; p++)
                {
                    ProbRoomDefinition prob = expectedLand.probRooms[p];
                    if (prob != null && (prob.alarmScript != null || prob.inScript != null ||
                                         prob.outScript != null || prob.closeScript != null))
                    {
                        anyScript = true;
                        break;
                    }
                }

                if (!anyScript) continue;

                string assetPath = $"{LandsDirectory}/{expectedLand.landId}.asset";
                LandDefinition actualLand = AssetDatabase.LoadAssetAtPath<LandDefinition>(assetPath);
                if (actualLand == null)
                {
                    issues.Add($"{expectedLand.landId}: asset missing at {assetPath}");
                    continue;
                }

                for (int p = 0; p < expectedLand.probRooms.Count; p++)
                {
                    ProbRoomDefinition expected = expectedLand.probRooms[p];
                    if (expected == null) continue;
                    if (expected.alarmScript == null && expected.inScript == null &&
                        expected.outScript == null && expected.closeScript == null) continue;

                    ProbRoomDefinition actual = actualLand.probRooms?.Find(x => x != null && x.id == expected.id);
                    if (actual == null)
                    {
                        issues.Add($"{expectedLand.landId}/{expected.id}: prob missing from asset");
                        continue;
                    }

                    CompareScript(issues, expectedLand.landId, expected.id, "alarmScript",
                        expected.alarmScript, actual.alarmScript);
                    CompareScript(issues, expectedLand.landId, expected.id, "inScript",
                        expected.inScript, actual.inScript);
                    CompareScript(issues, expectedLand.landId, expected.id, "outScript",
                        expected.outScript, actual.outScript);
                    CompareScript(issues, expectedLand.landId, expected.id, "closeScript",
                        expected.closeScript, actual.closeScript);
                }
            }

            return issues;
        }

        private static void CompareScript(
            List<string> issues,
            string landId,
            string probId,
            string field,
            PFE.Systems.Map.MapObjectScriptData expected,
            PFE.Systems.Map.MapObjectScriptData actual)
        {
            if (expected == null && actual == null) return;
            if (expected == null || actual == null)
            {
                issues.Add($"{landId}/{probId}.{field}: expected {(expected != null)} but asset has {(actual != null)}");
                return;
            }

            if (expected.eventName != actual.eventName ||
                expected.actions == null || actual.actions == null ||
                expected.actions.Count != actual.actions.Count)
            {
                issues.Add($"{landId}/{probId}.{field}: event/action count differs from GameData.as");
                return;
            }

            for (int i = 0; i < expected.actions.Count; i++)
            {
                var e = expected.actions[i];
                var a = actual.actions[i];
                if (e == null || a == null) continue;
                if (e.act != a.act || e.targ != a.targ || e.val != a.val || e.n != a.n ||
                    e.opt1 != a.opt1 || e.opt2 != a.opt2 || e.t != a.t)
                {
                    issues.Add($"{landId}/{probId}.{field}[{i}]: action differs from GameData.as");
                }
            }
        }
    }
}
