using System;
using System.Collections;
using Cysharp.Threading.Tasks;
using PFE.Core;
using PFE.UI.MainMenu;
using UnityEngine;

namespace PFE.UI.Loading
{
    /// <summary>
    /// Session-wide coordinator for the Oracle's <c>visualWait</c> loading screen across both scene
    /// loads (<see cref="SceneLoader"/>) and in-game land transitions (<c>MapBridge</c>).
    ///
    /// <para><b>Why a coordinator separate from <see cref="LoadingScreenOverlay"/>.</b> Scene transitions
    /// cross <c>SceneManager.LoadSceneAsync</c> boundaries where VContainer rebuilds
    /// <see cref="InterfacePauseGate"/> and <c>MapBridge</c> / <c>GameManager</c> boot asynchronously.
    /// Holding the pause-gate token and world-ready latches here guarantees that gameplay simulation is
    /// already suspended the instant the new scene's container builds, and resumes cleanly as soon as
    /// the player clicks past the New Game story card (or as soon as the world finishes loading).</para>
    /// </summary>
    public static class LoadingScreenController
    {
        private static readonly object PauseHolder = new object();

        private static InterfacePauseGate _pauseGate;
        private static bool _holdingPauseGate;

        private static bool _awaitingMapBridgeReady;
        private static bool _awaitingPendingSaveLoad;
        private static bool _landTransitionActive;

        /// <summary>True while the loading screen is holding <see cref="InterfacePauseGate"/>.</summary>
        public static bool IsHoldingPauseGate => _holdingPauseGate;

        /// <summary>True while an in-game land transition owns the loading overlay.</summary>
        public static bool IsLandTransitionActive => _landTransitionActive;

        /// <summary>True once all boot-time latches armed by <see cref="BeginSceneLoadWait"/> have completed.</summary>
        public static bool IsWorldBootReady => !_awaitingMapBridgeReady && !_awaitingPendingSaveLoad;

        /// <summary>
        /// Binds the active gameplay scene's <see cref="InterfacePauseGate"/>. Called from
        /// <c>UiAndHudInstaller</c>'s build callback so the gate is acquired before <c>SimLoop</c>
        /// executes its first tick whenever a loading screen (such as the New Game story card) is active.
        /// </summary>
        public static void BindPauseGate(InterfacePauseGate gate)
        {
            if (ReferenceEquals(_pauseGate, gate))
            {
                if (_holdingPauseGate && _pauseGate != null)
                {
                    _pauseGate.Acquire(PauseHolder);
                }
                return;
            }

            _pauseGate?.Release(PauseHolder);
            _pauseGate = gate;

            if (_holdingPauseGate && _pauseGate != null)
            {
                _pauseGate.Acquire(PauseHolder);
            }
        }

        /// <summary>
        /// Arms the boot-ready latches before <c>SampleScene</c> starts loading.
        /// </summary>
        public static void BeginSceneLoadWait(bool expectPendingSaveLoad)
        {
            _awaitingMapBridgeReady = true;
            _awaitingPendingSaveLoad = expectPendingSaveLoad;
        }

        /// <summary>
        /// Signals that <c>MapBridge.WaitForInitialization</c> has initialized the first room and spawned
        /// the player.
        /// </summary>
        public static void NotifyMapBridgeReady()
        {
            _awaitingMapBridgeReady = false;
        }

        /// <summary>
        /// Signals that <c>GameManager.Start</c> has finished applying (or failed/skipped) the pending save load.
        /// </summary>
        public static void NotifyPendingSaveLoadComplete()
        {
            _awaitingPendingSaveLoad = false;
        }

        /// <summary>
        /// Clears all boot-wait latches immediately.
        /// </summary>
        public static void ClearSceneLoadWait()
        {
            _awaitingMapBridgeReady = false;
            _awaitingPendingSaveLoad = false;
        }

        /// <summary>
        /// True when running in Unity batch mode or launched with automated scenario/autostart flags,
        /// where click-to-continue prompts and cosmetic fade delays must be bypassed.
        /// </summary>
        public static bool IsAutomatedOrBatch()
        {
            if (Application.isBatchMode) return true;
            return LoadingScreenRules.HasAutomatedBootArg(Environment.GetCommandLineArgs());
        }

