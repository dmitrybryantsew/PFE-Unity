using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using PFE.Data.Definitions;
using PFE.UI.Common;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace PFE.UI.Loading
{
    /// <summary>
    /// Full-screen persistent overlay implementing the Oracle's <c>visualWait</c> (<c>DefineSprite 550</c>)
    /// and <c>visBlack</c> (<c>DefineSprite 567</c>) loading screens.
    ///
    /// <para>Supports both live branches verified from <c>DLC/pfeUI.swf</c> (v1.0.4):</para>
    /// <list type="bullet">
    /// <item><see cref="LoadingScreenMode.SkillIcon"/> — black backdrop, a random frame from the 95-frame
    /// <c>vskill</c> pool (16 skill + 79 perk icons from <c>PipBuckComposition</c>) with phosphor green
    /// glow, and the localized <c>gui/loading</c> caption below it.</item>
    /// <item><see cref="LoadingScreenMode.StoryCard"/> — the 1350×900 Canterlot illustration anchored to
    /// the 1280×800 stage origin, the italic localized <c>gui/story</c> prologue, and the 30-frame
    /// blinking left-mouse-button prompt (<c>story.lmb</c>) shown once the world is ready.</item>
    /// </list>
    /// </summary>
    public sealed class LoadingScreenOverlay : MonoBehaviour, IPointerDownHandler
    {
        private const string RootObjectName = "__PfeLoadingScreen";
        private const string CompositionResourcePath = "UI/PipBuckComposition";
        private const string StoryBgResourcePath = "UI/LoadingScreen/StoryBackground";
        private const string ClickFilledResourcePath = "UI/LoadingScreen/StoryClickPrompt_Filled";
        private const string ClickOutlineResourcePath = "UI/LoadingScreen/StoryClickPrompt_Outline";

        private static readonly Color TextGreen = PfeUiColors.FromHex(LoadingScreenRules.TextColorHex);
        private static readonly Color GlowGreen = PfeUiColors.FromHex(LoadingScreenRules.GlowColorHex);

        private Canvas _canvas;
        private CanvasGroup _rootGroup;
        private GameObject _contentRoot;
        private Image _backdropImage;
        private Image _blackCoverImage;

        // Skill-icon mode
        private GameObject _skillRoot;
        private Image _skillIconImage;
        private readonly List<Image> _skillGlowImages = new List<Image>(6);
        private Text _loadingLabel;

        // Story-card mode
        private GameObject _storyRoot;
        private Image _storyBackgroundImage;
        private Text _storyBodyText;
        private Image _clickPromptImage;

        // Cached art assets
        private bool _assetsLoaded;
        private PipBuckCompositionDefinition _composition;
        private readonly List<Sprite> _skillIconPool = new List<Sprite>(LoadingScreenRules.SkillIconCount);
        private Sprite _storyBgSprite;
        private Sprite _clickFilledSprite;
        private Sprite _clickOutlineSprite;
        private readonly List<Sprite> _runtimeFallbackSprites = new List<Sprite>(3);

        // Runtime state
        private int _lastIconIndex = -1;
        private LoadingScreenMode _activeMode = LoadingScreenMode.SkillIcon;
        private LoadingClickState _clickState = LoadingClickState.None;
        private float _clickPromptElapsed;
        private int _clickArmedFrame = -1;
        private float _shownAtUnscaledTime;

        public LoadingScreenMode ActiveMode => _activeMode;
        public LoadingClickState ClickState => _clickState;
        public bool IsContentVisible => _contentRoot != null && _contentRoot.activeSelf;
        public float ElapsedSinceShown => UnityEngine.Time.unscaledTime - _shownAtUnscaledTime;
        public int AvailableSkillIconCount
        {
            get
            {
                EnsureAssetsLoaded();
                return _skillIconPool.Count;
            }
        }

        public static LoadingScreenOverlay GetOrCreate()
        {
            LoadingScreenOverlay existing = UnityEngine.Object.FindFirstObjectByType<LoadingScreenOverlay>();
            if (existing != null && existing.gameObject != null)
            {
                existing.EnsureBuilt();
                return existing;
            }

            var root = new GameObject(RootObjectName);
            UnityEngine.Object.DontDestroyOnLoad(root);

            LoadingScreenOverlay overlay = root.AddComponent<LoadingScreenOverlay>();
            overlay.EnsureBuilt();
            return overlay;
        }

        private static T GetOrAddComponent<T>(GameObject target) where T : Component
        {
            T component = target.GetComponent<T>();
            if (component == null)
            {
                component = target.AddComponent<T>();
            }
            return component;
        }

        private void Awake()
        {
            EnsureBuilt();
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _runtimeFallbackSprites.Count; i++)
            {
                if (_runtimeFallbackSprites[i] != null)
                {
                    Destroy(_runtimeFallbackSprites[i]);
                }
            }
            _runtimeFallbackSprites.Clear();
        }

        private void Update()
        {
            if (_clickState != LoadingClickState.WaitingForClick)
            {
                return;
            }

            _clickPromptElapsed += UnityEngine.Time.unscaledDeltaTime;
            UpdateClickPromptVisual();

            // Guard against a held button or same-frame click left over from the main-menu button.
            if (UnityEngine.Time.frameCount <= _clickArmedFrame)
            {
                return;
            }

            Mouse mouse = Mouse.current;
            if (mouse != null && mouse.leftButton.wasPressedThisFrame)
            {
                ConsumeStoryClick();
            }
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_clickState != LoadingClickState.WaitingForClick) return;
            if (UnityEngine.Time.frameCount <= _clickArmedFrame) return;
            if (eventData != null && eventData.button != PointerEventData.InputButton.Left) return;

            ConsumeStoryClick();
        }

        /// <summary>
        /// Displays the centered random skill/perk icon + localized "Loading..." caption
        /// (port of <c>World.setLoadScreen(-1)</c>).
        /// </summary>
        public void ShowSkillIcon()
        {
            EnsureBuilt();
            EnsureAssetsLoaded();

            _activeMode = LoadingScreenMode.SkillIcon;
            _clickState = LoadingClickState.None;
            _clickPromptElapsed = 0f;
            _shownAtUnscaledTime = UnityEngine.Time.unscaledTime;

            gameObject.SetActive(true);
            _rootGroup.alpha = 1f;
            _rootGroup.blocksRaycasts = true;
            _backdropImage.color = Color.black;
            _contentRoot.SetActive(true);

            _skillRoot.SetActive(true);
            _storyRoot.SetActive(false);
            _clickPromptImage.gameObject.SetActive(false);

            ApplyRandomSkillIcon();
            ApplyLocalizedLoadingCaption();
        }

        /// <summary>
        /// Displays the New Game story card (Canterlot illustration + italic localized prologue)
        /// with the click prompt initially hidden until <see cref="EnableClickToContinue"/> is called
        /// (port of <c>World.setLoadScreen(0)</c>).
        /// </summary>
        public void ShowStoryCard()
        {
            EnsureBuilt();
            EnsureAssetsLoaded();

            _activeMode = LoadingScreenMode.StoryCard;
            _clickState = LoadingClickState.None;
            _clickPromptElapsed = 0f;
            _shownAtUnscaledTime = UnityEngine.Time.unscaledTime;

            gameObject.SetActive(true);
            _rootGroup.alpha = 1f;
            _rootGroup.blocksRaycasts = true;
            _backdropImage.color = Color.black;
            _contentRoot.SetActive(true);

            _skillRoot.SetActive(false);
            _storyRoot.SetActive(true);

            if (_storyBgSprite != null)
            {
                _storyBackgroundImage.sprite = _storyBgSprite;
                _storyBackgroundImage.color = Color.white;
                _storyBackgroundImage.enabled = true;
            }
            else
            {
                _storyBackgroundImage.enabled = false;
            }

            _storyBodyText.text = LoadingScreenRules.ResolveFormattedStoryText(PfeTextTableProvider.Shared);
            _storyBodyText.font = PfeLocalisationFonts.CreateInterfaceFont(LoadingScreenRules.StoryTextFontSize);

            _clickPromptImage.gameObject.SetActive(false);
        }

        /// <summary>
        /// Reveals and starts blinking the <c>story.lmb</c> click prompt and arms click-to-continue
        /// (port of <c>World.waitLoadClick()</c>).
        /// </summary>
        public void EnableClickToContinue()
        {
            if (_activeMode != LoadingScreenMode.StoryCard) return;

            EnsureBuilt();
            EnsureAssetsLoaded();

            _clickState = LoadingClickState.WaitingForClick;
            _clickPromptElapsed = 0f;
            _clickArmedFrame = UnityEngine.Time.frameCount;

            _clickPromptImage.gameObject.SetActive(true);
            UpdateClickPromptVisual();
        }

        /// <summary>
        /// Programmatically triggers click completion (used by tests or forced dismissal).
        /// </summary>
        public void ConsumeStoryClick()
        {
            if (_clickState == LoadingClickState.WaitingForClick)
            {
                _clickState = LoadingClickState.Clicked;
            }
        }

        /// <summary>
        /// Waits until the player clicks once on the story card (or the overlay is destroyed/reset).
        /// </summary>
        public async UniTask WaitForStoryClickAsync()
        {
            while (this != null && _clickState == LoadingClickState.WaitingForClick)
            {
                await UniTask.Yield(PlayerLoopTiming.Update);
            }
        }

        /// <summary>
        /// Sets the fullscreen black cover (<c>visBlack</c>) colour and alpha directly.
        /// </summary>
        public void SetBlackCover(Color color, float alpha)
        {
            EnsureBuilt();
            gameObject.SetActive(true);
            _rootGroup.alpha = 1f;
            _rootGroup.blocksRaycasts = alpha > 0.001f || IsContentVisible;

            color.a = Mathf.Clamp01(alpha);
            _blackCoverImage.color = color;
            _blackCoverImage.enabled = color.a > 0.0001f;
        }

        /// <summary>
        /// Hides the loading screen content underneath the black cover (port of <c>World.offLoadScreen()</c>)
        /// so the subsequent black fade-out reveals the live scene cleanly.
        /// </summary>
        public void HideContent()
        {
            EnsureBuilt();
            _clickState = LoadingClickState.None;
            _clickPromptImage.gameObject.SetActive(false);
            _skillRoot.SetActive(false);
            _storyRoot.SetActive(false);
            _contentRoot.SetActive(false);
        }

        /// <summary>
        /// Smoothly animates the fullscreen black cover alpha using unscaled time.
        /// </summary>
        public async UniTask FadeBlackCoverToAsync(float targetAlpha, float duration, Color? coverColor = null)
        {
            EnsureBuilt();
            gameObject.SetActive(true);
            _rootGroup.alpha = 1f;

            Color color = coverColor ?? new Color(_blackCoverImage.color.r, _blackCoverImage.color.g, _blackCoverImage.color.b, _blackCoverImage.color.a);
            float startAlpha = _blackCoverImage.enabled ? _blackCoverImage.color.a : 0f;
            targetAlpha = Mathf.Clamp01(targetAlpha);

            if (duration <= 0.0001f)
            {
                SetBlackCover(color, targetAlpha);
                return;
            }

            _blackCoverImage.enabled = true;
            _rootGroup.blocksRaycasts = true;

            float elapsed = 0f;
            while (elapsed < duration && this != null)
            {
                elapsed += UnityEngine.Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                color.a = Mathf.Lerp(startAlpha, targetAlpha, t);
                _blackCoverImage.color = color;
                await UniTask.Yield(PlayerLoopTiming.Update);
            }

            if (this != null)
            {
                SetBlackCover(color, targetAlpha);
            }
        }

        /// <summary>
        /// Hides the entire overlay immediately and releases raycast blocking.
        /// </summary>
        public void HideAllImmediate()
        {
            if (_contentRoot != null)
            {
                HideContent();
            }

            if (_blackCoverImage != null)
            {
                Color c = _blackCoverImage.color;
                c.a = 0f;
                _blackCoverImage.color = c;
                _blackCoverImage.enabled = false;
            }

            if (_rootGroup != null)
            {
                _rootGroup.blocksRaycasts = false;
                _rootGroup.alpha = 0f;
            }

            if (this != null && gameObject != null)
            {
                gameObject.SetActive(false);
            }
        }

        private void ApplyRandomSkillIcon()
        {
            if (_skillIconPool.Count == 0)
            {
                _skillIconImage.enabled = false;
                for (int i = 0; i < _skillGlowImages.Count; i++)
                {
                    _skillGlowImages[i].enabled = false;
                }
                return;
            }

            int index = LoadingScreenRules.PickRandomIconIndex(
                _skillIconPool.Count,
                _lastIconIndex,
                maxExclusive => UnityEngine.Random.Range(0, maxExclusive));

            _lastIconIndex = index;
            Sprite chosen = _skillIconPool[index];

            _skillIconImage.sprite = chosen;
            _skillIconImage.color = Color.white;
            _skillIconImage.enabled = chosen != null;

            for (int i = 0; i < _skillGlowImages.Count; i++)
            {
                Image glow = _skillGlowImages[i];
                glow.sprite = chosen;
                glow.enabled = chosen != null;
            }
        }

        private void ApplyLocalizedLoadingCaption()
        {
            _loadingLabel.text = LoadingScreenRules.ResolveLoadingCaption(PfeTextTableProvider.Shared);

            Font authentic = _composition != null ? _composition.terminalFont : null;
            if (authentic != null && !PfeLocalisationFonts.CurrentNeedsCjk)
            {
                _loadingLabel.font = authentic;
            }
            else
            {
                _loadingLabel.font = PfeLocalisationFonts.CreateInterfaceFont(LoadingScreenRules.ProgressFontSize);
            }

            PfeLocalisationFonts.RepairFont(_loadingLabel, authentic);
        }

        private void UpdateClickPromptVisual()
        {
            if (_clickPromptImage == null) return;

            bool filled = LoadingScreenRules.IsClickPromptFilled(_clickPromptElapsed);
            Sprite sprite = filled ? _clickFilledSprite : _clickOutlineSprite;
            if (sprite == null) sprite = _clickFilledSprite ?? _clickOutlineSprite;

            if (sprite != null)
            {
                _clickPromptImage.sprite = sprite;
                _clickPromptImage.color = Color.white;
                _clickPromptImage.enabled = true;
            }
            else
            {
                // Graceful fallback if sprites are missing in a stripped test environment.
                _clickPromptImage.sprite = null;
                _clickPromptImage.color = filled ? Color.red : TextGreen;
                _clickPromptImage.enabled = true;
            }
        }

        private void EnsureAssetsLoaded()
        {
            if (_assetsLoaded) return;
            _assetsLoaded = true;

            _composition = Resources.Load<PipBuckCompositionDefinition>(CompositionResourcePath);
            _skillIconPool.Clear();

            if (_composition != null)
            {
                AppendValidSprites(_composition.skillIcons, _skillIconPool);
                AppendValidSprites(_composition.perkIcons, _skillIconPool);
            }

            _storyBgSprite = LoadSpriteWithFallback(StoryBgResourcePath);
            _clickFilledSprite = LoadSpriteWithFallback(ClickFilledResourcePath);
            _clickOutlineSprite = LoadSpriteWithFallback(ClickOutlineResourcePath);
        }

        private Sprite LoadSpriteWithFallback(string resourcePath)
        {
            Sprite sprite = Resources.Load<Sprite>(resourcePath);
            if (sprite != null) return sprite;

            Texture2D tex = Resources.Load<Texture2D>(resourcePath);
            if (tex == null) return null;

            Sprite created = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f);
            created.name = tex.name + "_RuntimeSprite";
            _runtimeFallbackSprites.Add(created);
            return created;
        }

        private static void AppendValidSprites(Sprite[] source, List<Sprite> destination)
        {
            if (source == null) return;
            for (int i = 0; i < source.Length; i++)
            {
                if (source[i] != null)
                {
                    destination.Add(source[i]);
                }
            }
        }

        private void EnsureBuilt()
        {
            if (_canvas != null) return;

            _canvas = GetOrAddComponent<Canvas>(gameObject);
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = short.MaxValue;

            CanvasScaler scaler = GetOrAddComponent<CanvasScaler>(gameObject);
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(LoadingScreenRules.StageWidth, LoadingScreenRules.StageHeight);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;

            GetOrAddComponent<GraphicRaycaster>(gameObject);

            _rootGroup = GetOrAddComponent<CanvasGroup>(gameObject);
            _rootGroup.blocksRaycasts = false;
            _rootGroup.interactable = true;
            _rootGroup.alpha = 0f;

            // ── Content root (Backdrop + SkillMode + StoryMode) ───────────────
            RectTransform contentRect = CreateFullStretchRect("Content", transform);
            _contentRoot = contentRect.gameObject;

            _backdropImage = contentRect.gameObject.AddComponent<Image>();
            _backdropImage.color = Color.black;
            _backdropImage.raycastTarget = true; // Catches clicks on story card and blocks click-through

            BuildSkillModeUi(contentRect);
            BuildStoryModeUi(contentRect);

            // ── Fullscreen black fade cover (AS3 visBlack, sprite 567) ────────
            RectTransform coverRect = CreateFullStretchRect("BlackFadeCover", transform);
            _blackCoverImage = coverRect.gameObject.AddComponent<Image>();
            _blackCoverImage.color = new Color(0f, 0f, 0f, 0f);
            _blackCoverImage.raycastTarget = false;
            _blackCoverImage.enabled = false;

            _contentRoot.SetActive(false);
            _skillRoot.SetActive(false);
            _storyRoot.SetActive(false);
        }

        private void BuildSkillModeUi(RectTransform parent)
        {
            RectTransform skillRootRect = CreateCenteredRect(
                "SkillMode",
                parent,
                new Vector2(LoadingScreenRules.StageWidth, LoadingScreenRules.StageHeight),
                Vector2.zero);
            _skillRoot = skillRootRect.gameObject;

            Vector2 iconPos = new Vector2(
                LoadingScreenRules.SkillCanvasCenterX,
                LoadingScreenRules.SkillCanvasCenterY);
            Vector2 iconSize = new Vector2(
                LoadingScreenRules.SkillSpriteWidth,
                LoadingScreenRules.SkillSpriteHeight);

            // Replicate Flash GlowFilter(blurX=10, blurY=5, strength=1.53, #33CC66) with soft tinted halo copies.
            _skillGlowImages.Clear();
            (Vector2 Offset, float Alpha)[] glowTaps =
            {
                (new Vector2(-3.5f,  1.5f), 0.22f),
                (new Vector2( 3.5f,  1.5f), 0.22f),
                (new Vector2(-3.5f, -1.5f), 0.22f),
                (new Vector2( 3.5f, -1.5f), 0.22f),
                (new Vector2(-6.5f,  0.0f), 0.11f),
                (new Vector2( 6.5f,  0.0f), 0.11f),
            };

            for (int i = 0; i < glowTaps.Length; i++)
            {
                RectTransform tapRect = CreateCenteredRect(
                    $"SkillGlow_{i}",
                    skillRootRect,
                    iconSize,
                    iconPos + glowTaps[i].Offset);
                Image tapImage = tapRect.gameObject.AddComponent<Image>();
                tapImage.preserveAspect = true;
                tapImage.raycastTarget = false;
                tapImage.color = new Color(GlowGreen.r, GlowGreen.g, GlowGreen.b, glowTaps[i].Alpha);
                tapImage.enabled = false;
                _skillGlowImages.Add(tapImage);
            }

            RectTransform iconRect = CreateCenteredRect("SkillIcon", skillRootRect, iconSize, iconPos);
            _skillIconImage = iconRect.gameObject.AddComponent<Image>();
            _skillIconImage.preserveAspect = true;
            _skillIconImage.raycastTarget = false;
            _skillIconImage.color = Color.white;

            RectTransform labelRect = CreateCenteredRect(
                "LoadingLabel",
                skillRootRect,
                new Vector2(LoadingScreenRules.ProgressTextWidth, LoadingScreenRules.ProgressTextHeight),
                new Vector2(0f, LoadingScreenRules.ProgressTextCenterY));
            _loadingLabel = labelRect.gameObject.AddComponent<Text>();
            _loadingLabel.text = LoadingScreenRules.DefaultLoadingCaption;
            _loadingLabel.fontSize = LoadingScreenRules.ProgressFontSize;
            _loadingLabel.color = TextGreen;
            _loadingLabel.alignment = TextAnchor.MiddleCenter;
            _loadingLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
            _loadingLabel.verticalOverflow = VerticalWrapMode.Overflow;
            _loadingLabel.supportRichText = false;
            _loadingLabel.raycastTarget = false;
            _loadingLabel.font = PfeLocalisationFonts.CreateInterfaceFont(LoadingScreenRules.ProgressFontSize);

            // Replicate Flash GlowFilter(10, 5, #33CC66) + BlurFilter(0, 2) on the "Loading..." text.
            AddPhosphorTextGlow(_loadingLabel.gameObject);
        }

        private void BuildStoryModeUi(RectTransform parent)
        {
            // Centered 1280×800 stage frame clipped to the Flash stage bounds so the 1350×900 painted
            // backdrop crops 70px right / 100px bottom (pure black vignette) just as Flash does.
            RectTransform stageRect = CreateCenteredRect(
                "StoryMode",
                parent,
                new Vector2(LoadingScreenRules.StageWidth, LoadingScreenRules.StageHeight),
                Vector2.zero);
            stageRect.gameObject.AddComponent<RectMask2D>();
            _storyRoot = stageRect.gameObject;

            RectTransform bgRect = CreateTopLeftRect(
                "StoryBackground",
                stageRect,
                Vector2.zero,
                new Vector2(LoadingScreenRules.StoryBackgroundWidth, LoadingScreenRules.StoryBackgroundHeight));
            _storyBackgroundImage = bgRect.gameObject.AddComponent<Image>();
            _storyBackgroundImage.raycastTarget = false;
            _storyBackgroundImage.color = Color.white;

            RectTransform textRect = CreateTopLeftRect(
                "StoryText",
                stageRect,
                new Vector2(LoadingScreenRules.StoryTextLeft, -LoadingScreenRules.StoryTextTop),
                new Vector2(LoadingScreenRules.StoryTextWidth, LoadingScreenRules.StoryTextHeight));
            _storyBodyText = textRect.gameObject.AddComponent<Text>();
            _storyBodyText.fontSize = LoadingScreenRules.StoryTextFontSize;
            _storyBodyText.color = TextGreen;
            _storyBodyText.alignment = TextAnchor.UpperLeft;
            _storyBodyText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _storyBodyText.verticalOverflow = VerticalWrapMode.Overflow;
            _storyBodyText.lineSpacing = 1.15f;
            _storyBodyText.supportRichText = true;
            _storyBodyText.raycastTarget = false;
            _storyBodyText.font = PfeLocalisationFonts.CreateInterfaceFont(LoadingScreenRules.StoryTextFontSize);

            RectTransform promptRect = CreateTopLeftRect(
                "ClickPrompt",
                stageRect,
                new Vector2(LoadingScreenRules.ClickPromptLeft, -LoadingScreenRules.ClickPromptTop),
                new Vector2(LoadingScreenRules.ClickPromptWidth, LoadingScreenRules.ClickPromptHeight));
            _clickPromptImage = promptRect.gameObject.AddComponent<Image>();
            _clickPromptImage.preserveAspect = true;
            _clickPromptImage.raycastTarget = false;
            _clickPromptImage.color = Color.white;
        }

        private static void AddPhosphorTextGlow(GameObject target)
        {
            Color glowSoft = new Color(GlowGreen.r, GlowGreen.g, GlowGreen.b, 0.48f);
            Color glowWide = new Color(GlowGreen.r, GlowGreen.g, GlowGreen.b, 0.25f);

            Shadow s1 = target.AddComponent<Shadow>();
            s1.effectColor = glowSoft;
            s1.effectDistance = new Vector2(2f, -1f);
            s1.useGraphicAlpha = true;

            Shadow s2 = target.AddComponent<Shadow>();
            s2.effectColor = glowSoft;
            s2.effectDistance = new Vector2(-2f, 1f);
            s2.useGraphicAlpha = true;

            Shadow s3 = target.AddComponent<Shadow>();
            s3.effectColor = glowWide;
            s3.effectDistance = new Vector2(4f, 0f);
            s3.useGraphicAlpha = true;

            Shadow s4 = target.AddComponent<Shadow>();
            s4.effectColor = glowWide;
            s4.effectDistance = new Vector2(-4f, 0f);
            s4.useGraphicAlpha = true;
        }

        private static RectTransform CreateFullStretchRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return rect;
        }

        private static RectTransform CreateCenteredRect(string name, Transform parent, Vector2 size, Vector2 anchoredPos)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = anchoredPos;
            return rect;
        }

        private static RectTransform CreateTopLeftRect(string name, Transform parent, Vector2 anchoredPos, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rect = go.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = anchoredPos;
            rect.sizeDelta = size;
            return rect;
        }
    }
}
