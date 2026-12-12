using Cysharp.Threading.Tasks;
using UnityEngine;

namespace PFE.Core
{
    /// <summary>
    /// The two ways out of a game session, in one place — <b>the seam every "leave this world" path
    /// goes through</b>.
    ///
    /// <para><b>Why these two calls needed a home.</b> Three different screens now end a session:
    /// PipBuck page 5's Return to Main Menu, its cross-land load, and the game-over overlay. Before
    /// this type each of the first two lived in <c>PipBuckBootstrapper</c> as a private method, so a
    /// third caller would have had to copy the two-line body — and the two lines are not arbitrary.
    /// <b>The pending load must be parked before the scene change</b> (a scene load destroys the page
    /// that asked, so <c>GameBootData</c> is the only carrier) and <b>the world gate must already be
    /// released</b> (a load that begins with the simulation suspended boots a scene nobody has
    /// resumed). A copy is a copy of the mistakes too.</para>
    ///
    /// <para><b>What is deliberately NOT here: the release itself.</b> The pause gate is held by
    /// whoever opened a screen, and that owner is the only thing that can release it correctly — a
    /// helper that released "the gate" would have to know which holder to drop, and dropping another
    /// screen's hold is how the PipBuck's close un-pauses a world S.A.T.S. still has frozen. Each
    /// caller releases its own hold <i>first</i>, then calls in here.</para>
    /// </summary>
    public static class SceneTransition
    {
        /// <summary>
        /// Reloads the gameplay scene with a save parked for boot to open.
        ///
        /// <para><b>The park happens before the load, and the order is the contract.</b>
        /// <c>GameBootData.SetPendingLoad</c> is a static that survives the scene change; a write after
        /// <c>LoadSceneAsync</c> would land in a scene whose boot has already read it. The same ordering
        /// is pinned for the main menu's Continue (<c>MainMenu_LoadRecordsTheChoiceBeforeChangingScene</c>).</para>
        ///
        /// <para><b><paramref name="landId"/> is carried even though boot re-reads the header.</b> Boot's
        /// <c>TryBuildPendingSaveLandAsync</c> resolves the land from the save itself; the field here is
        /// what <c>SaveManager.WarnOnCrossLandLoad</c> reads to name a mismatch in the log <i>before</i>
        /// the restore, so it is a diagnostic rather than the decision.</para>
        /// </summary>
        /// <param name="saveId">The slot to open at boot. Must not be empty.</param>
        /// <param name="landId">The land the save was made in, when known.</param>
        public static void ReloadGameSceneWithPendingLoad(string saveId, string landId)
        {
            if (string.IsNullOrEmpty(saveId))
            {
                // Named rather than thrown: this runs from a button, and an exception out of a UI
                // callback leaves the overlay up with a dead button. Nothing was parked, so the reload
                // would boot a fresh world — which is the opposite of what the player asked for.
                Debug.LogError("[SceneTransition] A reload was requested with no save id, so nothing " +
                               "was parked and the scene was not reloaded.");
                return;
            }

            GameBootData.SetPendingLoad(saveId, landId);

            // A load must not inherit a LAN request or a new-game draft: the first would turn this
            // into a host/client boot, the second would dress the loaded character in an abandoned
            // draft's name and body. Same rule as the main menu's StartLoad.
            PfeNetLaunchData.ClearPending();
            GameBootData.ClearPendingNewGame();

            SceneLoader.LoadSceneAsync(GameBootData.GameSceneName, useFade: true, fadeDuration: 0.35f)
                .Forget();
        }

        /// <summary>
        /// Returns to the title screen.
        ///
        /// <para><b>0.35 s, not the menu's own 0.22 s.</b> The 0.22 s is the main menu starting a game;
        /// this is a screen the player is leaving, and on the PipBuck path the device's close clunk
        /// (<c>pip3</c>) is playing underneath. The longer fade lets that finish instead of cutting it
        /// off mid-sample.</para>
        /// </summary>
        public static void ReturnToMainMenu()
        {
            SceneLoader.LoadSceneAsync(GameBootData.MainMenuSceneName, useFade: true, fadeDuration: 0.35f)
                .Forget();
        }
    }
}