        /// <summary>
        /// Runs the full loading-screen lifecycle around an asynchronous scene load.
        /// Called from <see cref="SceneLoader"/> when <c>useFade</c> is enabled.
        /// </summary>
        public static async UniTask RunSceneLoadAsync(
            Func<AsyncOperation> loadOperationFactory,
            string sceneLabel,
            bool isGameScene,
            float fadeDuration,
            Color fadeColor)
        {
            bool automated = IsAutomatedOrBatch();
            NewGameSettings pendingNewGame = GameBootData.PeekPendingNewGame();
            bool hasPendingNewGame = pendingNewGame != null;
            bool skipTraining = hasPendingNewGame && pendingNewGame.HasFlag(NewGameRuleFlags.SkipTraining);
            bool isMultiplayer = PfeNetLaunchData.HasPending;
            bool hasPendingSaveLoad = isGameScene && GameBootData.HasPendingLoad;

            LoadingScreenMode mode = LoadingScreenRules.ResolveSceneLoadMode(
                isGameScene: isGameScene,
                hasPendingNewGame: hasPendingNewGame,
                skipTraining: skipTraining,
                isMultiplayerLaunch: isMultiplayer,
                isAutomatedOrBatch: automated);

            LoadingScreenOverlay overlay = LoadingScreenOverlay.GetOrCreate();
            SetHoldPauseGate(true);

            try
            {
                if (!automated && fadeDuration > 0f)
                {
                    overlay.SetBlackCover(fadeColor, 0f);
                    await overlay.FadeBlackCoverToAsync(1f, fadeDuration, fadeColor);
                }
                else
                {
                    overlay.SetBlackCover(fadeColor, 1f);
                }

                if (mode == LoadingScreenMode.StoryCard)
                {
                    overlay.ShowStoryCard();
                }
                else
                {
                    overlay.ShowSkillIcon();
                }

                // Reveal the loading screen underneath the black cover so it is painted while the scene loads.
                overlay.SetBlackCover(fadeColor, 0f);
                await UniTask.Yield(PlayerLoopTiming.Update);

                if (isGameScene)
                {
                    BeginSceneLoadWait(expectPendingSaveLoad: hasPendingSaveLoad);
                }

                AsyncOperation operation = loadOperationFactory();
                if (operation == null)
                {
                    throw new InvalidOperationException($"[SceneLoader] Failed to start async load for {sceneLabel}.");
                }

                while (!operation.isDone)
                {
                    await UniTask.Yield(PlayerLoopTiming.Update);
                }

                if (isGameScene)
                {
                    await WaitForWorldBootReadyAsync(LoadingScreenRules.WorldReadyTimeoutSeconds);
                    await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate);
                }

                if (mode == LoadingScreenMode.StoryCard)
                {
                    // Port of World.newGame1 → waitLoadClick() → block until left-click (World.as:932, 1244).
                    overlay.EnableClickToContinue();
                    await overlay.WaitForStoryClickAsync();
                }
                else if (!automated)
                {
                    float remaining = LoadingScreenRules.MinSkillDisplaySeconds - overlay.ElapsedSinceShown;
                    if (remaining > 0f)
                    {
                        await WaitUnscaledSecondsAsync(remaining);
                    }
                }

                // Port of World.offLoadScreen() + vblack.alpha = 1 + cam.dblack = -10 (10 ticks @ 30 Hz).
                overlay.SetBlackCover(fadeColor, 1f);
                overlay.HideContent();
                SetHoldPauseGate(false);

                if (!automated)
                {
                    float revealDuration = LoadingScreenRules.PostLoadBlackFadeSeconds;
                    await overlay.FadeBlackCoverToAsync(0f, revealDuration, fadeColor);
                }

                overlay.HideAllImmediate();
            }
            finally
            {
                ClearSceneLoadWait();
                SetHoldPauseGate(false);
                if (overlay != null)
                {
                    overlay.HideAllImmediate();
                }
            }
        }

        /// <summary>
        /// Coroutine hook called at the beginning of <c>MapBridge.RunLandTransition</c>.
        /// Fades to black and presents a fresh random skill/perk icon + localized "Loading..." caption
        /// before the old land is torn down and the new land is built.
        /// </summary>
        public static IEnumerator BeginLandTransitionCoroutine()
        {
            if (SceneLoader.IsLoading)
            {
                yield break;
            }

            _landTransitionActive = true;
            SetHoldPauseGate(true);

            LoadingScreenOverlay overlay = LoadingScreenOverlay.GetOrCreate();
            bool automated = IsAutomatedOrBatch();

            if (!automated)
            {
                overlay.SetBlackCover(Color.black, 0f);
                float elapsed = 0f;
                float duration = LoadingScreenRules.LandTransitionFadeOutSeconds;
                while (elapsed < duration && overlay != null)
                {
                    elapsed += UnityEngine.Time.unscaledDeltaTime;
                    overlay.SetBlackCover(Color.black, Mathf.Clamp01(elapsed / duration));
                    yield return null;
                }
            }

            if (overlay != null)
            {
                overlay.ShowSkillIcon();
                overlay.SetBlackCover(Color.black, 0f);
            }

            // Yield one frame so the skill icon + "Loading..." frame actually renders before the
            // synchronous land build runs on the main thread.
            yield return null;
        }

