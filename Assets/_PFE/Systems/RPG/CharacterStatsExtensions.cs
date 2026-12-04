using System;
using System.Linq;
using UnityEngine;

namespace PFE.Systems.RPG
{
    /// <summary>
    /// Extension methods for CharacterStats to support improved save/load functionality.
    /// This provides JSON serialization support that works with Unity's JsonUtility.
    /// </summary>
    public static class CharacterStatsExtensions
    {
        /// <summary>
        /// Create RPGSaveData from CharacterStats for JSON serialization.
        /// This is the preferred method for saving as it produces proper JSON.
        /// </summary>
        public static RPGSaveData CreateSaveData(this CharacterStats stats)
        {
            return RPGSaveData.FromCharacterStats(stats);
        }

        /// <summary>
        /// Load data from RPGSaveData into CharacterStats.
        /// Returns true if successful, false otherwise.
        /// </summary>
        public static bool LoadSaveData(this CharacterStats stats, RPGSaveData data)
        {
            if (stats == null || data == null)
            {
                Debug.LogError("[CharacterStatsExtensions] Cannot load null data");
                return false;
            }

            // Validate data before loading
            if (!data.Validate())
            {
                Debug.LogError("[CharacterStatsExtensions] Save data validation failed");
                return false;
            }

            try
            {
                stats.ApplyRpgSaveData(data);

                Debug.Log($"[CharacterStatsExtensions] Loaded save data: {data.GetSummary()}");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[CharacterStatsExtensions] Failed to load save data: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Save CharacterStats to JSON string.
        /// </summary>
        public static string SaveToJson(this CharacterStats stats)
        {
            var data = stats.CreateSaveData();
            return data?.ToJson() ?? null;
        }

        /// <summary>
        /// Load CharacterStats from JSON string.
        /// Returns true if successful, false otherwise.
        /// </summary>
        public static bool LoadFromJson(this CharacterStats stats, string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                Debug.LogError("[CharacterStatsExtensions] Cannot load from null/empty JSON");
                return false;
            }

            var data = RPGSaveData.FromJson(json);
            if (data == null)
            {
                Debug.LogError("[CharacterStatsExtensions] Failed to parse JSON");
                return false;
            }

            return stats.LoadSaveData(data);
        }

        /// <summary>
        /// Get all skill IDs from CharacterStats.
        /// This is a helper method for save functionality.
        /// </summary>
        public static string[] GetAllSkillIds(this CharacterStats stats)
        {
            if (stats != null)
            {
                return stats.GetAllSkillIds().ToArray();
            }

            return new string[]
            {
                "tele", "melee", "smallguns", "energy", "explosives", "magic",
                "repair", "medic", "lockpick", "science", "sneak", "barter", "survival",
                "attack", "defense", "knowl"
            };
        }

        /// <summary>
        /// Get all perk IDs from the perk database.
        /// This is a helper method for save functionality.
        /// </summary>
        public static string[] GetAllPerkIds(this CharacterStats stats)
        {
            if (stats != null)
            {
                return stats.GetAllPerkIds();
            }

            return Array.Empty<string>();
        }

    }
}
