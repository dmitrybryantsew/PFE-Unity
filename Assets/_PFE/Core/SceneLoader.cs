using System;
using Cysharp.Threading.Tasks;
using PFE.UI.Loading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PFE.Core
{
    /// <summary>
    /// Helper for async scene loading.
    /// When <c>useFade</c> is enabled, drives the Oracle's <c>visualWait</c> loading screen
    /// (random skill/perk icon + localized "Loading...", or the New Game story card with click prompt)
    /// and <c>visBlack</c> fade transitions via <see cref="LoadingScreenController"/>.
    /// </summary>
    public static class SceneLoader
    {
        private static bool _isLoading;

        public static bool IsLoading => _isLoading;

        public static UniTask LoadSceneAsync(
            string sceneName,
            LoadSceneMode loadMode = LoadSceneMode.Single,
            bool useFade = false,
            float fadeDuration = 0.2f,
            Color? fadeColor = null)
        {
            if (string.IsNullOrWhiteSpace(sceneName))
            {
                throw new ArgumentException("Scene name cannot be null or empty.", nameof(sceneName));
            }

            bool isGameScene = string.Equals(sceneName, GameBootData.GameSceneName, StringComparison.OrdinalIgnoreCase);

            return LoadSceneInternalAsync(
                () => SceneManager.LoadSceneAsync(sceneName, loadMode),
                sceneName,
                isGameScene,
                useFade,
                fadeDuration,
                fadeColor ?? Color.black);
        }

        public static UniTask LoadSceneAsync(
            int buildIndex,
            LoadSceneMode loadMode = LoadSceneMode.Single,
            bool useFade = false,
            float fadeDuration = 0.2f,
            Color? fadeColor = null)
        {
            return LoadSceneInternalAsync(
                () => SceneManager.LoadSceneAsync(buildIndex, loadMode),
                $"build index {buildIndex}",
                isGameScene: false,
                useFade,
                fadeDuration,
                fadeColor ?? Color.black);
        }

        private static async UniTask LoadSceneInternalAsync(
            Func<AsyncOperation> loadOperationFactory,
            string sceneLabel,
            bool isGameScene,
            bool useFade,
            float fadeDuration,
            Color fadeColor)
        {
            if (_isLoading)
            {
                Debug.LogWarning($"[SceneLoader] Ignoring load request for {sceneLabel} because another load is already running.");
                return;
            }

            _isLoading = true;

            try
            {
                if (useFade)
                {
                    await LoadingScreenController.RunSceneLoadAsync(
                        loadOperationFactory,
                        sceneLabel,
                        isGameScene,
                        fadeDuration,
                        fadeColor);
                    return;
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
            }
            finally
            {
                _isLoading = false;
            }
        }
    }
}