        /// <summary>
        /// Coroutine hook called at the end of <c>MapBridge.RunLandTransition</c>, after the new room
        /// has been initialized, the player spawned, and physics activated.
        /// </summary>
        public static IEnumerator EndLandTransitionCoroutine()
        {
            if (!_landTransitionActive)
            {
                yield break;
            }

            LoadingScreenOverlay overlay = UnityEngine.Object.FindFirstObjectByType<LoadingScreenOverlay>();
            bool automated = IsAutomatedOrBatch();

            if (overlay != null && !automated)
            {
                float remaining = LoadingScreenRules.MinSkillDisplaySeconds - overlay.ElapsedSinceShown;
                float waited = 0f;
                while (waited < remaining && overlay != null)
                {
                    waited += UnityEngine.Time.unscaledDeltaTime;
                    yield return null;
                }
            }

            if (overlay != null)
            {
                overlay.SetBlackCover(Color.black, 1f);
                overlay.HideContent();
            }

            SetHoldPauseGate(false);

            if (overlay != null && !automated)
            {
                float elapsed = 0f;
                float duration = LoadingScreenRules.PostLoadBlackFadeSeconds;
                while (elapsed < duration && overlay != null)
                {
                    elapsed += UnityEngine.Time.unscaledDeltaTime;
                    overlay.SetBlackCover(Color.black, 1f - Mathf.Clamp01(elapsed / duration));
                    yield return null;
                }
            }

            if (overlay != null)
            {
                overlay.HideAllImmediate();
            }

            _landTransitionActive = false;
        }

        /// <summary>
        /// Safety cleanup called by <c>MapBridge.PerformLandTransition</c> after <c>RunLandTransition</c>
        /// finishes, guaranteeing that an early failure exit never strands the player behind the overlay
        /// or leaves <see cref="InterfacePauseGate"/> locked.
        /// </summary>
        public static void CancelLandTransitionImmediate()
        {
            if (!_landTransitionActive) return;

            _landTransitionActive = false;
            SetHoldPauseGate(false);

            LoadingScreenOverlay overlay = UnityEngine.Object.FindFirstObjectByType<LoadingScreenOverlay>();
            if (overlay != null)
            {
                overlay.HideAllImmediate();
            }
        }

        /// <summary>
        /// Resets static state between EditMode tests or domain reloads.
        /// </summary>
        public static void ResetForTests()
        {
            _pauseGate?.Release(PauseHolder);
            _pauseGate = null;
            _holdingPauseGate = false;
            _awaitingMapBridgeReady = false;
            _awaitingPendingSaveLoad = false;
            _landTransitionActive = false;
        }

        private static void SetHoldPauseGate(bool hold)
        {
            _holdingPauseGate = hold;
            if (_pauseGate == null) return;

            if (hold)
            {
                _pauseGate.Acquire(PauseHolder);
            }
            else
            {
                _pauseGate.Release(PauseHolder);
            }
        }

        private static async UniTask WaitForWorldBootReadyAsync(float timeoutSeconds)
        {
            float elapsed = 0f;
            while (!IsWorldBootReady && elapsed < timeoutSeconds)
            {
                elapsed += UnityEngine.Time.unscaledDeltaTime;
                await UniTask.Yield(PlayerLoopTiming.Update);
            }

            if (!IsWorldBootReady)
            {
                Debug.LogWarning(
                    $"[LoadingScreenController] Timed out after {timeoutSeconds:0.0}s waiting for world boot " +
                    $"(mapBridgeReady={!_awaitingMapBridgeReady}, pendingSaveComplete={!_awaitingPendingSaveLoad}). " +
                    "Dismissing loading wait to avoid hanging.");
                ClearSceneLoadWait();
            }
        }

        private static async UniTask WaitUnscaledSecondsAsync(float seconds)
        {
            float elapsed = 0f;
            while (elapsed < seconds)
            {
                elapsed += UnityEngine.Time.unscaledDeltaTime;
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }
    }
}
