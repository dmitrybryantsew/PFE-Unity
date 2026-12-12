using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>
    /// Deserialize world state from file.
    /// Handles JSON deserialization and decompression.
    /// </summary>
    public static class WorldDeserializer
    {
        private static readonly SaveMigrationChain s_migrationChain = new SaveMigrationChain();

        /// <summary>
        /// Global migration chain instance used by WorldDeserializer.
        /// </summary>
        public static SaveMigrationChain MigrationChain => s_migrationChain;

        /// <summary>
        /// Deserialize world from file.
        /// </summary>
        public static WorldSaveData DeserializeWorld(string saveId)
        {
            if (string.IsNullOrEmpty(saveId))
            {
                Debug.LogError("Save ID cannot be null or empty");
                return null;
            }

            try
            {
                string filePath = WorldSerializer.GetSaveFilePath(saveId);

                if (!File.Exists(filePath))
                {
                    Debug.LogError($"Save file not found: {filePath}");
                    return null;
                }

                // Read and decompress
                string json = ReadCompressedJson(filePath);

                if (string.IsNullOrEmpty(json))
                {
                    Debug.LogError($"Failed to read save file: {filePath}");
                    return null;
                }

                // Deserialize from JSON
                WorldSaveData saveData = JsonUtility.FromJson<WorldSaveData>(json);

                if (saveData == null)
                {
                    Debug.LogError($"Failed to deserialize save data from: {filePath}");
                    return null;
                }

                // Apply migrations if needed
                saveData = s_migrationChain.Migrate(saveData);

                // Validate save data
                if (!ValidateSaveData(saveData))
                {
                    Debug.LogError($"Invalid save data in: {filePath}");
                    return null;
                }

                Debug.Log($"World loaded successfully from: {filePath}");
                return saveData;
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to deserialize world: {e.Message}\n{e.StackTrace}");
                return null;
            }
        }

        /// <summary>
        /// Deserialize world from JSON string.
        /// </summary>
        public static WorldSaveData DeserializeFromJson(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                Debug.LogError("JSON cannot be null or empty");
                return null;
            }

            try
            {
                WorldSaveData saveData = JsonUtility.FromJson<WorldSaveData>(json);

                if (saveData == null)
                {
                    Debug.LogError("Failed to deserialize save data from JSON");
                    return null;
                }

                // Apply migrations if needed
                saveData = s_migrationChain.Migrate(saveData);

                if (!ValidateSaveData(saveData))
                {
                    Debug.LogError("Invalid save data from JSON");
                    return null;
                }

                return saveData;
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to deserialize from JSON: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Read and decompress JSON from file.
        /// </summary>
        private static string ReadCompressedJson(string filePath)
        {
            try
            {
                using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress))
                using (var reader = new StreamReader(gzipStream))
                {
                    return reader.ReadToEnd();
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to read compressed JSON: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Validate save data structure and version.
        /// </summary>
        private static bool ValidateSaveData(WorldSaveData saveData)
        {
            if (saveData == null)
            {
                return false;
            }

            // Check required fields
            if (string.IsNullOrEmpty(saveData.saveId))
            {
                Debug.LogError("Save data missing saveId");
                return false;
            }

            if (saveData.timestamp <= 0)
            {
                Debug.LogError($"Invalid timestamp: {saveData.timestamp}");
                return false;
            }

            if (saveData.saveFormatVersion > SaveMigrationChain.CurrentFormatVersion)
            {
                Debug.LogError($"Unsupported save format version: {saveData.saveFormatVersion}");
                return false;
            }

            // Check version compatibility
            if (!IsVersionCompatible(saveData.saveVersion))
            {
                Debug.LogWarning($"Save version {saveData.saveVersion} may not be compatible");
                // Don't fail, just warn - future migration logic would handle this
            }

            // Validate bounds
            if (saveData.minX > saveData.maxX ||
                saveData.minY > saveData.maxY ||
                saveData.minZ > saveData.maxZ)
            {
                Debug.LogError($"Invalid bounds: min({saveData.minX},{saveData.minY},{saveData.minZ}) max({saveData.maxX},{saveData.maxY},{saveData.maxZ})");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Check if save version is compatible with current version.
        /// </summary>
        private static bool IsVersionCompatible(string saveVersion)
        {
            if (string.IsNullOrEmpty(saveVersion))
            {
                return false;
            }

            // For now, accept any version starting with "1."
            // Future versions would implement proper version comparison
            return saveVersion.StartsWith("1.");
        }

        /// <summary>
        /// Get save metadata without loading full data.
        /// </summary>
        public static SaveMetadata GetSaveMetadata(string saveId)
        {
            if (string.IsNullOrEmpty(saveId))
            {
                return null;
            }

            try
            {
                string filePath = WorldSerializer.GetSaveFilePath(saveId);
                if (!File.Exists(filePath))
                {
                    return null;
                }

                // Read just enough to get metadata
                string json = ReadCompressedJson(filePath);
                if (string.IsNullOrEmpty(json))
                {
                    return null;
                }

                // Parse metadata from JSON
                var saveData = JsonUtility.FromJson<WorldSaveData>(json);
                if (saveData == null)
                {
                    return null;
                }

                // The saved land's own runtime row — the stage and the visited flag a rebuild needs to
                // reproduce the map the save's room coordinates refer to. Read here rather than in the
                // boot path so a save file is parsed once, not twice.
                int landStage = 0;
                bool landVisited = false;
                if (saveData.landStates != null && !string.IsNullOrEmpty(saveData.campaignLandId))
                {
                    for (int i = 0; i < saveData.landStates.Length; i++)
                    {
                        if (string.Equals(saveData.landStates[i].id, saveData.campaignLandId,
                                          StringComparison.OrdinalIgnoreCase))
                        {
                            landStage = saveData.landStates[i].st;
                            landVisited = saveData.landStates[i].vis;
                            break;
                        }
                    }
                }

                return new SaveMetadata
                {
                    saveId = saveData.saveId,
                    timestamp = saveData.timestamp,
                    saveVersion = saveData.saveVersion,
                    gameVersion = saveData.gameVersion,
                    roomCount = saveData.rooms != null ? saveData.rooms.Length : 0,
                    fileSize = new FileInfo(filePath).Length,

                    // What the main menu's slot cards display, and what a cross-land load needs.
                    // All three come off the object already parsed above; nothing extra is read.
                    playerName = saveData.player?.characterName ?? string.Empty,
                    landId = saveData.campaignLandId ?? string.Empty,
                    playTime = saveData.playTime > 0 ? saveData.playTime : 0,
                    landStage = landStage,
                    landVisited = landVisited,
                    playerLevel = saveData.player != null && saveData.player.level > 0
                        ? saveData.player.level
                        : 1
                };
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to get save metadata for {saveId}: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Import save from uncompressed JSON file.
        /// </summary>
        public static WorldSaveData ImportFromJson(string importPath)
        {
            if (!File.Exists(importPath))
            {
                Debug.LogError($"Import file not found: {importPath}");
                return null;
            }

            try
            {
                string json = File.ReadAllText(importPath);
                return DeserializeFromJson(json);
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to import save from {importPath}: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Try to repair corrupted save file.
        /// </summary>
        public static bool RepairSave(string saveId)
        {
            try
            {
                string filePath = WorldSerializer.GetSaveFilePath(saveId);
                if (!File.Exists(filePath))
                {
                    return false;
                }

                // Try to read and validate
                string json = ReadCompressedJson(filePath);
                if (string.IsNullOrEmpty(json))
                {
                    return false;
                }

                // Try to deserialize
                WorldSaveData saveData = JsonUtility.FromJson<WorldSaveData>(json);
                if (saveData == null)
                {
                    return false;
                }

                // If we got here, the file is valid
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"Cannot repair save {saveId}: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Check if save file is corrupted.
        /// </summary>
        public static bool IsSaveCorrupted(string saveId)
        {
            try
            {
                string filePath = WorldSerializer.GetSaveFilePath(saveId);
                if (!File.Exists(filePath))
                {
                    return true;  // Missing file is considered corrupted
                }

                // Try to read header only
                using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress))
                using (var reader = new StreamReader(gzipStream))
                {
                    string firstLine = reader.ReadLine();
                    return string.IsNullOrEmpty(firstLine) || !firstLine.TrimStart().StartsWith("{");
                }
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Metadata about a save file.
    /// </summary>
    [Serializable]
    public class SaveMetadata
    {
        public string saveId;
        public long timestamp;
        public string saveVersion;
        public int gameVersion;
        public int roomCount;
        public long fileSize;

        /// <summary>
        /// The saved character's name, or <c>""</c> for a save written before names were stored.
        /// </summary>
        /// <remarks>
        /// The main menu's slot cards show this because the id alone is unreadable: a player choosing
        /// between two saves of the same run cannot tell which is which from a GUID prefix and a
        /// timestamp. Free to read — <see cref="WorldDeserializer.GetSaveMetadata"/> already parses the
        /// whole file to count rooms, so this is one more field off an object it has in hand.
        /// </remarks>
        public string playerName;

        /// <summary>
        /// The land the save was made in (<c>campaignLandId</c>), or <c>""</c> when the save predates
        /// the campaign block. Shown on the slot card, and the value a load needs in order to build the
        /// right land before restoring (see <c>SaveManager.WarnOnCrossLandLoad</c>).
        /// </summary>
        public string landId;

        /// <summary>Played time in seconds. 0 for a save written before it was tracked.</summary>
        public int playTime;

        /// <summary>
        /// The land's descent stage at the moment of the save (<c>LandRuntimeStateSaveData.st</c>),
        /// or 0 when the save has no row for <see cref="landId"/>.
        ///
        /// <para><b>Why boot needs it.</b> A procedural land's layout is a pure function of
        /// (world seed, land id, stage) — <c>WorldBuilder.BuildLand</c> derives its stream from
        /// exactly those three. Rebuilding a saved land at stage 0 would produce a different map from
        /// the one the save's room coordinates refer to.</para>
        /// </summary>
        public int landStage;

        /// <summary>
        /// Whether the saved land had already been visited. Restored so a cross-land boot build does
        /// not take the "first visit" layout branch and generate a fresh map under the save's rooms.
        /// </summary>
        public bool landVisited;

        /// <summary>
        /// The player's level at the moment of the save. Boot passes it to the land entry plan so the
        /// rebuilt land's run difficulty is the one the save was made at, not a level-1 assumption.
        /// </summary>
        public int playerLevel;

        /// <summary>
        /// Get display name for this save.
        /// </summary>
        public string GetDisplayName()
        {
            DateTime saveTime = DateTimeOffset.FromUnixTimeSeconds(timestamp).LocalDateTime;
            // Guarded: `Substring(0, 8)` throws on an id shorter than eight characters, and a
            // hand-edited or imported save can carry any id at all. A menu that throws while listing
            // slots is worse than a short label.
            string shortId = string.IsNullOrEmpty(saveId)
                ? "unknown"
                : (saveId.Length <= 8 ? saveId : saveId.Substring(0, 8));
            return $"Save {shortId} - {saveTime:yyyy-MM-dd HH:mm}";
        }

        /// <summary>
        /// Get timestamp as DateTime.
        /// </summary>
        public DateTime GetDateTime()
        {
            return DateTimeOffset.FromUnixTimeSeconds(timestamp).LocalDateTime;
        }

        /// <summary>
        /// Get file size as formatted string.
        /// </summary>
        public string GetFileSizeString()
        {
            if (fileSize < 1024)
            {
                return $"{fileSize} B";
            }
            else if (fileSize < 1024 * 1024)
            {
                return $"{fileSize / 1024.0:F1} KB";
            }
            else
            {
                return $"{fileSize / (1024.0 * 1024.0):F1} MB";
            }
        }
    }
}
