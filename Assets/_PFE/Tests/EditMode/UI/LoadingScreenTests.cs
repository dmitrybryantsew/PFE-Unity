using NUnit.Framework;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Tests.Editor.Common;
using PFE.UI.Loading;
using PFE.UI.PipBuck;
using UnityEngine;
using UnityEngine.UI;

namespace PFE.Tests.EditMode.UI
{
    public class LoadingScreenTests
    {
        [TearDown]
        public void TearDown()
        {
            LoadingScreenController.ResetForTests();

            LoadingScreenOverlay overlay = Object.FindFirstObjectByType<LoadingScreenOverlay>();
            if (overlay != null)
            {
                Object.DestroyImmediate(overlay.gameObject);
            }
        }

        // ── Mode selection rules (MainMenu.as:815-817) ────────────────────────

        [Test]
        public void ResolveSceneLoadMode_ShowsStoryCard_OnlyForInteractiveSinglePlayerNewGameWithoutSkipTraining()
        {
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: true,
                    hasPendingNewGame: true,
                    skipTraining: false,
                    isMultiplayerLaunch: false,
                    isAutomatedOrBatch: false),
                Is.EqualTo(LoadingScreenMode.StoryCard));

            // Skip training checked → skill icon
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: true,
                    hasPendingNewGame: true,
                    skipTraining: true,
                    isMultiplayerLaunch: false,
                    isAutomatedOrBatch: false),
                Is.EqualTo(LoadingScreenMode.SkillIcon));

            // Continue / Load game (no pending new game) → skill icon
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: true,
                    hasPendingNewGame: false,
                    skipTraining: false,
                    isMultiplayerLaunch: false,
                    isAutomatedOrBatch: false),
                Is.EqualTo(LoadingScreenMode.SkillIcon));

            // Multiplayer LAN host/client → skill icon (must not block peer sync on a click prompt)
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: true,
                    hasPendingNewGame: true,
                    skipTraining: false,
                    isMultiplayerLaunch: true,
                    isAutomatedOrBatch: false),
                Is.EqualTo(LoadingScreenMode.SkillIcon));

            // Headless / automated launch → skill icon
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: true,
                    hasPendingNewGame: true,
                    skipTraining: false,
                    isMultiplayerLaunch: false,
                    isAutomatedOrBatch: true),
                Is.EqualTo(LoadingScreenMode.SkillIcon));

            // Returning to Main Menu → skill icon
            Assert.That(
                LoadingScreenRules.ResolveSceneLoadMode(
                    isGameScene: false,
                    hasPendingNewGame: true,
                    skipTraining: false,
                    isMultiplayerLaunch: false,
                    isAutomatedOrBatch: false),
                Is.EqualTo(LoadingScreenMode.SkillIcon));
        }

        [Test]
        public void PickRandomIconIndex_AvoidsImmediateRepeat_AndCoversEntireRange()
        {
            Assert.That(LoadingScreenRules.PickRandomIconIndex(0, -1, _ => 0), Is.EqualTo(-1));
            Assert.That(LoadingScreenRules.PickRandomIconIndex(1, 0, _ => 0), Is.EqualTo(0));

            const int count = LoadingScreenRules.SkillIconCount;
            for (int prev = 0; prev < count; prev++)
            {
                for (int draw = 0; draw < count - 1; draw++)
                {
                    int picked = LoadingScreenRules.PickRandomIconIndex(count, prev, _ => draw);
                    Assert.That(picked, Is.InRange(0, count - 1));
                    Assert.That(picked, Is.Not.EqualTo(prev),
                        $"Draw {draw} repeated previous index {prev}.");
                }
            }
        }

        [Test]
        public void IsClickPromptFilled_AlternatesEveryHalfSecond_Matching30FrameLoop()
        {
            Assert.That(LoadingScreenRules.IsClickPromptFilled(0.00f), Is.True);
            Assert.That(LoadingScreenRules.IsClickPromptFilled(0.49f), Is.True);
            Assert.That(LoadingScreenRules.IsClickPromptFilled(0.50f), Is.False);
            Assert.That(LoadingScreenRules.IsClickPromptFilled(0.99f), Is.False);
            Assert.That(LoadingScreenRules.IsClickPromptFilled(1.00f), Is.True);
            Assert.That(LoadingScreenRules.IsClickPromptFilled(1.55f), Is.False);
        }

        [Test]
        public void HasAutomatedBootArg_DetectsHarnessFlagsCaseInsensitively()
        {
            Assert.That(LoadingScreenRules.HasAutomatedBootArg(new[] { "PFE_Unity.exe" }), Is.False);
            Assert.That(LoadingScreenRules.HasAutomatedBootArg(new[] { "-pfe-autostart" }), Is.True);
            Assert.That(LoadingScreenRules.HasAutomatedBootArg(new[] { "-PFE-PERF-SCENARIO" }), Is.True);
            Assert.That(LoadingScreenRules.HasAutomatedBootArg(new[] { "-pfe-scenario" }), Is.True);
        }

        [Test]
        public void Localization_ResolvesLoadingAndStoryEntries_FromShippedXmlPacks()
        {
            TextAsset enXml = Resources.Load<TextAsset>("Localisation/text_en");
            Assert.That(enXml, Is.Not.Null, "text_en.xml missing from Resources/Localisation.");
            PipTextTable enTable = PipTextTable.Parse(enXml.text);

            Assert.That(LoadingScreenRules.ResolveLoadingCaption(enTable), Is.EqualTo("Loading..."));
            string enStory = LoadingScreenRules.ResolveFormattedStoryText(enTable);
            Assert.That(enStory, Does.StartWith("<i>Once upon a time"));
            Assert.That(enStory, Does.EndWith("</i>"));
            Assert.That(enStory, Does.Not.Contain("\r"));

            TextAsset ruXml = Resources.Load<TextAsset>("Localisation/text_ru");
            Assert.That(ruXml, Is.Not.Null, "text_ru.xml missing from Resources/Localisation.");
            PipTextTable ruTable = PipTextTable.Parse(ruXml.text);

            Assert.That(LoadingScreenRules.ResolveLoadingCaption(ruTable), Does.StartWith("Загрузка"));
            string ruStory = LoadingScreenRules.ResolveFormattedStoryText(ruTable);
            Assert.That(ruStory, Does.StartWith("<i>Давным-давно"));
            Assert.That(ruStory, Does.EndWith("</i>"));
        }

        // ── Imported sprites & overlay smoke checks ───────────────────────────

        [Test]
        public void ImportedAssets_All95SkillIcons_AndCleanStorySprites_LoadFromResources()
        {
            PipBuckCompositionDefinition composition = Resources.Load<PipBuckCompositionDefinition>("UI/PipBuckComposition");
            Assert.That(composition, Is.Not.Null, "PipBuckComposition asset missing.");
            Assert.That(composition.skillIcons?.Length ?? 0, Is.EqualTo(16));
            Assert.That(composition.perkIcons?.Length ?? 0, Is.EqualTo(79));

            // The arrays are positional contracts; a re-import that nulled an entry would silently
            // draw a blank icon on one skill/perk. Pin the first and last perk frame too.
            Assert.That(composition.skillIcons[0], Is.Not.Null, "skillIcons[0] (tele) is null.");
            Assert.That(composition.perkIcons[0], Is.Not.Null, "perkIcons[0] (action) is null.");
            Assert.That(composition.perkIcons[78], Is.Not.Null, "perkIcons[78] (spirit) is null.");

            Sprite storyBg = Resources.Load<Sprite>("UI/LoadingScreen/StoryBackground");
            Assert.That(storyBg, Is.Not.Null, "StoryBackground.png must import as a Single Sprite.");
            Assert.That(storyBg.rect.width, Is.EqualTo(1350f));
            Assert.That(storyBg.rect.height, Is.EqualTo(900f));

            Sprite filled = Resources.Load<Sprite>("UI/LoadingScreen/StoryClickPrompt_Filled");
            Assert.That(filled, Is.Not.Null, "StoryClickPrompt_Filled.png must import as a Single Sprite.");
            Assert.That(filled.rect.width, Is.EqualTo(19f));
            Assert.That(filled.rect.height, Is.EqualTo(14f));

            Sprite outline = Resources.Load<Sprite>("UI/LoadingScreen/StoryClickPrompt_Outline");
            Assert.That(outline, Is.Not.Null, "StoryClickPrompt_Outline.png must import as a Single Sprite.");
            Assert.That(outline.rect.width, Is.EqualTo(19f));
            Assert.That(outline.rect.height, Is.EqualTo(14f));
        }

        [Test]
        public void GetOrCreate_BuildsRootWithRequiredCanvasComponents()
        {
            LoadingScreenOverlay overlay = LoadingScreenOverlay.GetOrCreate();

            Assert.That(overlay, Is.Not.Null);
            Assert.That(overlay.gameObject.name, Is.EqualTo("__PfeLoadingScreen"));

            Canvas canvas = overlay.GetComponent<Canvas>();
            Assert.That(canvas, Is.Not.Null, "__PfeLoadingScreen must have a valid Canvas.");
            Assert.That(canvas.renderMode, Is.EqualTo(RenderMode.ScreenSpaceOverlay));
            Assert.That(overlay.GetComponent<CanvasScaler>(), Is.Not.Null, "__PfeLoadingScreen must have a CanvasScaler.");
            Assert.That(overlay.GetComponent<GraphicRaycaster>(), Is.Not.Null, "__PfeLoadingScreen must have a GraphicRaycaster.");
            Assert.That(overlay.GetComponent<CanvasGroup>(), Is.Not.Null, "__PfeLoadingScreen must have a CanvasGroup.");
        }

        [Test]
        public void Overlay_SwitchesBetweenSkillAndStoryModes_AndHandlesClickState()
        {
            var go = new GameObject("TestLoadingScreenOverlay");
            LoadingScreenOverlay overlay = go.AddComponent<LoadingScreenOverlay>();

            Assert.That(overlay.AvailableSkillIconCount, Is.EqualTo(LoadingScreenRules.SkillIconCount));

            overlay.ShowSkillIcon();
            Assert.That(overlay.ActiveMode, Is.EqualTo(LoadingScreenMode.SkillIcon));
            Assert.That(overlay.IsContentVisible, Is.True);
            Assert.That(overlay.ClickState, Is.EqualTo(LoadingClickState.None));

            overlay.ShowStoryCard();
            Assert.That(overlay.ActiveMode, Is.EqualTo(LoadingScreenMode.StoryCard));
            Assert.That(overlay.ClickState, Is.EqualTo(LoadingClickState.None));

            overlay.EnableClickToContinue();
            Assert.That(overlay.ClickState, Is.EqualTo(LoadingClickState.WaitingForClick));

            overlay.ConsumeStoryClick();
            Assert.That(overlay.ClickState, Is.EqualTo(LoadingClickState.Clicked));

            overlay.HideAllImmediate();
            Assert.That(overlay.IsContentVisible, Is.False);
            Assert.That(overlay.ClickState, Is.EqualTo(LoadingClickState.None));
        }

        [Test]
        public void Controller_BootLatches_RequireBothMapBridgeAndPendingSaveWhenExpected()
        {
            LoadingScreenController.BeginSceneLoadWait(expectPendingSaveLoad: true);
            Assert.That(LoadingScreenController.IsWorldBootReady, Is.False);

            LoadingScreenController.NotifyMapBridgeReady();
            Assert.That(LoadingScreenController.IsWorldBootReady, Is.False,
                "Pending save load must still keep the loading screen up until SaveManager.LoadGame finishes.");

            LoadingScreenController.NotifyPendingSaveLoadComplete();
            Assert.That(LoadingScreenController.IsWorldBootReady, Is.True);
        }

        // ── Wiring lint guards ────────────────────────────────────────────────

        [Test]
        public void WiringLint_SceneLoader_UiInstaller_GameManager_MapBridge_AreHookedToLoadingScreenController()
        {
            string sceneLoader = SourceLint.ReadStripped("Core/SceneLoader.cs");
            Assert.That(sceneLoader, Does.Contain("LoadingScreenController.RunSceneLoadAsync("));

            string uiInstaller = SourceLint.ReadStripped("Core/Installers/UiAndHudInstaller.cs");
            Assert.That(uiInstaller, Does.Contain("LoadingScreenController.BindPauseGate("));

            string gameManager = SourceLint.ReadStripped("Core/GameManager.cs");
            Assert.That(gameManager, Does.Contain("LoadingScreenController.NotifyPendingSaveLoadComplete()"));

            string mapBridge = SourceLint.ReadStripped("Systems/Map/MapBridge.cs");
            Assert.That(mapBridge, Does.Contain("LoadingScreenController.NotifyMapBridgeReady()"));
            Assert.That(mapBridge, Does.Contain("LoadingScreenController.BeginLandTransitionCoroutine()"));
            Assert.That(mapBridge, Does.Contain("LoadingScreenController.EndLandTransitionCoroutine()"));
            Assert.That(mapBridge, Does.Contain("LoadingScreenController.CancelLandTransitionImmediate()"));
        }
    }
}
