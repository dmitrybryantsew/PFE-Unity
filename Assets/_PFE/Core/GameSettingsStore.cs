using System;
using System.IO;
using UnityEngine;

namespace PFE.Core
{
    /// <summary>
    /// Where the player's settings live between sessions.
    ///
    /// <para><b>Injectable for the same reason <c>IModConfigStore</c> is.</b> A fixture that wants to
    /// prove "save then load is an identity" must not touch the real
    /// <c>Application.persistentDataPath</c>, and must not depend on the machine having one.</para>
    /// </summary>
    public interface IGameSettingsStore
    {
        GameSettingsSnapshot Load();
        void Save(GameSettingsSnapshot snapshot);
    }

    /// <summary>
    /// Stores the settings as <c>settings.json</c> next to the saves.
    ///
    /// <para><b>The path is a property, not a field.</b> <c>Application.persistentDataPath</c> is an
    /// ECall and throws in the offline harness, so it must not be evaluated when an explicit path was
    /// supplied — which is exactly the case every test uses. Resolving it lazily in the getter keeps
    /// the type constructible in a fixture while still defaulting to the real location in a build.</para>
    ///
    /// <para><b>Failure is quiet and documented.</b> A missing file is the normal first run and
    /// returns <see cref="GameSettingsSnapshot.Defaults"/>; an unreadable or corrupt file logs once
    /// and does the same. Refusing to boot over a settings file would be a worse outcome than
    /// starting with the defaults the player can then change back.</para>
    /// </summary>
    public sealed class JsonFileGameSettingsStore : IGameSettingsStore
    {
        /// <summary>The file name, in <c>Application.persistentDataPath</c>.</summary>
        public const string DefaultFileName = "settings.json";

        private readonly string _explicitFilePath;

        /// <summary>
        /// Where a failure is reported. Injectable because <c>Debug.LogWarning</c> is an ECall: a
        /// fixture that exercises the corrupt-file and read-only paths would throw
        /// <c>SecurityException</c> before reaching its assertion, and those two paths are exactly the
        /// ones worth pinning.
        /// </summary>
        private readonly Action<string> _logWarning;

        public JsonFileGameSettingsStore(string filePath = null, Action<string> logWarning = null)
        {
            _explicitFilePath = filePath;
            _logWarning = logWarning ?? (message => Debug.LogWarning(message));
        }

        public string FilePath => string.IsNullOrEmpty(_explicitFilePath)
            ? Path.Combine(Application.persistentDataPath, DefaultFileName)
            : _explicitFilePath;

        public GameSettingsSnapshot Load()
        {
            string path = FilePath;

            try
            {
                if (!File.Exists(path))
                {
                    // First run. Silent: a log line here would fire on every fresh install.
                    return GameSettingsSnapshot.Defaults;
                }

                string json = File.ReadAllText(path);
                if (GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot snapshot))
                {
                    return snapshot;
                }

                _logWarning($"[GameSettingsStore] '{path}' is not a readable settings document; " +
                            "starting from the defaults. The file is left alone, so it can be " +
                            "inspected or deleted by hand.");
            }
            catch (Exception ex)
            {
                _logWarning($"[GameSettingsStore] Failed to read '{path}': {ex.Message}. " +
                            "Starting from the defaults.");
            }

            return GameSettingsSnapshot.Defaults;
        }

        public void Save(GameSettingsSnapshot snapshot)
        {
            string path = FilePath;

            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(path, GameSettingsCodec.Encode(snapshot));
            }
            catch (Exception ex)
            {
                // A read-only install directory is the realistic case. The in-memory settings still
                // apply for this session, so the only loss is persistence — worth saying, not worth
                // interrupting play for.
                _logWarning($"[GameSettingsStore] Failed to write '{path}': {ex.Message}. " +
                            "The change applies to this session but will not survive a restart.");
            }
        }
    }

    /// <summary>
    /// A store that keeps the snapshot in memory. For fixtures, and for a headless harness that must
    /// not write to the user's real settings file.
    /// </summary>
    public sealed class InMemoryGameSettingsStore : IGameSettingsStore
    {
        private GameSettingsSnapshot _snapshot;

        public InMemoryGameSettingsStore(GameSettingsSnapshot? initial = null)
        {
            _snapshot = initial ?? GameSettingsSnapshot.Defaults;
        }

        /// <summary>How many times <see cref="Save"/> was called — lets a test prove the UI persisted.</summary>
        public int SaveCount { get; private set; }

        public GameSettingsSnapshot Current => _snapshot;

        public GameSettingsSnapshot Load() => _snapshot;

        public void Save(GameSettingsSnapshot snapshot)
        {
            SaveCount++;
            _snapshot = snapshot;
        }
    }
}
