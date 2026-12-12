using UnityEngine;
using PFE.UI.MainMenu;

namespace PFE.Core
{
    /// <summary>
    /// Small static bridge for boot-time scene transitions.
    /// </summary>
    public static class GameBootData
    {
        /// <summary>
        /// The gameplay scene. One literal for both directions of the hand-off: the menu starts a
        /// game by loading it, and an in-game cross-land load reloads it so boot can build the saved
        /// land. Two copies of this string would drift the first time a scene is renamed.
        /// </summary>
        public const string GameSceneName = "SampleScene";

        /// <summary>The title screen. Named here for the same reason as <see cref="GameSceneName"/>.</summary>
        public const string MainMenuSceneName = "MainMenuScene";

        private static NewGameSettings _pendingNewGame;

        public static bool HasPendingNewGame => _pendingNewGame != null;

        public static void SetPendingNewGame(NewGameSettings settings)
        {
            _pendingNewGame = settings?.Clone();

            if (_pendingNewGame != null)
            {
                Debug.Log(
                    $"[GameBootData] Stored new game settings: name={_pendingNewGame.playerName}, " +
                    $"difficulty={_pendingNewGame.difficulty}, flags={_pendingNewGame.ruleFlags}");
            }
        }

        public static NewGameSettings PeekPendingNewGame()
        {
            return _pendingNewGame?.Clone();
        }

        /// <summary>
        /// The pending new game's difficulty as the Oracle's <c>globalDif</c> index (0..4), or
        /// <paramref name="fallback"/> when no new game is pending.
        ///
        /// <para><b>The two numbering schemes already agree, so there is no translation to get
        /// wrong.</b> <c>NewGameDifficulty</c> runs 0..4 with <c>Normal = 2</c>; the Oracle's
        /// <c>globalDif</c> runs 0..4 with a default of 2 (<c>Game.as:41</c>). This exists so the boot
        /// seed (<c>GameManager</c>) and the Pip-Buck readout can both go through one place without either
        /// of them depending on <c>NewGameSettings</c>' type.</para>
        /// </summary>
        public static int PendingDifficultyIndex(int fallback = 2)
        {
            return _pendingNewGame != null ? (int)_pendingNewGame.difficulty : fallback;
        }

        /// <summary>
        /// The pending new game's optional-rule bitset, or <paramref name="fallback"/> when no new game
        /// is pending.
        ///
        /// <para><b>Why the raw int and not the enum.</b> Same reason as
        /// <see cref="PendingDifficultyIndex"/>: the boot seed (<c>GameManager</c>) and the save restore
        /// (<c>SaveManager</c>) both need the value, and neither should have to reference
        /// <c>NewGameSettings</c>' type to get it. The bits are <c>NewGameRuleFlags</c> either way, and
        /// <c>RunRules</c> is the one place that interprets them.</para>
        /// </summary>
        public static int PendingRuleFlags(int fallback = 0)
        {
            return _pendingNewGame != null ? (int)_pendingNewGame.ruleFlags : fallback;
        }

        public static NewGameSettings ConsumePendingNewGame()
        {
            NewGameSettings settings = _pendingNewGame?.Clone();
            _pendingNewGame = null;
            return settings;
        }

        public static void ClearPendingNewGame()
        {
            _pendingNewGame = null;
        }

        // ── Pending load ────────────────────────────────────────────────────────────────────────────
        //
        // The other half of the menu's hand-off, and the one that did not exist: `Continue` and
        // `Load game` had no way to tell the game scene *which* save to open. They could only show a
        // list, because the scene they hand off to boots from scratch and knew nothing about a load.
        //
        // Same contract as the new-game bridge above — a static, written before the scene transition
        // and consumed exactly once — because the two scenes share no object and `PFE.View.asmdef`
        // cannot reference the scene adapters. Unlike the new game, this one is NOT cleared by the
        // load itself: `SaveManager.LoadGame` clears the new-game hand-off (a load must not seed
        // identity) but must leave this alone, or a failed load would forget what it was asked to do
        // and the player would land in a fresh world with no explanation.

        private static string _pendingLoadSaveId;
        private static string _pendingLoadLandId;

        public static bool HasPendingLoad => !string.IsNullOrEmpty(_pendingLoadSaveId);

        /// <summary>
        /// Ask the next game-scene boot to open <paramref name="saveId"/> instead of starting fresh.
        /// </summary>
        /// <param name="saveId">The slot to load.</param>
        /// <param name="landId">
        /// The land the save was made in, when known. Carried so boot can report a cross-land load
        /// before it restores room coordinates into the wrong land; see
        /// <c>SaveManager.WarnOnCrossLandLoad</c>.
        /// </param>
        public static void SetPendingLoad(string saveId, string landId = null)
        {
            _pendingLoadSaveId = string.IsNullOrEmpty(saveId) ? null : saveId;
            _pendingLoadLandId = landId;

            if (_pendingLoadSaveId != null)
            {
                Debug.Log($"[GameBootData] Stored pending load: save={_pendingLoadSaveId}, " +
                          $"land={(string.IsNullOrEmpty(landId) ? "(unknown)" : landId)}");
            }
        }

        /// <summary>The pending save id, without consuming it. <c>null</c> when none is pending.</summary>
        public static string PeekPendingLoadSaveId()
        {
            return _pendingLoadSaveId;
        }

        /// <summary>The land the pending save was made in, or <c>null</c> when unknown.</summary>
        public static string PeekPendingLoadLandId()
        {
            return _pendingLoadLandId;
        }

        /// <summary>
        /// Take the pending save id and clear it — the boot-time reader's call, so a second boot in the
        /// same process does not silently reopen the save the first one already loaded.
        /// </summary>
        public static string ConsumePendingLoad()
        {
            string saveId = _pendingLoadSaveId;
            ClearPendingLoad();
            return saveId;
        }

        public static void ClearPendingLoad()
        {
            _pendingLoadSaveId = null;
            _pendingLoadLandId = null;
        }
    }
}
