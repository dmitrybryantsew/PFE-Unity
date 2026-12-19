using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Cysharp.Threading.Tasks;
using PFE.Character;
using PFE.Core;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Data.Localisation;
using PFE.Systems.Map.Serialization;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using PFE.UI.Common;
using PFE.UI.PipBuck;

namespace PFE.UI.MainMenu
{
    [DisallowMultipleComponent]
    public sealed class MainMenuSceneBootstrapper : MonoBehaviour
    {
        const float RefWidth = 1280f;
        const float RefHeight = 800f;
        const string SampleSceneName = GameBootData.GameSceneName;
        const float BackgroundCameraZoom = 4f;

        static readonly Color Accent = new(0.1f, 1f, 0.72f, 1f);
        static readonly Color AccentDim = new(0.08f, 0.65f, 0.48f, 1f);
        static readonly Color PanelText = new(0.18f, 1f, 0.76f, 1f);
        static readonly Color LinkGreen = new(0.4f, 1f, 0.4f, 1f);     // MainMenu.as:108 (#66FF66)
        static readonly Color Hint = new(0.16f, 0.95f, 0.7f, 1f);
        static readonly Color Version = new(1f, 1f, 0f, 1f);           // SWF TXT 473 (#FFFF00)
        static readonly Vector2 Center = new(0.5f, 0.5f);
        static readonly Vector2 BackgroundCameraOffset = new(6.4f, -4f);

        const string FooterWebsiteUrl = "http://foe.ucoz.org/main.html";
        const string FooterDeviantArtUrl = "https://www.deviantart.com/empalu";
        const string MusicLicenseUrl = "https://creativecommons.org/licenses/by-nc/4.0/legalcode";

        /// <summary>The build's version, appended to the translated <c>version</c> word
        /// (<c>MainMenu.as:276</c>).</summary>
        const string GameVersion = "1.0.3";

        /// <summary>
        /// The tip shown when the document has no <c>&lt;advice&gt;</c> block at all.
        ///
        /// <para>Kept as a literal on purpose: it is the port's own line, not one of the Oracle's
        /// tips, and it is the only text the menu can show if the localisation document is missing
        /// entirely. A build with a document uses a translated advice row instead.</para>
        /// </summary>
        const string DefaultHint =
            "You can throw a grenade or plant a mine at any moment using [G] key,\neven if you are currently using another weapon.";

        /// <summary>Fallback link entries when the document has no anchored <c>inform</c> entry.</summary>
        static readonly PipTextTable.InfoLink[] DefaultInfoLinkEntries =
        {
            new("Game website", "http://foe.ucoz.org/main.html"),
            new("The latest version of the game", "http://foe.ucoz.org/remains.html"),
            new("Game Wiki in Russian", "https://fallout-equestria-remains.fandom.com/ru/wiki/Fallout_Equestria:_Remains_%D0%B2%D0%B8%D0%BA%D0%B8"),
            new("Game Wiki in English", "https://fallout-equestria-remains.fandom.com/wiki/Fallout_Equestria:_Remains_Wiki"),
            new("Discord Server", "https://discord.gg/qWYAbsp"),
            new("Author DeviantArt page", "https://www.deviantart.com/empalu")
        };
        static readonly NewGameDifficulty[] DifficultyOrder =
        {
            NewGameDifficulty.VeryEasy, NewGameDifficulty.Easy, NewGameDifficulty.Normal, NewGameDifficulty.Hard, NewGameDifficulty.SuperHard
        };
        static readonly NewGameRuleFlags[] RuleOrder =
        {
            NewGameRuleFlags.SkipTraining, NewGameRuleFlags.FasterLevelUps, NewGameRuleFlags.WeLiveOnce,
            NewGameRuleFlags.RandomSkills, NewGameRuleFlags.SlowLearner, NewGameRuleFlags.LimitedInventory
        };

        Canvas _canvas;
        CanvasScaler _scaler;
        MainMenuManager _menuManager;
        MainMenuBackgroundRenderer _backgroundRenderer;
        Font _font;
        MainMenuCompositionDefinition _composition;
        CharacterAnimationDefinition _characterDefinition;
        CharacterStyleData _characterStyle;
        RuntimeSprites _sprites;
        NewGameSettings _settings;
        CharacterCustomizationSession _customizationSession;
        bool _suppressCustomizationEvents;

        InputField _nameInput;
        InputField _connectAddressInput;
        InputField _connectPortInput;
        Text _connectStatusText;
        PfeNetLaunchRole _connectRole = PfeNetLaunchRole.Host;
        Text _loadText;
        Toggle _loadHostToggle;
        Text _loadStatusText;
        RectTransform _loadListContainer;
        readonly List<SaveSlotCardView> _loadCards = new();
        Text _modsText;
        RectTransform _modsListContainer;
        Text _modsStatusText;
        ModLoader _modLoader;
        ContentRegistry _modContentRegistry;
        CampaignCatalog _modCampaignCatalog;
        readonly List<ModRowView> _modRows = new();
        CanvasGroup _modSettingsPanel;
        RectTransform _modSettingsContent;
        Text _modSettingsTitle;
        Text _modSettingsHint;
        string _openSettingsModId;
        int _renderedModSettingRows;
        Text _summaryText;
        Text _hintText;
        CharacterQuadPreviewPresenter _newGamePreviewPresenter;
        CharacterQuadPreviewPresenter _customizationPreviewPresenter;
        CanvasGroup _newGameContentGroup;
        CanvasGroup _customizationContentGroup;
        Slider _redSlider;
        Slider _greenSlider;
        Slider _blueSlider;
        Text _redValueText;
        Text _greenValueText;
        Text _blueValueText;
        Text _hairStyleValueText;
        Text _eyeStyleValueText;
        Text _customizationHintText;
        readonly List<CustomizationChannelRow> _customizationRows = new();

        // ── Options panel ────────────────────────────────────────────────────────────────────────
        // The shipped GameSettings asset, loaded in LoadResources and loaded FROM DISK in the same
        // place, so the panel shows the player's saved values rather than the asset's defaults and the
        // mature filter is already applied before any text is read.
        GameSettings _gameSettings;
        Slider _sfxSlider;
        Slider _musicSlider;
        Text _sfxValueText;
        Text _musicValueText;
        Text _tickRateValueText;
        Toggle _matureFilterToggle;
        Text _matureFilterLabel;
        Text _optionsStatusText;

        /// <summary>
        /// True while the panel is being populated. A <see cref="Slider"/> fires
        /// <c>onValueChanged</c> when its value is assigned in code, so without this every rebuild
        /// would write the file back to disk — and a half-built panel would commit a stale value for
        /// the control it had not reached yet.
        /// </summary>
        bool _suppressOptionsEvents;

        // ── Character selection ──────────────────────────────────────────────────────────────────
        // The picker is one screen reachable from both New Game and Connect. `_settings.characterId`
        // is the single source of truth: both panels print it and both start paths copy it into the
        // boot hand-off, so a character picked in one place cannot disagree with the other.
        Button _customizeButton;
        Text _newGameCharacterText;
        Text _connectCharacterText;
        Text _characterHintText;
        readonly List<CharacterRowView> _characterRows = new();
        bool _characterChoiceMade;

        sealed class CharacterRowView
        {
            public string Id;
            public Image Background;
            public Text Name;
            public Text Summary;
        }

        public ModLoader ModLoader => EnsureModLoader();
        public ContentRegistry ModContentRegistry => EnsureModContentRegistry();
        public CampaignCatalog ModCampaignCatalog => EnsureModCampaignCatalog();
        public RectTransform ModsListContainer => _modsListContainer;
        public int RenderedModRowCount => _modRows.Count;

        /// <summary>The load panel's card container, or <c>null</c> before the panel is built.</summary>
        public RectTransform LoadListContainer => _loadListContainer;

        /// <summary>How many save slot cards the load panel currently shows.</summary>
        public int RenderedSaveCardCount => _loadCards.Count;
        public string ModsStatusText => _modsStatusText != null ? _modsStatusText.text : string.Empty;
        public CanvasGroup ModSettingsPanel => _modSettingsPanel;
        public int RenderedModSettingRowCount => _renderedModSettingRows;
        public bool IsModSettingsOpen =>
            _modSettingsPanel != null && _modSettingsPanel.alpha > 0.5f && !string.IsNullOrEmpty(_openSettingsModId);

        public void ConfigureModServices(
            ModLoader loader,
            ContentRegistry contentRegistry = null,
            CampaignCatalog campaignCatalog = null)
        {
            _modLoader = loader;
            if (contentRegistry != null) _modContentRegistry = contentRegistry;
            if (campaignCatalog != null) _modCampaignCatalog = campaignCatalog;
            PopulateModsPanel();
        }

        void Awake()
        {
            _settings = NewGameSettings.CreateDefault();
            if (!LoadResources())
            {
                Debug.LogError("[MainMenuSceneBootstrapper] Missing required menu resources.");
                return;
            }

            ConfigureCanvas();
            BuildLayout();
        }

        void Start()
        {
            // Headless harness auto-start (the -pfe-scenario / -pfe-net-* command-line family): a
            // batchmode two-instance net session has no synthetic UI input, and the scenario watcher
            // never sees a player while the process sits in this menu. The switch takes the exact
            // flow OnStartPressed takes — same pending settings, same scene load — so an auto-started
            // game is indistinguishable from a clicked one. The net role itself comes from the CLI
            // switches and is already owned by the session bootstrap; this only boots the game scene.
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-pfe-autostart", StringComparison.OrdinalIgnoreCase))
                {
                    Debug.Log("[MainMenuSceneBootstrapper] -pfe-autostart: starting a new game without menu input.");

                    // Two peers, two bodies. The Connect panel normally calls
                    // ApplyRoleDefaultCharacter from its Host/Join toggle, and autostart skips the
                    // panel entirely — so without this both sides seeded the same free-form
                    // "Littlepip" and nothing on the wire ever carried a distinct identity. A run
                    // that reports `peer name = Littlepip` on both machines cannot tell a role
                    // mix-up from a preset mix-up, which is exactly what the roster's role default
                    // exists to prevent.
                    //
                    // Gated on the NET role flags rather than on autostart alone: a perf or
                    // single-player autostart names no role, keeps its free-form body, and therefore
                    // keeps measuring what it measured before.
                    PfeNetLaunchRole autostartRole = AutostartRole(args);
                    if (autostartRole != PfeNetLaunchRole.Off)
                    {
                        ApplyRoleDefaultCharacter(autostartRole);
                    }

                    OnStartPressed();
                    return;
                }
            }
        }

        void OnDestroy()
        {
            if (_menuManager != null)
            {
                _menuManager.ScreenChanged -= HandleScreenChanged;
            }
        }

        bool LoadResources()
        {
            _composition = Resources.Load<MainMenuCompositionDefinition>("MainMenu/MainMenuComposition");
            _characterDefinition = Resources.Load<CharacterAnimationDefinition>("Characters/PlayerAnimationDefinition");
            _characterStyle = Resources.Load<CharacterStyleData>("Character/CharacterStyleData");
            _font = CreateMenuFont();

            // The shipped settings asset. Loaded here rather than in Awake so a missing asset is one
            // more thing LoadResources reports, and loaded FROM DISK immediately: the panel must show
            // what the player last chose, not the asset's defaults.
            _gameSettings = Resources.Load<GameSettings>("GameSettings");
            if (_gameSettings == null)
            {
                // Not fatal — the menu still runs — but the Options panel would have nothing to
                // drive, which reads as "the sliders are broken" rather than "the asset is missing".
                Debug.LogWarning("[MainMenuSceneBootstrapper] No GameSettings asset in Resources. The " +
                                 "Options panel will be disabled and the game will boot on defaults.");
            }
            else
            {
                SettingsRuntime.Load(_gameSettings);
            }

            _sprites = new RuntimeSprites
            {
                menuButton = Resources.Load<Sprite>("MainMenuUI/Buttons/menu_new_game_fon"),
                languageButton = Resources.Load<Sprite>("MainMenuUI/Buttons/lang_btn_simple"),
                dialogBackground = Resources.Load<Sprite>("MainMenuUI/Dialogs/dialVid_background"),
                actionButton = Resources.Load<Sprite>("MainMenuUI/Dialogs/dialNew_butCancel"),
                difficultyOff = Resources.Load<Sprite>("MainMenuUI/Dialogs/dialNew_butVid_fon_f01"),
                difficultyOn = Resources.Load<Sprite>("MainMenuUI/Dialogs/dialNew_butVid_fon_f02"),
                checkboxOff = Resources.Load<Sprite>("MainMenuUI/Controls/checkbox_up"),
                checkboxOn = Resources.Load<Sprite>("MainMenuUI/Controls/checkbox_selected_up"),
                inputBackground = Resources.Load<Sprite>("MainMenuUI/Controls/textinput_up"),
                websiteIcon = Resources.Load<Sprite>("MainMenuUI/Icons/icon_website"),
                deviantArtIcon = Resources.Load<Sprite>("MainMenuUI/Icons/icon_deviantart")
            };

            return _composition != null && _sprites.IsValid;
        }

        void ConfigureCanvas()
        {
            _canvas = GetComponent<Canvas>() ?? gameObject.AddComponent<Canvas>();
            _scaler = GetComponent<CanvasScaler>() ?? gameObject.AddComponent<CanvasScaler>();
            _ = GetComponent<GraphicRaycaster>() ?? gameObject.AddComponent<GraphicRaycaster>();
            _menuManager = GetComponent<MainMenuManager>() ?? gameObject.AddComponent<MainMenuManager>();

            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            _scaler.referenceResolution = new Vector2(RefWidth, RefHeight);
            _scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            _scaler.matchWidthOrHeight = 0.5f;

            RectTransform rect = _canvas.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.pivot = Center;
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = Vector2.zero;
            rect.localScale = Vector3.one;
        }

        void BuildLayout()
        {
            Transform oldRoot = transform.Find("GeneratedMainMenu");
            if (oldRoot != null)
            {
                Destroy(oldRoot.gameObject);
            }

            RectTransform root = MakeRect("GeneratedMainMenu", transform, Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            BuildBackground(root);
            BuildStaticChrome(root);

            RectTransform overlayRoot = MakeRect("OverlayRoot", root, Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            CanvasGroup newGamePanel = BuildNewGamePanel(overlayRoot);
            CanvasGroup loadPanel = BuildLoadPanel(overlayRoot);
            CanvasGroup optionsPanel = BuildOptionsPanel(overlayRoot);
            CanvasGroup modsPanel = BuildModsPanel(overlayRoot);
            CanvasGroup aboutPanel = BuildAboutPanel(overlayRoot);
            CanvasGroup connectPanel = BuildConnectPanel(overlayRoot);
            CanvasGroup characterPanel = BuildCharacterPanel(overlayRoot);

            _menuManager.ConfigureRuntimeScreens(
                new Dictionary<MainMenuScreen, CanvasGroup>
                {
                    { MainMenuScreen.NewGame, newGamePanel },
                    { MainMenuScreen.LoadGame, loadPanel },
                    { MainMenuScreen.Options, optionsPanel },
                    { MainMenuScreen.Mods, modsPanel },
                    { MainMenuScreen.About, aboutPanel },
                    { MainMenuScreen.Connect, connectPanel },
                    { MainMenuScreen.Character, characterPanel }
                },
                MainMenuScreen.Title);

            _menuManager.ScreenChanged -= HandleScreenChanged;
            _menuManager.ScreenChanged += HandleScreenChanged;
            HandleScreenChanged(_menuManager.CurrentScreen);

            RefreshSummary();
            // Populate the character labels/rows once the panels exist. Before this the picker's rows
            // are empty and the two "Character" lines are blank, which reads as "no characters".
            RefreshCharacterSelection();
            LayoutRebuilder.ForceRebuildLayoutImmediate(root);
        }

        void BuildBackground(RectTransform parent)
        {
            _backgroundRenderer ??= GetComponent<MainMenuBackgroundRenderer>() ?? gameObject.AddComponent<MainMenuBackgroundRenderer>();
            _backgroundRenderer.Configure(_composition);
            _backgroundRenderer.ConfigureFraming(BackgroundCameraZoom, BackgroundCameraOffset);
        }

        void BuildStaticChrome(RectTransform parent)
        {
            // Full-height left column: Navigation (top), InfoBlock (middle), Footer (bottom).
            // Driven by VerticalLayoutGroup + flexible spacers so no block can overlap another on
            // wide/short viewports or when a translation wraps onto extra lines.
            RectTransform leftColumn = MakeRect("LeftColumn", parent, new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), Vector2.zero, Vector2.zero);
            leftColumn.offsetMin = new Vector2(64f, 20f);
            leftColumn.offsetMax = new Vector2(404f, -48f);
            VerticalLayoutGroup columnLayout = leftColumn.gameObject.AddComponent<VerticalLayoutGroup>();
            columnLayout.childAlignment = TextAnchor.UpperLeft;
            columnLayout.spacing = 0f;
            columnLayout.childControlWidth = true;
            columnLayout.childControlHeight = true;
            columnLayout.childForceExpandWidth = true;
            columnLayout.childForceExpandHeight = false;

            RectTransform nav = MakeRect("Navigation", leftColumn, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            VerticalLayoutGroup navLayout = nav.gameObject.AddComponent<VerticalLayoutGroup>();
            navLayout.padding = new RectOffset(20, 0, 0, 0);
            navLayout.childAlignment = TextAnchor.UpperLeft;
            navLayout.spacing = 10f;
            navLayout.childControlWidth = false;
            navLayout.childControlHeight = false;
            navLayout.childForceExpandWidth = false;
            navLayout.childForceExpandHeight = false;

            MakeMenuButton(nav, "Continue", Vector2.zero, new Vector2(232f, 48f), 22, OnContinuePressed, "contgame");
            MakeMenuButton(nav, "Load game", Vector2.zero, new Vector2(196f, 32f), 16, OnLoadPressed, "loadgame");
            MakeMenuButton(nav, "New game", Vector2.zero, new Vector2(196f, 32f), 16, () => _menuManager.ShowNewGame(), "newgame");
            MakeMenuButton(nav, "Options", Vector2.zero, new Vector2(196f, 32f), 16, () => _menuManager.ShowOptions(), "options");
            MakeMenuButton(nav, "Mods", Vector2.zero, new Vector2(196f, 32f), 16, OnModsPressed);
            MakeMenuButton(nav, "Authors", Vector2.zero, new Vector2(196f, 32f), 16, () => _menuManager.ShowAbout(), "about");
            MakeMenuButton(nav, "Connect (LAN)", Vector2.zero, new Vector2(196f, 32f), 16, () => _menuManager.ShowConnect());

            AddFlexibleSpacer("LeftSpacerTop", leftColumn, 16f);

            // `mm.info.txt.htmlText = Res.txt("g","inform") + "<br>" + Res.txt("g","inform",1)`
            // (MainMenu.as:305-306) — clickable #66FF66 anchors with underline on hover.
            string infoHeaderText = Gui("inform", "Useful information and links:");
            IReadOnlyList<PipTextTable.InfoLink> infoLinks = InfoLinkEntries();
            if (!string.IsNullOrEmpty(infoHeaderText) || infoLinks.Count > 0)
            {
                RectTransform info = MakeRect("InfoBlock", leftColumn, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
                VerticalLayoutGroup infoLayout = info.gameObject.AddComponent<VerticalLayoutGroup>();
                infoLayout.padding = new RectOffset(20, 0, 0, 0);
                infoLayout.childAlignment = TextAnchor.UpperLeft;
                infoLayout.spacing = 2f;
                infoLayout.childControlWidth = true;
                infoLayout.childControlHeight = true;
                infoLayout.childForceExpandWidth = true;
                infoLayout.childForceExpandHeight = false;

                MakeText("InfoHeader", info, infoHeaderText, 15, Accent, TextAnchor.UpperLeft, Vector2.zero, Vector2.zero, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f));

                RectTransform headerGap = MakeRect("InfoHeaderGap", info, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
                LayoutElement gapElement = headerGap.gameObject.AddComponent<LayoutElement>();
                gapElement.minHeight = 10f;
                gapElement.preferredHeight = 10f;

                for (int i = 0; i < infoLinks.Count; i++)
                {
                    PipTextTable.InfoLink entry = infoLinks[i];
                    MakeHyperlinkRow($"InfoLink_{i}", info, entry.Label, entry.Href, 15, null, Vector2.zero);
                }
            }

            AddFlexibleSpacer("LeftSpacerBottom", leftColumn, 12f);

            // SWF `link` MovieClip (SPR 487: globe icon + foe.ucoz.org, DA icon + deviantart.com/empalu)
            // followed by bold yellow `version` (MainMenu.as:114-115, 276).
            RectTransform footer = MakeRect("Footer", leftColumn, new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f), Vector2.zero, Vector2.zero);
            VerticalLayoutGroup footerLayout = footer.gameObject.AddComponent<VerticalLayoutGroup>();
            footerLayout.childAlignment = TextAnchor.UpperLeft;
            footerLayout.spacing = 4f;
            footerLayout.childControlWidth = true;
            footerLayout.childControlHeight = true;
            footerLayout.childForceExpandWidth = true;
            footerLayout.childForceExpandHeight = false;

            MakeHyperlinkRow("Site", footer, "foe.ucoz.org", FooterWebsiteUrl, 18, _sprites.websiteIcon, new Vector2(17f, 17f));
            MakeHyperlinkRow("DA", footer, "deviantart.com/empalu", FooterDeviantArtUrl, 18, _sprites.deviantArtIcon, new Vector2(18f, 18f));

            RectTransform versionGap = MakeRect("VersionGap", footer, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            LayoutElement versionGapElem = versionGap.gameObject.AddComponent<LayoutElement>();
            versionGapElem.minHeight = 6f;
            versionGapElem.preferredHeight = 6f;

            Text versionText = MakeText("Version", footer, VersionText(), 16, Version, TextAnchor.UpperLeft, Vector2.zero, Vector2.zero, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f));
            versionText.fontStyle = FontStyle.Bold;

            // `mm.adv` (MainMenu.as:136-137, 303-304, 556-576) — left-click cycles forward,
            // right-click cycles backward; stretched between left column and language column.
            _hintText = MakeText("Hint", parent, AdviceText(), 16, Hint, TextAnchor.UpperLeft, Vector2.zero, Vector2.zero, new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0.5f, 0f));
            _hintText.raycastTarget = true;
            RectTransform hintRect = _hintText.rectTransform;
            hintRect.offsetMin = new Vector2(416f, 22f);
            hintRect.offsetMax = new Vector2(-196f, 22f);
            ContentSizeFitter hintFitter = hintRect.gameObject.AddComponent<ContentSizeFitter>();
            hintFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            hintFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            hintRect.gameObject.AddComponent<MainMenuAdviceClicker>().Initialize(() => StepAdvice(1), () => StepAdvice(-1));

            BuildLanguageButtons(parent);
        }

        void AddFlexibleSpacer(string name, RectTransform parent, float minHeight)
        {
            RectTransform spacer = MakeRect(name, parent, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            LayoutElement element = spacer.gameObject.AddComponent<LayoutElement>();
            element.minHeight = minHeight;
            element.flexibleHeight = 1f;
        }

        Button MakeHyperlinkRow(string name, RectTransform parent, string label, string url, int fontSize, Sprite icon, Vector2 iconSize)
        {
            RectTransform row = MakeRect(name, parent, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            HorizontalLayoutGroup rowLayout = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            rowLayout.childAlignment = TextAnchor.MiddleLeft;
            rowLayout.spacing = 8f;
            rowLayout.childControlWidth = true;
            rowLayout.childControlHeight = true;
            rowLayout.childForceExpandWidth = false;
            rowLayout.childForceExpandHeight = false;

            // Transparent raycast target so the full link line is easy to click.
            Image hitArea = row.gameObject.AddComponent<Image>();
            hitArea.color = new Color(0f, 0f, 0f, 0f);
            hitArea.raycastTarget = true;

            Button button = row.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = hitArea;

            if (icon != null)
            {
                Image iconImage = MakeImage("Icon", row, icon, Color.white, Center, Center, Center, Vector2.zero, iconSize);
                iconImage.preserveAspect = true;
                LayoutElement iconLayout = iconImage.gameObject.AddComponent<LayoutElement>();
                iconLayout.minWidth = iconSize.x;
                iconLayout.preferredWidth = iconSize.x;
                iconLayout.minHeight = iconSize.y;
                iconLayout.preferredHeight = iconSize.y;
                iconLayout.flexibleWidth = 0f;
            }

            RectTransform textHolder = MakeRect("LabelHolder", row, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), Vector2.zero, Vector2.zero);
            VerticalLayoutGroup holderLayout = textHolder.gameObject.AddComponent<VerticalLayoutGroup>();
            holderLayout.childAlignment = TextAnchor.UpperLeft;
            holderLayout.spacing = 0f;
            holderLayout.childControlWidth = true;
            holderLayout.childControlHeight = true;
            holderLayout.childForceExpandWidth = true;
            holderLayout.childForceExpandHeight = false;

            Text text = MakeText("Label", textHolder, label, fontSize, LinkGreen, TextAnchor.MiddleLeft, Vector2.zero, Vector2.zero, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f));
            text.raycastTarget = false;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;

            // 1px hover underline reproducing Flash StyleSheet `a:hover { textDecoration: "underline" }`.
            Image underline = MakeImage("Underline", textHolder, null, LinkGreen, new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 0f), Vector2.zero, Vector2.zero);
            LayoutElement underlineLayout = underline.gameObject.AddComponent<LayoutElement>();
            underlineLayout.minHeight = 1f;
            underlineLayout.preferredHeight = 1f;
            underline.enabled = false;

            row.gameObject.AddComponent<HyperlinkHover>().Initialize(text, underline, LinkGreen, Color.white);

            string targetUrl = url;
            button.onClick.AddListener(() => OpenExternalUrl(targetUrl));
            return button;
        }

        static void OpenExternalUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            Application.OpenURL(url);
        }

        /// <summary>
        /// The nine pack buttons, built from <c>lang.xml</c> rather than a literal array.
        ///
        /// <para><b>Why the manifest and not a list.</b> The port carried a hardcoded
        /// <c>Languages</c> array with the right nine names, which was correct as decoration and would
        /// have been wrong the moment a pack was added, renamed or marked <c>off</c>. The manifest is
        /// the same file the Oracle reads (<c>MainMenu.as:250</c>), so the picker and the loader cannot
        /// disagree about what exists.</para>
        ///
        /// <para><b>Hidden when there is nothing to choose.</b> <c>if(world.kolLangs &gt; 1)</c>
        /// (<c>MainMenu.as:244</c>) — a build with one pack shows no buttons at all, which is exactly
        /// the pre-localisation port.</para>
        /// </summary>
        void BuildLanguageButtons(RectTransform parent)
        {
            IReadOnlyList<LocalisationCatalog.Pack> packs = LocalisationCatalog.Available;
            if (packs.Count <= 1) return;

            // MainMenu.as:249-256 decrements _loc1_ from kolLangs-1 down to 0 and places each button
            // at y = -_loc1_ * 40, putting pack[0] (Русский) at the TOP and pack[last] (日本語) at the BOTTOM.
            RectTransform languages = MakeRect("Languages", parent, new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(1f, 0f), Vector2.zero, new Vector2(-24f, 24f));
            VerticalLayoutGroup layout = languages.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.childAlignment = TextAnchor.LowerRight;
            layout.spacing = 4f;
            layout.childControlWidth = false;
            layout.childControlHeight = false;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = false;

            ContentSizeFitter fitter = languages.gameObject.AddComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            for (int i = 0; i < packs.Count; i++)
            {
                string id = packs[i].Id;
                MakeLanguageButton(languages, packs[i].NativeName, Vector2.zero, new Vector2(140f, 34f),
                    () => OnLanguagePressed(id));
            }
        }

        /// <summary>
        /// Switches the interface language in place — the Oracle's <c>funLang</c>
        /// (<c>MainMenu.as:687-707</c>) plus the reload its <c>step</c> performs when the document
        /// arrives (<c>:735-747</c>).
        ///
        /// <para><b>Why a full rebuild and not a text pass.</b> The Oracle re-applies every caption
        /// through <c>setMainLang</c> and <c>pip.updateLang</c>; the port builds its whole menu from
        /// code, so the equivalent is to build it again — which is also what makes every generated
        /// label, row and difficulty button correct without a per-widget refresh path. The cost is a
        /// few hundred objects, once per click.</para>
        ///
        /// <para><b>Order matters.</b> The catalogue is switched <i>before</i> the rebuild so the new
        /// labels are resolved from the new document on their very first pass; the setting is written
        /// after a successful switch so a failed load does not persist a language the player never
        /// got.</para>
        /// </summary>
        void OnLanguagePressed(string id)
        {
            if (string.Equals(id, LocalisationCatalog.Language, StringComparison.Ordinal)) return;   // :690

            if (!PfeTextTableProvider.SetLanguage(id)) return;

            if (_gameSettings != null)
            {
                _gameSettings.Language = id;
                SettingsRuntime.Save(_gameSettings);
            }

            BuildLayout();
        }

        /// <summary>The version line — <c>"&lt;b&gt;" + guiText("version") + " " + version</c>
        /// (<c>MainMenu.as:276</c>), with the word translated and the number fixed.</summary>
        string VersionText()
        {
            string word = PfeTextTableProvider.Shared.TryGet("g", "version", 0, out string localised) &&
                          !string.IsNullOrEmpty(localised)
                ? localised
                : "Version";
            return word + " " + GameVersion;
        }

        /// <summary>
        /// The anchored link list — <c>Res.txt("g","inform",1)</c>'s six <c>&lt;a href&gt;</c>
        /// entries with localized labels and target URLs.
        /// </summary>
        IReadOnlyList<PipTextTable.InfoLink> InfoLinkEntries()
        {
            IReadOnlyList<PipTextTable.InfoLink> links = PfeTextTableProvider.Shared.InfoLinkEntries("gui", "inform");
            return links.Count > 0 ? links : DefaultInfoLinkEntries;
        }

        /// <summary>
        /// The rotating tip — <c>Res.advText(nadv)</c> (<c>MainMenu.as:303, 556-576</c>).
        /// </summary>
        string AdviceText()
        {
            PipTextTable text = PfeTextTableProvider.Shared;
            int count = text.AdviceCount;
            if (count <= 0) return DefaultHint;

            int rawIndex = _gameSettings != null ? _gameSettings.AdviceIndex : 0;
            int index = ((rawIndex % count) + count) % count;
            string advice = text.Advice(index);
            return string.IsNullOrEmpty(advice) ? DefaultHint : advice;
        }

        /// <summary>
        /// Steps the tip cursor forward (+1, <c>funAdv</c>) or backward (-1, <c>funAdvR</c>) on
        /// pointer click (<c>MainMenu.as:556-576</c>) and updates the label in place.
        /// </summary>
        void StepAdvice(int delta)
        {
            int count = PfeTextTableProvider.Shared.AdviceCount;
            if (count <= 0) return;

            if (_gameSettings != null)
            {
                _gameSettings.AdviceIndex = ((_gameSettings.AdviceIndex + delta) % count + count) % count;
                SettingsRuntime.Save(_gameSettings);
            }

            if (_hintText != null)
            {
                _hintText.text = AdviceText();
            }
        }

        CanvasGroup BuildNewGamePanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("NewGamePanel", parent, new Vector2(823f, 610f));
            RectTransform rect = (RectTransform)panel.transform;

            RectTransform content = MakeRect("NewGameContent", rect, Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            _newGameContentGroup = content.gameObject.AddComponent<CanvasGroup>();
            MakeText("Title", content, Gui("newgame", "New game"), 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 250f), new Vector2(320f, 24f), Center, Center, Center);

            // Who this run is played as. Deliberately beside the difficulty column rather than inside
            // the name/preview stack: a preset owns the name and the body, so the two controls it
            // overrides live together and the picker is one click from both.
            _newGameCharacterText = MakeText("CharacterLabel", content, string.Empty, 14, PanelText,
                TextAnchor.UpperLeft, new Vector2(-250f, 268f), new Vector2(250f, 40f),
                Center, Center, Center);
            MakeActionButton(content, "Choose character", new Vector2(-250f, 232f), new Vector2(220f, 30f),
                () => _menuManager.ShowCharacter());

            RectTransform difficultyRoot = MakeRect("DifficultyRoot", content, Center, Center, Center, new Vector2(270f, 320f), new Vector2(-215f, 54f));
            ToggleGroup difficultyGroup = difficultyRoot.gameObject.AddComponent<ToggleGroup>();

            // MainMenu.as:281 — the Oracle labels this column. Without it the five rows read as five
            // unexplained words, and the word the player needs ("Difficulty options") is already
            // translated in every pack.
            MakeText("DifficultyHeader", content, Gui("hardopt", "Difficulty options"), 14, Hint,
                TextAnchor.MiddleCenter, new Vector2(-215f, 222f), new Vector2(270f, 20f),
                Center, Center, Center);

            float difficultyY = 120f;
            foreach (NewGameDifficulty difficulty in DifficultyOrder)
            {
                Toggle toggle = MakeDifficultyToggle(difficultyRoot, difficulty, difficultyGroup, new Vector2(0f, difficultyY));
                toggle.isOn = difficulty == _settings.difficulty;
                difficultyY -= 58f;
            }

            MakeText("NameLabel", content, Gui("inputname", "Enter your character's name"), 16, PanelText, TextAnchor.MiddleCenter, new Vector2(30f, 196f), new Vector2(200f, 22f), Center, Center, Center);
            _nameInput = MakeInput(content, new Vector2(30f, 163f), new Vector2(195f, 32f));
            _nameInput.text = _settings.playerName;
            _nameInput.onValueChanged.AddListener(value =>
            {
                _settings.playerName = string.IsNullOrWhiteSpace(value) ? "Littlepip" : value.Trim();
                RefreshSummary();
            });

            RectTransform preview = MakeRect("Preview", content, Center, Center, Center, new Vector2(200f, 240f), new Vector2(30f, 22f));
            MakeImage("PreviewBacking", preview, null, new Color(0f, 0f, 0f, 0.35f), Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            _newGamePreviewPresenter = BuildCharacterPreview(preview, _settings.appearance, 28);

            _customizeButton = MakeActionButton(content, "Customize appearance", new Vector2(30f, -126f), new Vector2(220f, 40f), OpenCustomizationPanel, "butvid");

            RectTransform rules = MakeRect("Rules", content, Center, Center, Center, new Vector2(250f, 250f), new Vector2(265f, 78f));
            float ruleY = 110f;
            foreach (NewGameRuleFlags flag in RuleOrder)
            {
                MakeRuleToggle(rules, flag, new Vector2(0f, ruleY));
                ruleY -= 38f;
            }

            _summaryText = MakeText("Summary", content, string.Empty, 15, PanelText, TextAnchor.MiddleCenter, new Vector2(0f, -196f), new Vector2(620f, 72f), Center, Center, Center);
            MakeText("Warning", content, Gui("loadwarn", "Attention! Autosave slot will be overwritten."), 15, Version, TextAnchor.MiddleCenter, new Vector2(0f, -256f), new Vector2(520f, 24f), Center, Center, Center);
            MakeActionButton(content, "Cancel", new Vector2(-104f, -286f), new Vector2(168f, 44f), () => _menuManager.ShowTitle(), "cancel");
            MakeActionButton(content, "Start", new Vector2(104f, -286f), new Vector2(168f, 44f), OnStartPressed);

            _customizationContentGroup = BuildCustomizationPanel(rect);
            SetCanvasGroupVisible(_customizationContentGroup, false);
            return panel;
        }

        CanvasGroup BuildLoadPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("LoadPanel", parent, new Vector2(760f, 460f));
            RectTransform rect = (RectTransform)panel.transform;
            MakeText("Title", rect, Gui("loadgame", "Load game"), 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 186f), new Vector2(320f, 24f), Center, Center, Center);

            // The list is a real scroll view rather than the single text block this panel used to
            // hold. The old body was a StringBuilder of "1. <guid>" lines with a TODO at the bottom:
            // readable, but nothing in it could be clicked, so Load game was a dead end and Continue
            // had nowhere to send the player.
            RectTransform scrollViewport = MakeRect("LoadScrollViewport", rect, Center, Center, Center,
                new Vector2(660f, 282f), new Vector2(0f, 20f));
            Image viewportBg = scrollViewport.gameObject.AddComponent<Image>();
            viewportBg.color = new Color(0f, 0f, 0f, 0.28f);
            scrollViewport.gameObject.AddComponent<RectMask2D>();
            ScrollRect scrollRect = scrollViewport.gameObject.AddComponent<ScrollRect>();
            scrollRect.horizontal = false;
            scrollRect.vertical = true;
            scrollRect.scrollSensitivity = 24f;

            _loadListContainer = MakeRect("LoadListContent", scrollViewport,
                new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, 0f), Vector2.zero);
            scrollRect.content = _loadListContainer;
            scrollRect.viewport = scrollViewport;

            // The empty state, kept as its own label so the list can be empty without the panel
            // looking broken (and so "no saves" does not have to pretend to be a card).
            _loadText = MakeText("Empty", rect, string.Empty, 16, PanelText, TextAnchor.MiddleCenter,
                new Vector2(0f, 10f), new Vector2(620f, 120f), Center, Center, Center);

            RectTransform hostRow = MakeRect("LoadHostRow", rect, Center, Center, Center,
                new Vector2(520f, 28f), new Vector2(0f, -140f));
            _loadHostToggle = hostRow.gameObject.AddComponent<Toggle>();
            _loadHostToggle.transition = Selectable.Transition.None;
            Image hostOff = MakeImage("Off", hostRow, _sprites.checkboxOff, Color.white,
                Center, Center, Center, new Vector2(-246f, 0f), new Vector2(16f, 16f));
            Image hostOn = MakeImage("On", hostRow, _sprites.checkboxOn, Color.white,
                Center, Center, Center, new Vector2(-246f, 0f), new Vector2(16f, 16f));
            hostOff.raycastTarget = true;
            hostOn.enabled = false;
            _loadHostToggle.targetGraphic = hostOff;
            _loadHostToggle.graphic = hostOn;
            Text hostLabel = MakeText("Label", hostRow, "Host this save on LAN", 15, PanelText,
                TextAnchor.MiddleLeft, new Vector2(14f, 0f), new Vector2(480f, 24f),
                Center, Center, Center);
            _loadHostToggle.onValueChanged.AddListener(isOn =>
            {
                hostOn.enabled = isOn;
                hostLabel.color = isOn ? Accent : PanelText;
            });

            _loadStatusText = MakeText("LoadStatus", rect, string.Empty, 13, Version,
                TextAnchor.MiddleCenter, new Vector2(0f, -164f), new Vector2(640f, 18f),
                Center, Center, Center);

            MakeActionButton(rect, "Close", new Vector2(0f, -200f), new Vector2(180f, 40f),
                () => _menuManager.ShowTitle(), "close");
            PopulateLoadPanel();
            return panel;
        }

        /// <summary>
        /// The Options screen — the port of the parts of <c>PipPageOpt.as</c>'s Options sub-page
        /// (<c>PipPageOpt.as:154-215</c>) that this port actually has: the two volume sliders, the
        /// simulation tick rate and the mature-content filter.
        ///
        /// <para><b>What replaced what.</b> This panel used to be four lines of text ending in a
        /// <c>TODO: hook real display, audio, controls, and gameplay toggles</c>. Every control here
        /// now writes <see cref="GameSettings"/> and persists through <see cref="SettingsRuntime"/>, so
        /// the main menu and the in-game page edit the same file and cannot disagree.</para>
        ///
        /// <para><b>Deliberately absent: fullscreen, zoom, camera shake, hit numbers, hints, system
        /// cursor.</b> Each is a display or gameplay toggle with no ported consumer, and a checkbox
        /// that changes nothing is worse than no checkbox — it teaches the player the panel lies.
        /// They are named in the hint line instead, so the gap is visible rather than silent.</para>
        /// </summary>
        CanvasGroup BuildOptionsPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("OptionsPanel", parent, new Vector2(760f, 460f));
            RectTransform rect = (RectTransform)panel.transform;
            MakeText("Title", rect, Gui("options", "Options"), 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 196f), new Vector2(320f, 24f), Center, Center, Center);

            _sfxSlider = MakeVolumeSlider(rect, "SfxVolume", "Sound volume", 132f, out _sfxValueText);
            _musicSlider = MakeVolumeSlider(rect, "MusicVolume", "Music volume", 88f, out _musicValueText);

            // The tick rate is a discrete choice of four values, so it is a cycling button rather than a
            // slider: a slider would imply a continuum and would invite 45 Hz, which snaps to 30 and
            // would look like the control ignored the player.
            MakeText("TickRateLabel", rect, "Simulation rate", 16, PanelText, TextAnchor.MiddleLeft,
                new Vector2(-300f, 34f), new Vector2(220f, 24f), Center, Center, Center);
            _tickRateValueText = MakeText("TickRateValue", rect, string.Empty, 16, Accent,
                TextAnchor.MiddleCenter, new Vector2(-40f, 34f), new Vector2(140f, 24f), Center, Center, Center);
            MakeActionButton(rect, "Change", new Vector2(110f, 34f), new Vector2(120f, 30f), CycleTickRate);

            _matureFilterToggle = MakeCheckboxRow(rect, "MatureFilter", "Filter obscene language", -14f,
                out _matureFilterLabel);

            _optionsStatusText = MakeText("Status", rect, string.Empty, 14, Hint, TextAnchor.MiddleCenter,
                new Vector2(0f, -64f), new Vector2(640f, 22f), Center, Center, Center);

            MakeText("Hint", rect,
                "Volumes apply immediately. The simulation rate applies when the game is next started.\n" +
                "Fullscreen, zoom, camera shake and hit-number toggles are not ported yet.",
                13, PanelText, TextAnchor.MiddleCenter, new Vector2(0f, -108f), new Vector2(660f, 44f),
                Center, Center, Center);

            MakeActionButton(rect, "Close", new Vector2(0f, -196f), new Vector2(180f, 44f), () => _menuManager.ShowTitle(), "close");

            RefreshOptionsControls();
            return panel;
        }

        /// <summary>
        /// One 0..100 volume row. Whole numbers because that is what the Oracle's
        /// <c>ScrollBar</c> reports (<c>Math.round(Snd.globalVol * 100)</c>, <c>PipPageOpt.as:168</c>)
        /// and because a 0.01 step on a 228 px track is a sub-pixel change the player cannot aim at.
        /// </summary>
        Slider MakeVolumeSlider(RectTransform parent, string name, string label, float y, out Text valueText)
        {
            RectTransform row = MakeRect(name + "Row", parent, Center, Center, Center, new Vector2(660f, 30f), new Vector2(0f, y));
            MakeText("Label", row, label, 16, PanelText, TextAnchor.MiddleLeft,
                new Vector2(-270f, 0f), new Vector2(220f, 24f), Center, Center, Center);

            RectTransform sliderRect = MakeRect(name + "Slider", row, Center, Center, Center, new Vector2(300f, 18f), new Vector2(-20f, 0f));
            Image background = sliderRect.gameObject.AddComponent<Image>();
            background.color = new Color(0f, 0.18f, 0.14f, 0.92f);

            RectTransform fillArea = MakeRect("FillArea", sliderRect, Vector2.zero, Vector2.one, Center, new Vector2(-14f, -8f), Vector2.zero);
            Image fill = MakeImage("Fill", fillArea, null, Accent, new Vector2(0f, 0f), new Vector2(1f, 1f), Center, Vector2.zero, Vector2.zero);
            RectTransform handle = MakeRect("Handle", sliderRect, Center, Center, Center, new Vector2(12f, 18f), Vector2.zero);
            Image handleImage = handle.gameObject.AddComponent<Image>();
            handleImage.color = Color.white;

            Slider slider = sliderRect.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.minValue = 0f;
            slider.maxValue = 100f;
            slider.wholeNumbers = true;
            slider.targetGraphic = handleImage;
            slider.fillRect = fill.rectTransform;
            slider.handleRect = handle;

            // Assigned to a local first: an `out` parameter cannot be captured by the lambda below.
            Text value = MakeText("Value", row, "0", 16, Accent, TextAnchor.MiddleRight,
                new Vector2(270f, 0f), new Vector2(80f, 24f), Center, Center, Center);
            valueText = value;

            // The volume this row owns, so one handler serves both sliders without the row having to
            // remember which is which at the call site.
            bool isSfx = name == "SfxVolume";
            slider.onValueChanged.AddListener(percent =>
            {
                value.text = Mathf.RoundToInt(percent) + "%";
                OnVolumeChanged(isSfx, percent);
            });

            return slider;
        }

        /// <summary>
        /// One checkbox row, built the way <see cref="MakeRuleToggle"/> builds the new-game rules: an
        /// off image that takes the click and an on image toggled over it. Two images rather than one
        /// swapped sprite, because the imported checkbox art is a pair.
        /// </summary>
        Toggle MakeCheckboxRow(RectTransform parent, string name, string label, float y, out Text labelText)
        {
            RectTransform row = MakeRect(name + "Row", parent, Center, Center, Center, new Vector2(660f, 28f), new Vector2(0f, y));
            Toggle toggle = row.gameObject.AddComponent<Toggle>();
            toggle.transition = Selectable.Transition.None;

            Image off = MakeImage("Off", row, _sprites.checkboxOff, Color.white, Center, Center, Center, new Vector2(-300f, 0f), new Vector2(16f, 16f));
            Image on = MakeImage("On", row, _sprites.checkboxOn, Color.white, Center, Center, Center, new Vector2(-300f, 0f), new Vector2(16f, 16f));
            off.raycastTarget = true;
            toggle.targetGraphic = off;
            toggle.graphic = on;

            Text labelView = MakeText("Label", row, label, 16, PanelText, TextAnchor.MiddleLeft,
                new Vector2(20f, 0f), new Vector2(560f, 24f), Center, Center, Center);
            labelText = labelView;

            toggle.onValueChanged.AddListener(isOn =>
            {
                on.enabled = isOn;
                labelView.color = isOn ? Accent : PanelText;
                OnMatureFilterChanged(isOn);
            });

            return toggle;
        }

        /// <summary>
        /// Pushes the live settings into the controls. Runs at build time and after every external
        /// change (a reset, or the panel being reopened), with event dispatch suppressed so populating
        /// the panel cannot write the file back to disk.
        /// </summary>
        void RefreshOptionsControls()
        {
            _suppressOptionsEvents = true;
            try
            {
                bool hasSettings = _gameSettings != null;

                if (_sfxSlider != null)
                {
                    _sfxSlider.interactable = hasSettings;
                    _sfxSlider.value = hasSettings ? Mathf.RoundToInt(_gameSettings.SfxVolume * 100f) : 0f;
                }

                if (_musicSlider != null)
                {
                    _musicSlider.interactable = hasSettings;
                    _musicSlider.value = hasSettings ? Mathf.RoundToInt(_gameSettings.MusicVolume * 100f) : 0f;
                }

                if (_sfxValueText != null) _sfxValueText.text = Mathf.RoundToInt(_sfxSlider != null ? _sfxSlider.value : 0f) + "%";
                if (_musicValueText != null) _musicValueText.text = Mathf.RoundToInt(_musicSlider != null ? _musicSlider.value : 0f) + "%";

                if (_tickRateValueText != null)
                {
                    _tickRateValueText.text = hasSettings
                        ? _gameSettings.SimulationTicksPerSecond + " Hz"
                        : "n/a";
                }

                if (_matureFilterToggle != null)
                {
                    _matureFilterToggle.interactable = hasSettings;
                    _matureFilterToggle.isOn = hasSettings && _gameSettings.MatureContentFilter;
                }

                if (_matureFilterLabel != null)
                {
                    _matureFilterLabel.color = _matureFilterToggle != null && _matureFilterToggle.isOn ? Accent : PanelText;
                }

                if (_optionsStatusText != null && _gameSettings == null)
                {
                    _optionsStatusText.text = "No GameSettings asset was found, so these controls are read-only.";
                }
            }
            finally
            {
                _suppressOptionsEvents = false;
            }
        }

        void OnVolumeChanged(bool isSfx, float percent)
        {
            if (_suppressOptionsEvents || _gameSettings == null)
            {
                return;
            }

            float volume = Mathf.Clamp01(percent / 100f);
            if (isSfx) _gameSettings.SfxVolume = volume;
            else _gameSettings.MusicVolume = volume;

            CommitOptions();
        }

        void OnMatureFilterChanged(bool isOn)
        {
            if (_suppressOptionsEvents || _gameSettings == null)
            {
                return;
            }

            _gameSettings.MatureContentFilter = isOn;
            CommitOptions();
        }

        /// <summary>
        /// Applies and persists whatever just changed.
        ///
        /// <para><b>Applied before persisted, and both through <see cref="SettingsRuntime"/>.</b> The
        /// mature filter is a static the simulation reads, so a change that was only written to disk
        /// would look ignored until the next boot; the volume is polled by
        /// <c>AudioVolumeSync</c> from the settings object, so the write to the object is what makes it
        /// audible this frame.</para>
        /// </summary>
        void CommitOptions()
        {
            SettingsRuntime.Apply(_gameSettings);
            SettingsRuntime.Save(_gameSettings);

            if (_optionsStatusText != null)
            {
                _optionsStatusText.text = "Saved.";
            }
        }

        void CycleTickRate()
        {
            if (_gameSettings == null)
            {
                return;
            }

            _gameSettings.SimulationTicksPerSecond = SimClock.NextSupported(_gameSettings.SimulationTicksPerSecond);
            SettingsRuntime.Save(_gameSettings);

            if (_tickRateValueText != null) _tickRateValueText.text = _gameSettings.SimulationTicksPerSecond + " Hz";
            if (_optionsStatusText != null)
            {
                _optionsStatusText.text = $"Simulation rate set to {_gameSettings.SimulationTicksPerSecond} Hz — " +
                                          "takes effect on the next start.";
            }
        }

        CanvasGroup BuildModsPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("ModsPanel", parent, new Vector2(820f, 560f));
            RectTransform rect = (RectTransform)panel.transform;
            MakeText("Title", rect, "Mods", 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 236f), new Vector2(320f, 24f), Center, Center, Center);
            _modsText = MakeText("Summary", rect, string.Empty, 14, PanelText, TextAnchor.UpperLeft, new Vector2(0f, 198f), new Vector2(720f, 38f), Center, Center, Center);

            RectTransform scrollViewport = MakeRect("ModsScrollViewport", rect, Center, Center, Center, new Vector2(720f, 310f), new Vector2(0f, 14f));
            Image viewportBg = scrollViewport.gameObject.AddComponent<Image>();
            viewportBg.color = new Color(0f, 0f, 0f, 0.28f);
            scrollViewport.gameObject.AddComponent<RectMask2D>();
            ScrollRect scrollRect = scrollViewport.gameObject.AddComponent<ScrollRect>();
            scrollRect.horizontal = false;
            scrollRect.vertical = true;
            scrollRect.scrollSensitivity = 24f;

            _modsListContainer = MakeRect("ModsListContent", scrollViewport, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, 0f), Vector2.zero);
            scrollRect.content = _modsListContainer;
            scrollRect.viewport = scrollViewport;

            _modsStatusText = MakeText("Status", rect, string.Empty, 14, Hint, TextAnchor.MiddleCenter, new Vector2(0f, -166f), new Vector2(720f, 36f), Center, Center, Center);

            MakeActionButton(rect, "Apply", new Vector2(-110f, -226f), new Vector2(180f, 44f), ApplyModChanges);
            MakeActionButton(rect, "Close", new Vector2(110f, -226f), new Vector2(180f, 44f), () => _menuManager.ShowTitle(), "close");
            _modSettingsPanel = BuildModSettingsPanel(rect);
            PopulateModsPanel();
            return panel;
        }

        CanvasGroup BuildModSettingsPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("ModSettingsPanel", parent, new Vector2(560f, 470f));
            RectTransform rect = (RectTransform)panel.transform;
            _modSettingsTitle = MakeText("Title", rect, "Mod settings", 20, Accent, TextAnchor.MiddleCenter,
                new Vector2(0f, 202f), new Vector2(480f, 24f), Center, Center, Center);
            _modSettingsHint = MakeText("Hint", rect, string.Empty, 13, Hint, TextAnchor.MiddleCenter,
                new Vector2(0f, 176f), new Vector2(500f, 20f), Center, Center, Center);

            _modSettingsContent = MakeRect("SettingsContent", rect, Center, Center, Center,
                new Vector2(510f, 320f), new Vector2(0f, -6f));

            MakeActionButton(rect, "Reset", new Vector2(-110f, -196f), new Vector2(180f, 40f), ResetOpenModSettings);
            MakeActionButton(rect, "Close", new Vector2(110f, -196f), new Vector2(180f, 40f), CloseModSettings, "close");
            return panel;
        }

        public void OpenModSettings(string modId)
        {
            if (_modSettingsPanel == null || string.IsNullOrEmpty(modId))
            {
                return;
            }

            ModLoader loader = EnsureModLoader();
            IReadOnlyList<PFE.ModAPI.ModSettingDescriptor> schema = loader.GetSettingsSchema(modId);
            if (schema == null)
            {
                return;
            }

            _openSettingsModId = modId;
            PopulateModSettingsPanel(loader, modId, schema);
            SetCanvasGroupVisible(_modSettingsPanel, true);
        }

        public void CloseModSettings()
        {
            _openSettingsModId = null;
            SetCanvasGroupVisible(_modSettingsPanel, false);
        }

        void ResetOpenModSettings()
        {
            if (string.IsNullOrEmpty(_openSettingsModId))
            {
                return;
            }

            ModLoader loader = EnsureModLoader();
            IReadOnlyList<PFE.ModAPI.ModSettingDescriptor> schema = loader.GetSettingsSchema(_openSettingsModId);
            if (schema == null)
            {
                return;
            }

            for (int i = 0; i < schema.Count; i++)
            {
                PFE.ModAPI.ModSettingDescriptor descriptor = schema[i];
                if (descriptor == null || string.IsNullOrEmpty(descriptor.Key)) continue;
                loader.SetModSetting(_openSettingsModId, descriptor.Key, descriptor.DefaultValue ?? string.Empty);
            }

            PopulateModSettingsPanel(loader, _openSettingsModId, schema);
        }

        void PopulateModSettingsPanel(
            ModLoader loader,
            string modId,
            IReadOnlyList<PFE.ModAPI.ModSettingDescriptor> schema)
        {
            for (int i = _modSettingsContent.childCount - 1; i >= 0; i--)
            {
                GameObject child = _modSettingsContent.GetChild(i).gameObject;
                if (Application.isPlaying)
                    Destroy(child);
                else
                    DestroyImmediate(child);
            }
            _renderedModSettingRows = 0;

            PFE.ModAPI.ModManifest manifest = FindDiscoveredMod(loader, modId);
            string displayName = manifest != null && !string.IsNullOrEmpty(manifest.displayName)
                ? manifest.displayName
                : modId;
            _modSettingsTitle.text = $"{displayName} - Settings";
            _modSettingsHint.text = "Saved immediately; applies the next time a land is generated.";

            const float RowHeight = 40f;
            const int MaxRows = 8;
            int count = Math.Min(schema.Count, MaxRows);
            for (int i = 0; i < count; i++)
            {
                PFE.ModAPI.ModSettingDescriptor descriptor = schema[i];
                if (descriptor == null || string.IsNullOrEmpty(descriptor.Key)) continue;
                BuildModSettingRow(loader, modId, descriptor, -i * RowHeight);
                _renderedModSettingRows++;
            }
        }

        void BuildModSettingRow(
            ModLoader loader,
            string modId,
            PFE.ModAPI.ModSettingDescriptor descriptor,
            float topOffset)
        {
            RectTransform row = MakeRect($"Setting_{descriptor.Key}", _modSettingsContent,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(510f, 36f), new Vector2(0f, topOffset));

            string label = string.IsNullOrEmpty(descriptor.DisplayName) ? descriptor.Key : descriptor.DisplayName;
            MakeText("Label", row, label, 15, PanelText, TextAnchor.MiddleLeft,
                new Vector2(128f, 0f), new Vector2(240f, 32f),
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f));

            string current = loader.GetModSetting(modId, descriptor.Key) ?? descriptor.DefaultValue ?? string.Empty;

            switch (descriptor.Type)
            {
                case PFE.ModAPI.ModSettingType.Bool:
                    BuildBoolSettingControl(loader, modId, descriptor, row, current);
                    break;
                case PFE.ModAPI.ModSettingType.Int:
                case PFE.ModAPI.ModSettingType.Float:
                    BuildNumericSettingControl(loader, modId, descriptor, row, current);
                    break;
                case PFE.ModAPI.ModSettingType.Choice:
                    BuildChoiceSettingControl(loader, modId, descriptor, row, current);
                    break;
                default:
                    BuildStringSettingControl(loader, modId, descriptor, row, current);
                    break;
            }
        }

        void BuildBoolSettingControl(
            ModLoader loader, string modId, PFE.ModAPI.ModSettingDescriptor descriptor,
            RectTransform row, string current)
        {
            bool initial = ParseBoolSetting(current, descriptor.DefaultValue);

            RectTransform control = MakeRect("BoolControl", row,
                new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(24f, 24f), new Vector2(-176f, 0f));
            Toggle toggle = control.gameObject.AddComponent<Toggle>();
            toggle.transition = Selectable.Transition.None;

            Image off = MakeImage("Off", control, _sprites != null ? _sprites.checkboxOff : null, Color.white,
                Center, Center, Center, Vector2.zero, new Vector2(18f, 18f));
            Image on = MakeImage("On", control, _sprites != null ? _sprites.checkboxOn : null, Color.white,
                Center, Center, Center, Vector2.zero, new Vector2(18f, 18f));
            off.raycastTarget = true;
            on.enabled = initial;
            toggle.targetGraphic = off;
            toggle.graphic = on;
            toggle.SetIsOnWithoutNotify(initial);

            Text state = MakeText("State", row, initial ? "On" : "Off", 14, Hint, TextAnchor.MiddleLeft,
                new Vector2(-136f, 0f), new Vector2(60f, 24f),
                new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(0.5f, 0.5f));

            toggle.onValueChanged.AddListener(isOn =>
            {
                on.enabled = isOn;
                state.text = isOn ? "On" : "Off";
                loader.SetModSetting(modId, descriptor.Key, isOn ? "true" : "false");
            });
        }

        void BuildNumericSettingControl(
            ModLoader loader, string modId, PFE.ModAPI.ModSettingDescriptor descriptor,
            RectTransform row, string current)
        {
            bool isInt = descriptor.Type == PFE.ModAPI.ModSettingType.Int;
            InputField input = MakeInput(row, new Vector2(170f, 0f), new Vector2(120f, 30f),
                descriptor.DefaultValue ?? string.Empty, "ValueInput");
            input.contentType = isInt ? InputField.ContentType.IntegerNumber : InputField.ContentType.DecimalNumber;
            input.text = current;

            input.onEndEdit.AddListener(text =>
            {
                string committed;
                if (isInt)
                {
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    {
                        input.text = loader.GetModSetting(modId, descriptor.Key) ?? descriptor.DefaultValue ?? string.Empty;
                        return;
                    }
                    if (descriptor.MaxValue > descriptor.MinValue)
                    {
                        value = Mathf.Clamp(value, Mathf.RoundToInt(descriptor.MinValue), Mathf.RoundToInt(descriptor.MaxValue));
                    }
                    committed = value.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                    {
                        input.text = loader.GetModSetting(modId, descriptor.Key) ?? descriptor.DefaultValue ?? string.Empty;
                        return;
                    }
                    if (descriptor.MaxValue > descriptor.MinValue)
                    {
                        value = Mathf.Clamp(value, descriptor.MinValue, descriptor.MaxValue);
                    }
                    committed = value.ToString("0.###", CultureInfo.InvariantCulture);
                }

                input.text = committed;
                loader.SetModSetting(modId, descriptor.Key, committed);
            });
        }

        void BuildChoiceSettingControl(
            ModLoader loader, string modId, PFE.ModAPI.ModSettingDescriptor descriptor,
            RectTransform row, string current)
        {
            string[] options = descriptor.Options ?? Array.Empty<string>();
            if (options.Length == 0)
            {
                BuildStringSettingControl(loader, modId, descriptor, row, current);
                return;
            }

            string Normalize(string value) =>
                Array.Exists(options, o => string.Equals(o, value, StringComparison.OrdinalIgnoreCase))
                    ? value
                    : options[0];

            string selected = Normalize(string.IsNullOrEmpty(current) ? descriptor.DefaultValue : current);
            Text label = null;
            Button cycle = MakeActionButton(row, selected, new Vector2(170f, 0f), new Vector2(150f, 30f), () =>
            {
                string now = Normalize(loader.GetModSetting(modId, descriptor.Key) ?? descriptor.DefaultValue);
                int index = Array.FindIndex(options, o => string.Equals(o, now, StringComparison.OrdinalIgnoreCase));
                string next = options[(index + 1) % options.Length];
                loader.SetModSetting(modId, descriptor.Key, next);
                if (label != null) label.text = next;
            });
            label = cycle.GetComponentInChildren<Text>();
        }

        void BuildStringSettingControl(
            ModLoader loader, string modId, PFE.ModAPI.ModSettingDescriptor descriptor,
            RectTransform row, string current)
        {
            InputField input = MakeInput(row, new Vector2(170f, 0f), new Vector2(200f, 30f),
                descriptor.DefaultValue ?? string.Empty, "ValueInput");
            input.text = current;
            input.onEndEdit.AddListener(text => loader.SetModSetting(modId, descriptor.Key, text ?? string.Empty));
        }

        /// <summary>
        /// Reads a Bool setting for the checkbox. Delegates to <see cref="ModLoader.ParseBoolSetting"/>
        /// so the main menu and the in-game F2 Mods tab cannot disagree about what a stored value
        /// means — see that method for the format.
        /// </summary>
        static bool ParseBoolSetting(string value, string fallback)
            => ModLoader.ParseBoolSetting(value, fallback);

        static PFE.ModAPI.ModManifest FindDiscoveredMod(ModLoader loader, string modId)
        {
            IReadOnlyList<PFE.ModAPI.ModManifest> mods = loader.AllDiscoveredMods;
            for (int i = 0; i < mods.Count; i++)
            {
                if (string.Equals(mods[i].modId, modId, StringComparison.OrdinalIgnoreCase))
                {
                    return mods[i];
                }
            }
            return null;
        }

        CanvasGroup BuildAboutPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("AboutPanel", parent, new Vector2(824f, 610f));
            RectTransform rect = (RectTransform)panel.transform;
            MakeText("Title", rect, Gui("about", "Authors"), 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 250f), new Vector2(320f, 24f), Center, Center, Center);

            // Scrollable body matching `dialAbout.txt` + `dialAbout.scroll` (MainMenu.as:713-733).
            RectTransform viewport = MakeRect("AboutScrollViewport", rect, Center, Center, Center, new Vector2(680f, 420f), new Vector2(0f, 10f));
            Image viewportBg = viewport.gameObject.AddComponent<Image>();
            viewportBg.color = new Color(0f, 0f, 0f, 0.22f);
            viewport.gameObject.AddComponent<RectMask2D>();
            ScrollRect scrollRect = viewport.gameObject.AddComponent<ScrollRect>();
            scrollRect.horizontal = false;
            scrollRect.vertical = true;
            scrollRect.scrollSensitivity = 24f;

            RectTransform content = MakeRect("AboutScrollContent", viewport, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), Vector2.zero, Vector2.zero);
            VerticalLayoutGroup contentLayout = content.gameObject.AddComponent<VerticalLayoutGroup>();
            contentLayout.padding = new RectOffset(12, 12, 8, 12);
            contentLayout.childAlignment = TextAnchor.UpperLeft;
            contentLayout.spacing = 12f;
            contentLayout.childControlWidth = true;
            contentLayout.childControlHeight = true;
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = false;
            ContentSizeFitter contentFitter = content.gameObject.AddComponent<ContentSizeFitter>();
            contentFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            contentFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            scrollRect.content = content;
            scrollRect.viewport = viewport;

            Text bodyText = MakeText("Body", content, AboutBody(), 16, PanelText, TextAnchor.UpperLeft, Vector2.zero, Vector2.zero, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f));
            bodyText.raycastTarget = false;

            MakeHyperlinkRow("MusicLicenseLink", content, "Music CC-BY License", MusicLicenseUrl, 15, null, Vector2.zero);

            MakeActionButton(rect, "OK", new Vector2(0f, -244f), new Vector2(180f, 44f), () => _menuManager.ShowTitle());
            return panel;
        }

        /// <summary>
        /// The About body, assembled the way <c>MainMenu.as:717-723</c> assembles it: the
        /// <c>about</c> entry's <c>info</c> child, then the music heading and the <c>usedmusic</c> entry's
        /// <c>info</c> child.
        ///
        /// <para><b>This replaced a hardcoded English block that ended in a TODO.</b> The block had the
        /// same three names in it, which is why the gap was easy to miss — but it was English-only, it
        /// dropped the four contributors the pack lists, and it said "Music and license details … can be
        /// moved here later" on a shipped screen. The pack has carried the real text in every one of the
        /// nine languages all along.</para>
        ///
        /// <para><b><c>FlashTextStyle.Format</c> and not the raw string.</b> The pack writes the names in
        /// brackets — <c>[Empalu]</c> — which is the Oracle's <c>formatText</c> keyword syntax, and
        /// <c>[br]</c> for a line break, which Unity's <c>Text</c> does not understand. Formatting here
        /// keeps the two from leaking onto the screen as literal square brackets and the word "br".</para>
        /// </summary>
        string AboutBody()
        {
            PipTextTable table = PfeTextTableProvider.Shared;

            string authors = FormatBody(table.Text("g", "about", 1));
            string music = FormatBody(table.Text("g", "usedmusic", 1));
            string heading = Gui("usedmusic", "Music:");

            if (string.IsNullOrEmpty(authors) && string.IsNullOrEmpty(music)) return string.Empty;
            if (string.IsNullOrEmpty(music)) return authors;

            // MainMenu.as:103-106, 721 — `.music` stylesheet rule (#00FF99, 12px).
            return authors + "\n\n" + heading + "\n\n<color=#00FF99><size=13>" + music + "</size></color>";
        }

        /// <summary>
        /// One pack body as Unity rich text: <c>[br]</c> to a newline, then the Oracle's
        /// <c>formatText</c> bracket/spacing pass.
        /// </summary>
        static string FormatBody(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            return PfeTextFormatter.Format(text.Replace("[br]", "\n"), FlashStyleSheet.Hud, null, null);
        }

        CanvasGroup BuildConnectPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("ConnectPanel", parent, new Vector2(760f, 470f));
            RectTransform rect = (RectTransform)panel.transform;
            MakeText("Title", rect, "LAN multiplayer", 20, Accent, TextAnchor.MiddleCenter,
                new Vector2(0f, 200f), new Vector2(320f, 24f), Center, Center, Center);

            RectTransform modes = MakeRect("ModeRoot", rect, Center, Center, Center,
                new Vector2(300f, 64f), new Vector2(0f, 130f));
            ToggleGroup modeGroup = modes.gameObject.AddComponent<ToggleGroup>();
            MakeConnectModeToggle(modes, modeGroup, "Host a LAN game", PfeNetLaunchRole.Host,
                new Vector2(0f, 14f), _connectRole == PfeNetLaunchRole.Host);
            MakeConnectModeToggle(modes, modeGroup, "Join a LAN game", PfeNetLaunchRole.Client,
                new Vector2(0f, -20f), _connectRole == PfeNetLaunchRole.Client);

            MakeText("AddressLabel", rect, "Host address (Join only)", 16, PanelText,
                TextAnchor.MiddleCenter, new Vector2(0f, 66f), new Vector2(300f, 22f),
                Center, Center, Center);
            _connectAddressInput = MakeInput(rect, new Vector2(0f, 32f), new Vector2(300f, 32f),
                "localhost", "AddressInput");
            _connectAddressInput.text = PfeNetLaunchRules.LoopbackAddress;

            MakeText("PortLabel", rect, "UDP port (same on both machines)", 16, PanelText,
                TextAnchor.MiddleCenter, new Vector2(0f, -6f), new Vector2(340f, 22f),
                Center, Center, Center);
            _connectPortInput = MakeInput(rect, new Vector2(0f, -40f), new Vector2(160f, 32f),
                "7770", "PortInput");
            _connectPortInput.text = PfeNetLaunchRules.DefaultPort.ToString(CultureInfo.InvariantCulture);

            // Who joins as. Hosting defaults to Blackjack and joining to Glory, so a two-machine test
            // starts with two distinguishable bodies — white coat on the authoritative side, grey on
            // the other — without anybody touching this control.
            MakeText("CharacterCaption", rect, "Character", 15, PanelText, TextAnchor.MiddleCenter,
                new Vector2(268f, 78f), new Vector2(180f, 20f), Center, Center, Center);
            _connectCharacterText = MakeText("CharacterName", rect, string.Empty, 16, Accent,
                TextAnchor.MiddleCenter, new Vector2(268f, 50f), new Vector2(180f, 26f),
                Center, Center, Center);
            MakeActionButton(rect, "Change", new Vector2(268f, 14f), new Vector2(150f, 28f),
                () => _menuManager.ShowCharacter());

            MakeText("Hint", rect,
                "Host binds 0.0.0.0 on this port. Join needs the host's LAN IPv4 (e.g. 192.168.1.23).\n" +
                "Both machines need the same build and UDP reachable on this port.\n" +
                "The host's run rules and land apply to both machines. A downed teammate revives on E " +
                "for 10 s; with 'We live once' a revive leaves a Debt, and a second downing is final.",
                15, PanelText, TextAnchor.UpperLeft, new Vector2(0f, -100f), new Vector2(660f, 80f),
                Center, Center, Center);

            _connectStatusText = MakeText("Status", rect, string.Empty, 15, Version,
                TextAnchor.MiddleCenter, new Vector2(0f, -162f), new Vector2(660f, 24f),
                Center, Center, Center);

            MakeActionButton(rect, "Cancel", new Vector2(-104f, -204f), new Vector2(168f, 44f),
                () =>
                {
                    PfeNetLaunchData.ClearPending();
                    _connectStatusText.text = string.Empty;
                    _menuManager.ShowTitle();
                }, "cancel");
            MakeActionButton(rect, "Start", new Vector2(104f, -204f), new Vector2(168f, 44f),
                OnConnectStartPressed);
            return panel;
        }

        CanvasGroup BuildCharacterPanel(RectTransform parent)
        {
            CanvasGroup panel = MakePanel("CharacterPanel", parent, new Vector2(760f, 520f));
            RectTransform rect = (RectTransform)panel.transform;

            MakeText("Title", rect, "Choose character", 20, Accent, TextAnchor.MiddleCenter,
                new Vector2(0f, 228f), new Vector2(420f, 24f), Center, Center, Center);

            CharacterPreset[] presets = CharacterRoster.All;
            float y = 150f;
            for (int i = 0; i < presets.Length; i++)
            {
                MakeCharacterRow(rect, presets[i].Id, presets[i].DisplayName, presets[i].Summary, y);
                y -= 78f;
            }

            MakeCharacterRow(rect, CharacterRoster.CustomId, "Custom character",
                "Type a name and design a body; starts at level 1 with an empty bag.", y);

            _characterHintText = MakeText("Hint", rect, string.Empty, 14, Version,
                TextAnchor.MiddleCenter, new Vector2(0f, -186f), new Vector2(680f, 40f),
                Center, Center, Center);

            MakeActionButton(rect, "Back", new Vector2(0f, -222f), new Vector2(180f, 44f),
                () => _menuManager.Back());
            return panel;
        }

        void MakeCharacterRow(RectTransform parent, string id, string name, string summary, float y)
        {
            RectTransform row = MakeRect(
                "Row_" + (string.IsNullOrEmpty(id) ? "custom" : id),
                parent, Center, Center, Center, new Vector2(620f, 64f), new Vector2(0f, y));

            Image background = row.gameObject.AddComponent<Image>();
            background.color = new Color(0f, 0f, 0f, 0.45f);

            Button button = row.gameObject.AddComponent<Button>();
            button.targetGraphic = background;
            ColorBlock colors = button.colors;
            colors.normalColor = new Color(1f, 1f, 1f, 0.92f);
            colors.highlightedColor = Color.white;
            colors.pressedColor = new Color(0.9f, 0.9f, 0.9f, 1f);
            colors.fadeDuration = 0.08f;
            button.colors = colors;

            // Left-anchored, not centred: a centred 560-wide label on a 620-wide row would start
            // outside the panel at x = -286 - 280.
            Text nameText = MakeText("Name", row, name, 18, Accent, TextAnchor.MiddleLeft,
                new Vector2(22f, 12f), new Vector2(560f, 24f),
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f));
            Text summaryText = MakeText("Summary", row, summary, 14, PanelText, TextAnchor.MiddleLeft,
                new Vector2(22f, -13f), new Vector2(576f, 20f),
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f));

            string captured = id;
            button.onClick.AddListener(() =>
            {
                // A click is an explicit choice: from here on the Connect screen stops substituting a
                // role default, including when the choice was "Custom".
                _characterChoiceMade = true;
                SelectCharacter(captured);
            });

            _characterRows.Add(new CharacterRowView
            {
                Id = id,
                Background = background,
                Name = nameText,
                Summary = summaryText,
            });
        }

        /// <summary>
        /// Make <paramref name="id"/> the character this session will use. A preset brings its name and
        /// body with it; Custom keeps whatever the New game screen already holds.
        /// </summary>
        void SelectCharacter(string id)
        {
            CharacterPreset preset = CharacterRoster.TryGet(id);
            _settings.characterId = preset != null ? preset.Id : CharacterRoster.CustomId;

            if (preset != null)
            {
                _settings.playerName = preset.DisplayName;
                _settings.appearance = preset.Appearance.Clone();
                if (_nameInput != null)
                {
                    // Fires the field's own listener, which re-trims and stores the same name — the
                    // assignment is for the visible text, not for the value.
                    _nameInput.text = preset.DisplayName;
                }
            }

            RefreshCharacterSelection();
        }

        /// <summary>
        /// Push the current selection into every control that shows it. Called on selection and on every
        /// screen change, so a pick made in one panel cannot leave the other printing a stale name.
        /// </summary>
        void RefreshCharacterSelection()
        {
            CharacterPreset preset = CharacterRoster.TryGet(_settings.characterId);
            bool custom = preset == null;

            // A preset owns the name and the body, so the two editors that would desync it are locked.
            if (_nameInput != null) _nameInput.interactable = custom;
            if (_customizeButton != null) _customizeButton.interactable = custom;

            _newGamePreviewPresenter?.SetAppearance(_settings.appearance);
            _customizationPreviewPresenter?.SetAppearance(_settings.appearance);

            if (_newGameCharacterText != null)
            {
                _newGameCharacterText.text = custom
                    ? "Character\nCustom"
                    : "Character\n" + preset.DisplayName + " · " + preset.Summary;
            }

            if (_connectCharacterText != null)
            {
                _connectCharacterText.text = CharacterRoster.LabelFor(_settings.characterId);
            }

            for (int i = 0; i < _characterRows.Count; i++)
            {
                CharacterRowView row = _characterRows[i];
                bool selected = string.Equals(row.Id, _settings.characterId, StringComparison.Ordinal);

                if (row.Background != null)
                {
                    row.Background.color = selected
                        ? new Color(0.05f, 0.42f, 0.32f, 0.95f)
                        : new Color(0f, 0f, 0f, 0.45f);
                }

                if (row.Name != null)
                {
                    row.Name.color = selected ? Color.white : Accent;
                }
            }

            if (_characterHintText != null)
            {
                _characterHintText.text = custom
                    ? "Custom: type a name on the New game screen and design the body. Starts at level 1."
                    : "A preset fixes the name, body, level, skills and kit. Choose Custom to design your own.";
            }

            RefreshSummary();
        }

        /// <summary>
        /// Default the selection by role, unless the player has already picked one.
        ///
        /// <para>Host Blackjack, client Glory. Only a default: flipping the role back and forth keeps an
        /// explicit pick, because a test that cannot run host=Glory cannot tell a role mix-up from a
        /// preset mix-up.</para>
        /// </summary>
        void ApplyRoleDefaultCharacter(PfeNetLaunchRole role)
        {
            if (_characterChoiceMade)
            {
                return;
            }

            CharacterPreset preset = CharacterRoster.DefaultFor(role);
            if (preset != null)
            {
                SelectCharacter(preset.Id);
            }
        }

        /// <summary>
        /// The network role this process was launched as, or <see cref="PfeNetLaunchRole.Off"/> when
        /// it was not launched as a peer at all.
        ///
        /// <para><b>Why the flags are repeated as literals.</b> <c>PFE.View.asmdef</c> cannot
        /// reference the net assembly that owns <c>PfeReplicationCodec.HostArg</c>/<c>ClientArg</c> —
        /// the dependency runs the other way, which is why the net layer publishes
        /// <c>MapBridge.IsClientMultiplayer</c> into this assembly rather than this assembly asking
        /// it. So the two names are duplicated here, and
        /// <c>CharacterSelectionWiringLintTests.AutostartRole_MatchesTheNetAssembliesOwnFlags</c>
        /// pins them equal to those constants; a duplicated literal with no pin is how a harness
        /// silently stops matching its own launch flags.</para>
        /// </summary>
        static PfeNetLaunchRole AutostartRole(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-pfe-net-client", StringComparison.OrdinalIgnoreCase))
                {
                    return PfeNetLaunchRole.Client;
                }
                if (string.Equals(args[i], "-pfe-net-host", StringComparison.OrdinalIgnoreCase))
                {
                    return PfeNetLaunchRole.Host;
                }
            }

            return PfeNetLaunchRole.Off;
        }

        void MakeConnectModeToggle(RectTransform parent, ToggleGroup group, string label,
            PfeNetLaunchRole role, Vector2 anchoredPosition, bool isOn)
        {
            RectTransform row = MakeRect(role + "Mode", parent, Center, Center, Center,
                new Vector2(280f, 30f), anchoredPosition);
            Toggle toggle = row.gameObject.AddComponent<Toggle>();
            toggle.group = group;
            toggle.transition = Selectable.Transition.None;
            toggle.isOn = isOn;   // set before the listener, so the default role is not re-applied

            Image off = MakeImage("Off", row, _sprites.checkboxOff, Color.white, Center, Center, Center,
                new Vector2(-128f, 0f), new Vector2(14f, 14f));
            Image on = MakeImage("On", row, _sprites.checkboxOn, Color.white, Center, Center, Center,
                new Vector2(-128f, 0f), new Vector2(14f, 14f));
            off.raycastTarget = true;
            on.enabled = toggle.isOn;
            toggle.targetGraphic = off;
            toggle.graphic = on;

            Text text = MakeText("Label", row, label, 16, isOn ? Accent : PanelText,
                TextAnchor.MiddleLeft, Vector2.zero, new Vector2(250f, 22f), Center, Center, Center);
            toggle.onValueChanged.AddListener(value =>
            {
                on.enabled = value;
                text.color = value ? Accent : PanelText;
                if (value)
                {
                    _connectRole = role;
                    ApplyRoleDefaultCharacter(role);
                }
            });
        }

        void OnConnectStartPressed()
        {
            int port;
            if (!int.TryParse(_connectPortInput?.text, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out port))
            {
                port = 0;   // outside 1..65535: the rules refuse it with a named error
            }

            // PFE.View.asmdef cannot reference the Assembly-CSharp adapter, so this static bridge is
            // the whole handoff. It MUST be written before the scene transition: the session watcher
            // consumes it once, and a request stored afterwards would have no reader.
            if (!PfeNetLaunchData.TryRequest(_connectRole, _connectAddressInput?.text, port))
            {
                _connectStatusText.text = "Cannot start: " + PfeNetLaunchData.LastError;
                return;
            }

            // A LAN start is still an ordinary new-game boot; the game scene needs its settings.
            NewGameSettings pending = _settings.Clone();
            pending.playerName = string.IsNullOrWhiteSpace(_settings.playerName)
                ? "Littlepip" : _settings.playerName.Trim();
            GameBootData.SetPendingNewGame(pending);

            _connectStatusText.text = "Starting " + _connectRole + " on port " + port + "...";
            SceneLoader.LoadSceneAsync(SampleSceneName, useFade: true, fadeDuration: 0.22f).Forget();
        }

        void OnContinuePressed()
        {
            // Continue means "resume where I was", so it goes straight into the newest save instead of
            // opening a list. It used to open the Load panel, which made the two buttons identical and
            // left the player one extra click from what they asked for.
            List<SaveMetadata> saves = SaveManager.Instance.GetAllSaves();
            if (saves.Count == 0)
            {
                // Nothing to continue: fall through to New game rather than opening an empty list.
                _menuManager.ShowNewGame();
                return;
            }

            // `GetAllSaves` already sorts newest-first, so the head is the most recent save. It is
            // chosen by timestamp rather than by trusting that order, so a change there cannot make
            // Continue open a random slot.
            SaveMetadata newest = saves[0];
            for (int i = 1; i < saves.Count; i++)
            {
                if (saves[i].timestamp > newest.timestamp)
                {
                    newest = saves[i];
                }
            }

            StartLoad(newest);
        }

        void OnLoadPressed()
        {
            if (_loadHostToggle != null)
            {
                _loadHostToggle.SetIsOnWithoutNotify(false);
                _loadHostToggle.onValueChanged.Invoke(false);
            }
            PopulateLoadPanel();
            _menuManager.ShowLoadGame();
        }

        /// <summary>
        /// Hand a chosen save to the game scene and go there.
        ///
        /// <para><b>This is the whole load boot flow.</b> The menu cannot load anything itself — it has
        /// no world, no player and no <c>SaveManager</c> host worth speaking of — so all it can do is
        /// record the choice and change scene. <c>GameBootData.SetPendingLoad</c> is that record, and
        /// <c>GameManager.Start</c> is its only reader: it builds the world, wires <c>SaveManager</c>,
        /// and then calls <c>LoadGame</c> for the pending slot. Mirrors <see cref="OnStartPressed"/>
        /// exactly, which is the point — a load and a new game differ only in what is written into
        /// the hand-off.</para>
        /// </summary>
        void StartLoad(SaveMetadata save)
        {
            if (save == null || string.IsNullOrEmpty(save.saveId))
            {
                Debug.LogWarning("[MainMenu] A load was requested for a save with no id; ignoring it.");
                return;
            }

            StartLoad(save.saveId, save.landId);
        }

        void StartLoad(string saveId, string landId)
        {
            if (string.IsNullOrEmpty(saveId))
            {
                Debug.LogWarning("[MainMenu] A load was requested with an empty save id; ignoring it.");
                return;
            }

            // A load is not a LAN start. A request left over from a Connect attempt that failed would
            // otherwise be consumed by the session watcher and turn this into a host/client boot.
            PfeNetLaunchData.ClearPending();

            // A load must not inherit the new-game draft either: `MapBridge.SpawnPlayer` seeds the
            // character from it, and the save's own identity is applied later on top. Clearing it here
            // is belt-and-braces — `SaveManager.LoadGame` clears it again before restoring — because
            // the player would otherwise be named after an abandoned draft for one spawn.
            GameBootData.ClearPendingNewGame();
            GameBootData.SetPendingLoad(saveId, landId);

            SceneLoader.LoadSceneAsync(SampleSceneName, useFade: true, fadeDuration: 0.22f).Forget();
        }

        /// <summary>
        /// Start a hosted LAN session that opens an existing save instead of a fresh New Game.
        /// The launch request is written before the scene transition, exactly like
        /// <see cref="OnConnectStartPressed"/>; only the boot hand-off differs (pending load rather
        /// than pending new game).
        /// </summary>
        void StartLoadAsHost(string saveId, string landId)
        {
            if (string.IsNullOrEmpty(saveId))
            {
                Debug.LogWarning("[MainMenu] A hosted load was requested for a save with no id; ignoring it.");
                return;
            }

            int port = PfeNetLaunchRules.DefaultPort;
            if (_connectPortInput != null
                && int.TryParse(_connectPortInput.text, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int parsedPort)
                && PfeNetLaunchRules.IsValidPort(parsedPort))
            {
                port = parsedPort;
            }

            if (!PfeNetLaunchData.TryRequest(PfeNetLaunchRole.Host, null, port))
            {
                if (_loadStatusText != null)
                {
                    _loadStatusText.text = "Cannot host: " + PfeNetLaunchData.LastError;
                }
                return;
            }

            GameBootData.ClearPendingNewGame();
            GameBootData.SetPendingLoad(saveId, landId);
            if (_loadStatusText != null)
            {
                _loadStatusText.text = "Hosting save on LAN port " + port + "...";
            }
            SceneLoader.LoadSceneAsync(SampleSceneName, useFade: true, fadeDuration: 0.22f).Forget();
        }

        void PopulateLoadPanel()
        {
            if (_loadListContainer == null)
            {
                return;
            }

            for (int i = _loadListContainer.childCount - 1; i >= 0; i--)
            {
                GameObject child = _loadListContainer.GetChild(i).gameObject;
                if (Application.isPlaying)
                    Destroy(child);
                else
                    DestroyImmediate(child);
            }
            _loadCards.Clear();

            List<SaveMetadata> saves = SaveManager.Instance.GetAllSaves();
            if (saves.Count == 0)
            {
                _loadListContainer.sizeDelta = new Vector2(0f, 60f);
                if (_loadText != null)
                {
                    _loadText.text = "No saves were found.";
                    _loadText.gameObject.SetActive(true);
                }
                return;
            }

            // Which card Continue would open, so it can be marked. Without this two saves of the same
            // run look identical on screen and the player has to guess what Continue will do.
            long newestTimestamp = saves[0].timestamp;
            for (int i = 1; i < saves.Count; i++)
            {
                if (saves[i].timestamp > newestTimestamp) newestTimestamp = saves[i].timestamp;
            }

            const float CardHeight = 64f;
            const float CardSpacing = 6f;
            _loadListContainer.sizeDelta = new Vector2(0f, saves.Count * (CardHeight + CardSpacing));

            for (int i = 0; i < saves.Count; i++)
            {
                float topOffset = -i * (CardHeight + CardSpacing);
                _loadCards.Add(MakeSaveCard(_loadListContainer, saves[i],
                    saves[i].timestamp == newestTimestamp, topOffset, CardHeight));
            }

            if (_loadText != null)
            {
                _loadText.text = string.Empty;
                _loadText.gameObject.SetActive(false);
            }
        }

        /// <summary>
        /// One clickable save slot. The whole card is the button, so the hit area matches what the
        /// player sees rather than a small label inside it.
        /// </summary>
        SaveSlotCardView MakeSaveCard(RectTransform parent, SaveMetadata save, bool isNewest,
                                       float topOffset, float height)
        {
            string saveId = save != null && !string.IsNullOrEmpty(save.saveId) ? save.saveId : "unknown";

            RectTransform cardRect = MakeRect($"SaveCard_{saveId}", parent,
                new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(640f, height), new Vector2(0f, topOffset));

            Image bg = cardRect.gameObject.AddComponent<Image>();
            bg.sprite = _sprites != null ? _sprites.difficultyOff : null;
            // The newest card is the one Continue opens, so it is the one that reads as selected.
            bg.color = isNewest ? new Color(1f, 1f, 1f, 0.42f) : new Color(1f, 1f, 1f, 0.22f);

            Button button = cardRect.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = bg;

            // Captured by value: the loop reuses its own `save`, and a closure over a later loop's
            // variable would make every card open whichever save was last rendered.
            string clickSaveId = saveId;
            string clickLandId = save != null ? save.landId : null;
            button.onClick.AddListener(() =>
            {
                if (_loadHostToggle != null && _loadHostToggle.isOn)
                {
                    StartLoadAsHost(clickSaveId, clickLandId);
                }
                else
                {
                    StartLoad(clickSaveId, clickLandId);
                }
            });

            string playerName = save != null && !string.IsNullOrEmpty(save.playerName)
                ? save.playerName
                : "Unknown wanderer";
            string land = save != null && !string.IsNullOrEmpty(save.landId) ? save.landId : "unknown land";
            string header = isNewest ? $"{playerName}  —  {land}   (most recent)" : $"{playerName}  —  {land}";

            Text headerText = MakeText("Header", cardRect, header, 17, Accent, TextAnchor.MiddleLeft,
                new Vector2(14f, 12f), new Vector2(600f, 22f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f));

            string played = FormatPlayTime(save != null ? save.playTime : 0);

            // The two labels the Oracle's own slot row carries (PipPageOpt.as:132-133): the save date
            // under `saved`, the accumulated time under `tgame`. Both are translated in all nine packs,
            // and they are the only words on this card that a translator can supply — the rest is data.
            string savedLabel = Pip("saved", "Saved");
            string timeLabel = Pip("tgame", "Playing time");

            string detail = save != null
                ? $"{savedLabel}: {save.GetDateTime():yyyy-MM-dd HH:mm}   |   {timeLabel}: {played}   |   {save.GetFileSizeString()}   |   rooms {save.roomCount}"
                : "unreadable save";
            Text detailText = MakeText("Detail", cardRect, detail, 13, PanelText, TextAnchor.MiddleLeft,
                new Vector2(14f, -12f), new Vector2(600f, 20f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f));

            return new SaveSlotCardView
            {
                SaveId = saveId,
                Button = button,
                HeaderText = headerText,
                DetailText = detailText,
            };
        }

        /// <summary>Seconds as <c>h:mm</c> (or <c>m:ss</c> under an hour). 0 means "not recorded" — a
        /// save written before playtime was tracked.</summary>
        static string FormatPlayTime(int seconds)
        {
            if (seconds <= 0) return "not recorded";

            int hours = seconds / 3600;
            int minutes = (seconds % 3600) / 60;
            if (hours > 0) return $"{hours}h {minutes:00}m";

            int secs = seconds % 60;
            return $"{minutes}m {secs:00}s";
        }

        void OnModsPressed()
        {
            PopulateModsPanel();
            _menuManager.ShowMods();
        }

        void OnStartPressed()
        {
            // An ordinary single-player start must not inherit a LAN request whose scene load failed.
            PfeNetLaunchData.ClearPending();
            NewGameSettings pending = _settings.Clone();
            pending.playerName = string.IsNullOrWhiteSpace(_nameInput?.text) ? "Littlepip" : _nameInput.text.Trim();
            GameBootData.SetPendingNewGame(pending);
            SceneLoader.LoadSceneAsync(SampleSceneName, useFade: true, fadeDuration: 0.22f).Forget();
        }

        ModLoader EnsureModLoader()
        {
            _modLoader ??= new ModLoader();
            return _modLoader;
        }

        ContentRegistry EnsureModContentRegistry()
        {
            _modContentRegistry ??= new ContentRegistry();
            return _modContentRegistry;
        }

        CampaignCatalog EnsureModCampaignCatalog()
        {
            if (_modCampaignCatalog == null)
            {
                _modCampaignCatalog = Resources.Load<CampaignCatalog>("CampaignCatalog");
            }

            return _modCampaignCatalog;
        }

        public void RefreshModsPanel()
        {
            PopulateModsPanel();
        }

        public void ApplyModChanges()
        {
            ModLoader loader = EnsureModLoader();
            loader.SaveConfig();

            ContentRegistry registry = EnsureModContentRegistry();
            List<PFE.ModAPI.IContentSource> sources = loader.BuildSourceList();
            registry.Initialize(sources);

            CampaignCatalog catalog = EnsureModCampaignCatalog();
            if (catalog != null)
            {
                var modLands = new List<LandDefinition>();
                foreach (LandDefinition land in registry.GetAll<LandDefinition>(PFE.ModAPI.ContentType.Campaign))
                {
                    if (land == null || string.IsNullOrEmpty(land.landId)) continue;
                    string sourceMod = registry.GetSourceMod(PFE.ModAPI.ContentType.Campaign, land.landId);
                    if (!string.Equals(sourceMod, "pfe.base", StringComparison.OrdinalIgnoreCase))
                    {
                        modLands.Add(land);
                    }
                }

                catalog.SetModLands(modLands);
            }

            if (_modsStatusText != null)
            {
                int enabledMods = Math.Max(0, sources.Count - 1);
                _modsStatusText.text = $"Applied mod settings ({enabledMods} active source(s)).";
            }

            PopulateModsPanel();
        }

        void PopulateModsPanel()
        {
            if (_modsText == null && _modsListContainer == null)
            {
                return;
            }

            ModLoader loader = EnsureModLoader();
            List<PFE.ModAPI.ModManifest> mods = loader.DiscoverMods();

            int enabledCount = 0;
            for (int i = 0; i < mods.Count; i++)
            {
                if (mods[i].isEnabled) enabledCount++;
            }

            if (_modsText != null)
            {
                _modsText.text = $"Mods folder: {loader.ModsRoot}\nDiscovered: {mods.Count} ({enabledCount} enabled)";
            }

            if (_modsListContainer == null)
            {
                return;
            }

            for (int i = _modsListContainer.childCount - 1; i >= 0; i--)
            {
                GameObject child = _modsListContainer.GetChild(i).gameObject;
                if (Application.isPlaying)
                    Destroy(child);
                else
                    DestroyImmediate(child);
            }
            _modRows.Clear();

            if (mods.Count == 0)
            {
                _modsListContainer.sizeDelta = new Vector2(0f, 60f);
                MakeText("EmptyModsNotice", _modsListContainer, "No mods discovered.", 16, PanelText, TextAnchor.MiddleCenter,
                    new Vector2(0f, -24f), new Vector2(680f, 32f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f));
            }
            else
            {
                const float RowHeight = 76f;
                const float RowSpacing = 6f;
                float totalHeight = mods.Count * (RowHeight + RowSpacing);
                _modsListContainer.sizeDelta = new Vector2(0f, totalHeight);

                for (int i = 0; i < mods.Count; i++)
                {
                    PFE.ModAPI.ModManifest mod = mods[i];
                    float topOffset = -i * (RowHeight + RowSpacing);
                    _modRows.Add(MakeModRow(_modsListContainer, mod, topOffset, RowHeight));
                }
            }

            if (_modsStatusText != null && loader.ValidationLog.Count > 0)
            {
                _modsStatusText.text = string.Join(" | ", loader.ValidationLog);
            }
        }

        ModRowView MakeModRow(RectTransform parent, PFE.ModAPI.ModManifest mod, float topOffset, float height)
        {
            string modId = mod.modId ?? "unknown";
            RectTransform rowRect = MakeRect($"ModRow_{modId}", parent, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0.5f, 1f), new Vector2(700f, height), new Vector2(0f, topOffset));
            Image bg = rowRect.gameObject.AddComponent<Image>();
            bg.sprite = _sprites != null ? _sprites.difficultyOff : null;
            bg.color = new Color(1f, 1f, 1f, 0.25f);

            Toggle toggle = rowRect.gameObject.AddComponent<Toggle>();
            toggle.transition = Selectable.Transition.None;
            toggle.SetIsOnWithoutNotify(mod.isEnabled);

            Image off = MakeImage("Off", rowRect, _sprites != null ? _sprites.checkboxOff : null, Color.white,
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(24f, 0f), new Vector2(18f, 18f));
            Image on = MakeImage("On", rowRect, _sprites != null ? _sprites.checkboxOn : null, Color.white,
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(24f, 0f), new Vector2(18f, 18f));
            off.raycastTarget = true;
            on.enabled = mod.isEnabled;
            toggle.targetGraphic = off;
            toggle.graphic = on;

            string badge = mod.isCodeMod ? "[Code]" : "[Asset]";
            string displayName = string.IsNullOrEmpty(mod.displayName) ? modId : mod.displayName;
            string author = string.IsNullOrEmpty(mod.author) ? "Unknown" : mod.author;
            string version = string.IsNullOrEmpty(mod.version) ? "0.0.0" : mod.version;
            string description = string.IsNullOrEmpty(mod.description) ? modId : mod.description;

            Text badgeText = MakeText("Badge", rowRect, badge, 14, Version, TextAnchor.MiddleLeft,
                new Vector2(82f, 18f), new Vector2(76f, 22f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f));
            bool hasSettings = EnsureModLoader().HasModSettings(modId);
            Text headerText = MakeText("Header", rowRect,
                $"{displayName} v{version}  |  {author}  |  Order: {mod.loadOrder}",
                15, mod.isEnabled ? Accent : PanelText, TextAnchor.MiddleLeft,
                new Vector2(368f, 18f), new Vector2(440f, 24f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f));
            Text descText = MakeText("Description", rowRect, description, 13, PanelText, TextAnchor.UpperLeft,
                new Vector2(368f, -14f), new Vector2(636f, 34f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f));

            Button settingsButton = null;
            if (hasSettings)
            {
                string capturedModId = modId;
                settingsButton = MakeButton(rowRect, "Settings", new Vector2(-56f, 18f), new Vector2(96f, 28f), 14,
                    _sprites != null ? _sprites.actionButton : null, () => OpenModSettings(capturedModId),
                    new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(0.5f, 0.5f),
                    TextAnchor.MiddleCenter, Vector2.zero, Center, Center, Center);
            }

            toggle.onValueChanged.AddListener(isOn =>
            {
                on.enabled = isOn;
                headerText.color = isOn ? Accent : PanelText;
                EnsureModLoader().SetModEnabled(modId, isOn);
            });

            return new ModRowView
            {
                Manifest = mod,
                Toggle = toggle,
                BadgeText = badgeText,
                HeaderText = headerText,
                DescriptionText = descText,
                SettingsButton = settingsButton
            };
        }

        void RefreshSummary()
        {
            if (_summaryText == null)
            {
                return;
            }

            string playerName = string.IsNullOrWhiteSpace(_settings.playerName) ? "Littlepip" : _settings.playerName;
            string flags = BuildSelectedRulesSummary();

            _summaryText.text = $"Player: {playerName}\nDifficulty: {DifficultyLabel(_settings.difficulty)}\n{flags}";
        }

        CharacterQuadPreviewPresenter BuildCharacterPreview(RectTransform parent, CharacterAppearance appearance, int previewLayer)
        {
            if (_characterDefinition == null || _characterStyle == null)
            {
                MakeText("PreviewMissing", parent, "Character preview unavailable.", 15, PanelText, TextAnchor.MiddleCenter, Vector2.zero, new Vector2(160f, 80f), Center, Center, Center);
                return null;
            }

            RawImage raw = parent.gameObject.AddComponent<RawImage>();
            CharacterQuadPreviewPresenter presenter = parent.gameObject.AddComponent<CharacterQuadPreviewPresenter>();
            presenter.Initialize(raw, _characterDefinition, _characterStyle, appearance, CharacterVisualContext.Default, "stay", 0, previewLayer);
            return presenter;
        }

        CanvasGroup BuildCustomizationPanel(RectTransform parent)
        {
            RectTransform rect = MakeRect("CustomizationPanel", parent, Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            CanvasGroup group = rect.gameObject.AddComponent<CanvasGroup>();

            MakeText("Title", rect, Gui("butvid", "Customize appearance"), 20, Accent, TextAnchor.MiddleCenter, new Vector2(0f, 250f), new Vector2(360f, 24f), Center, Center, Center);

            RectTransform preview = MakeRect("Preview", rect, Center, Center, Center, new Vector2(260f, 280f), new Vector2(-185f, 58f));
            MakeImage("PreviewBacking", preview, null, new Color(0f, 0f, 0f, 0.34f), Vector2.zero, Vector2.one, Center, Vector2.zero, Vector2.zero);
            _customizationPreviewPresenter = BuildCharacterPreview(preview, _settings.appearance, 29);
            _customizationPreviewPresenter?.SetActive(false);

            RectTransform rowsRoot = MakeRect("ChannelRows", rect, Center, Center, Center, new Vector2(340f, 220f), new Vector2(145f, 88f));
            _customizationRows.Clear();
            float rowY = 82f;
            for (int i = 0; i < CharacterAppearance.ColorChannelCount; i++)
            {
                TintCategory channel = (TintCategory)i;
                _customizationRows.Add(MakeCustomizationChannelRow(rowsRoot, channel, new Vector2(0f, rowY)));
                rowY -= 44f;
            }

            RectTransform slidersRoot = MakeRect("Sliders", rect, Center, Center, Center, new Vector2(360f, 132f), new Vector2(145f, -92f));
            _redSlider = MakeCustomizationSlider(slidersRoot, "R", new Vector2(0f, 36f), out _redValueText);
            _greenSlider = MakeCustomizationSlider(slidersRoot, "G", new Vector2(0f, 0f), out _greenValueText);
            _blueSlider = MakeCustomizationSlider(slidersRoot, "B", new Vector2(0f, -36f), out _blueValueText);

            _redSlider.onValueChanged.AddListener(_ => HandleCustomizationSliderChanged());
            _greenSlider.onValueChanged.AddListener(_ => HandleCustomizationSliderChanged());
            _blueSlider.onValueChanged.AddListener(_ => HandleCustomizationSliderChanged());

            _customizationHintText = MakeText(
                "Hint",
                rect,
                string.Empty,
                15,
                PanelText,
                TextAnchor.UpperCenter,
                new Vector2(0f, -202f),
                new Vector2(620f, 64f),
                Center,
                Center,
                Center);

            MakeActionButton(rect, "Default", new Vector2(-176f, -286f), new Vector2(156f, 44f), ResetCustomizationToDefaults);
            MakeActionButton(rect, "Cancel", new Vector2(0f, -286f), new Vector2(156f, 44f), () => CloseCustomizationPanel(false), "cancel");
            MakeActionButton(rect, "OK", new Vector2(176f, -286f), new Vector2(156f, 44f), () => CloseCustomizationPanel(true));

            return group;
        }

        CustomizationChannelRow MakeCustomizationChannelRow(RectTransform parent, TintCategory channel, Vector2 anchoredPosition)
        {
            RectTransform rect = MakeRect(channel + "Row", parent, Center, Center, Center, new Vector2(320f, 36f), anchoredPosition);
            Image background = rect.gameObject.AddComponent<Image>();
            background.sprite = _sprites.difficultyOff;
            background.type = Image.Type.Sliced;

            Button button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = background;
            button.transition = Selectable.Transition.ColorTint;
            button.onClick.AddListener(() => SelectCustomizationChannel(channel));

            Image swatch = MakeImage("Swatch", rect, null, Color.white, Center, Center, Center, new Vector2(-132f, 0f), new Vector2(24f, 20f));
            swatch.raycastTarget = false;

            Text label = MakeText("Label", rect, CharacterAppearance.GetChannelName((int)channel), 15, PanelText, TextAnchor.MiddleLeft, new Vector2(-20f, 0f), new Vector2(196f, 24f), Center, Center, Center);

            var row = new CustomizationChannelRow
            {
                channel = channel,
                background = background,
                label = label,
                swatch = swatch
            };

            if (channel == TintCategory.Hair)
            {
                MakeMiniActionButton(rect, "<", new Vector2(86f, 0f), () => AdjustCustomizationStyle(channel, -1));
                row.styleValue = MakeText("StyleValue", rect, string.Empty, 14, Accent, TextAnchor.MiddleCenter, new Vector2(128f, 0f), new Vector2(52f, 22f), Center, Center, Center);
                MakeMiniActionButton(rect, ">", new Vector2(170f, 0f), () => AdjustCustomizationStyle(channel, 1));
                _hairStyleValueText = row.styleValue;
            }
            else if (channel == TintCategory.Eye)
            {
                MakeMiniActionButton(rect, "<", new Vector2(86f, 0f), () => AdjustCustomizationStyle(channel, -1));
                row.styleValue = MakeText("StyleValue", rect, string.Empty, 14, Accent, TextAnchor.MiddleCenter, new Vector2(128f, 0f), new Vector2(52f, 22f), Center, Center, Center);
                MakeMiniActionButton(rect, ">", new Vector2(170f, 0f), () => AdjustCustomizationStyle(channel, 1));
                _eyeStyleValueText = row.styleValue;
            }
            else if (channel == TintCategory.Hair2)
            {
                RectTransform toggleRoot = MakeRect("VisibilityToggle", rect, Center, Center, Center, new Vector2(28f, 24f), new Vector2(132f, 0f));
                Toggle toggle = toggleRoot.gameObject.AddComponent<Toggle>();
                toggle.transition = Selectable.Transition.None;
                toggle.onValueChanged.AddListener(SetSecondaryHairVisible);
                Image off = MakeImage("VisibilityOff", toggleRoot, _sprites.checkboxOff, Color.white, Center, Center, Center, Vector2.zero, new Vector2(18f, 18f));
                Image on = MakeImage("VisibilityOn", toggleRoot, _sprites.checkboxOn, Color.white, Center, Center, Center, Vector2.zero, new Vector2(18f, 18f));
                off.raycastTarget = true;
                on.raycastTarget = false;
                toggle.targetGraphic = off;
                toggle.graphic = on;
                row.visibilityToggle = toggle;
            }

            return row;
        }

        Slider MakeCustomizationSlider(RectTransform parent, string label, Vector2 anchoredPosition, out Text valueText)
        {
            RectTransform row = MakeRect(label + "SliderRow", parent, Center, Center, Center, new Vector2(340f, 28f), anchoredPosition);
            MakeText("Label", row, label + ":", 15, Accent, TextAnchor.MiddleLeft, new Vector2(-154f, 0f), new Vector2(24f, 20f), Center, Center, Center);

            RectTransform sliderRect = MakeRect(label + "Slider", row, Center, Center, Center, new Vector2(228f, 18f), new Vector2(-10f, 0f));
            Image background = sliderRect.gameObject.AddComponent<Image>();
            background.color = new Color(0f, 0.18f, 0.14f, 0.92f);

            RectTransform fillArea = MakeRect("FillArea", sliderRect, Vector2.zero, Vector2.one, Center, new Vector2(-14f, -8f), Vector2.zero);
            Image fill = MakeImage("Fill", fillArea, null, Accent, new Vector2(0f, 0f), new Vector2(1f, 1f), Center, Vector2.zero, Vector2.zero);
            RectTransform handle = MakeRect("Handle", sliderRect, Center, Center, Center, new Vector2(12f, 18f), Vector2.zero);
            Image handleImage = handle.gameObject.AddComponent<Image>();
            handleImage.color = Color.white;

            Slider slider = sliderRect.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.minValue = 0f;
            slider.maxValue = 255f;
            slider.wholeNumbers = true;
            slider.targetGraphic = handleImage;
            slider.fillRect = fill.rectTransform;
            slider.handleRect = handle;

            valueText = MakeText("Value", row, "255", 15, PanelText, TextAnchor.MiddleRight, new Vector2(154f, 0f), new Vector2(46f, 20f), Center, Center, Center);
            return slider;
        }

        void OpenCustomizationPanel()
        {
            if (_characterDefinition == null || _characterStyle == null)
            {
                return;
            }

            _customizationSession = new CharacterCustomizationSession(
                _settings.appearance,
                _characterDefinition.hairStyleCount,
                _characterDefinition.eyeStyleCount);

            SetCanvasGroupVisible(_newGameContentGroup, false);
            _newGamePreviewPresenter?.SetActive(false);
            SetCanvasGroupVisible(_customizationContentGroup, true);
            _customizationPreviewPresenter?.SetActive(true);
            RefreshCustomizationUi();
        }

        void CloseCustomizationPanel(bool commit)
        {
            if (_customizationSession != null && commit)
            {
                _settings.appearance = _customizationSession.Commit();
            }

            _customizationSession = null;
            SetCanvasGroupVisible(_customizationContentGroup, false);
            _customizationPreviewPresenter?.SetActive(false);
            SetCanvasGroupVisible(_newGameContentGroup, true);
            _newGamePreviewPresenter?.SetAppearance(_settings.appearance);
            _newGamePreviewPresenter?.SetActive(_menuManager != null && _menuManager.CurrentScreen == MainMenuScreen.NewGame);
            RefreshSummary();
        }

        void ResetCustomizationToDefaults()
        {
            if (_customizationSession == null)
            {
                return;
            }

            _customizationSession.ResetToDefaults();
            RefreshCustomizationUi();
        }

        void SelectCustomizationChannel(TintCategory channel)
        {
            if (_customizationSession == null)
            {
                return;
            }

            _customizationSession.SetActiveChannel(channel);
            RefreshCustomizationUi();
        }

        void AdjustCustomizationStyle(TintCategory channel, int direction)
        {
            if (_customizationSession == null)
            {
                return;
            }

            if (channel == TintCategory.Hair)
            {
                _customizationSession.CycleHair(direction);
            }
            else if (channel == TintCategory.Eye)
            {
                _customizationSession.CycleEyes(direction);
            }

            SelectCustomizationChannel(channel);
        }

        void SetSecondaryHairVisible(bool visible)
        {
            if (_suppressCustomizationEvents || _customizationSession == null)
            {
                return;
            }

            _customizationSession.SetSecondaryHairVisible(visible);
            RefreshCustomizationUi();
        }

        void HandleCustomizationSliderChanged()
        {
            if (_suppressCustomizationEvents || _customizationSession == null)
            {
                return;
            }

            _customizationSession.SetChannelRgb(
                (byte)Mathf.RoundToInt(_redSlider.value),
                (byte)Mathf.RoundToInt(_greenSlider.value),
                (byte)Mathf.RoundToInt(_blueSlider.value));
            RefreshCustomizationUi();
        }

        void RefreshCustomizationUi()
        {
            if (_customizationSession == null)
            {
                return;
            }

            _suppressCustomizationEvents = true;

            Color activeColor = _customizationSession.GetActiveColor();
            Color32 activeRgb = activeColor;
            if (_redSlider != null) _redSlider.SetValueWithoutNotify(activeRgb.r);
            if (_greenSlider != null) _greenSlider.SetValueWithoutNotify(activeRgb.g);
            if (_blueSlider != null) _blueSlider.SetValueWithoutNotify(activeRgb.b);
            if (_redValueText != null) _redValueText.text = activeRgb.r.ToString();
            if (_greenValueText != null) _greenValueText.text = activeRgb.g.ToString();
            if (_blueValueText != null) _blueValueText.text = activeRgb.b.ToString();

            foreach (CustomizationChannelRow row in _customizationRows)
            {
                bool active = row.channel == _customizationSession.ActiveChannel;
                row.background.sprite = active ? _sprites.difficultyOn : _sprites.difficultyOff;
                row.label.color = active ? Accent : PanelText;
                row.swatch.color = _customizationSession.GetColor(row.channel);

                if (row.visibilityToggle != null)
                {
                    row.visibilityToggle.SetIsOnWithoutNotify(_customizationSession.Working.showSecondaryHair);
                    if (row.visibilityToggle.graphic != null)
                    {
                        row.visibilityToggle.graphic.enabled = _customizationSession.Working.showSecondaryHair;
                    }
                }
            }

            if (_hairStyleValueText != null)
            {
                _hairStyleValueText.text = $"{_customizationSession.Working.hairStyle}/{Mathf.Max(1, _characterDefinition?.hairStyleCount ?? 1)}";
            }

            if (_eyeStyleValueText != null)
            {
                _eyeStyleValueText.text = $"{_customizationSession.Working.eyeStyle}/{Mathf.Max(1, _characterDefinition?.eyeStyleCount ?? 1)}";
            }

            if (_customizationHintText != null)
            {
                _customizationHintText.text =
                    $"Active: {CharacterAppearance.GetChannelName((int)_customizationSession.ActiveChannel)}\n" +
                    $"Hair style: {_customizationSession.Working.hairStyle}  |  Eye style: {_customizationSession.Working.eyeStyle}";
            }

            _customizationPreviewPresenter?.SetAppearance(_customizationSession.Working);
            _suppressCustomizationEvents = false;
        }

        void HandleScreenChanged(MainMenuScreen screen)
        {
            _backgroundRenderer?.SetAnimationPaused(screen != MainMenuScreen.Title);
            _newGamePreviewPresenter?.SetActive(screen == MainMenuScreen.NewGame && _customizationSession == null);
            _customizationPreviewPresenter?.SetActive(screen == MainMenuScreen.NewGame && _customizationSession != null);

            if (screen != MainMenuScreen.NewGame && _customizationSession != null)
            {
                CloseCustomizationPanel(false);
            }

            if (screen == MainMenuScreen.Character)
            {
                RefreshCharacterSelection();
            }
            else if (screen == MainMenuScreen.Connect
                     && !_characterChoiceMade
                     && _settings.characterId == CharacterRoster.CustomId)
            {
                // First visit to Connect: start from the role's preset so a two-machine run is
                // distinguishable out of the box. A later visit keeps whatever is selected.
                ApplyRoleDefaultCharacter(_connectRole);
            }
        }

        Toggle MakeDifficultyToggle(RectTransform parent, NewGameDifficulty difficulty, ToggleGroup group, Vector2 anchoredPosition)
        {
            RectTransform rect = MakeRect(difficulty.ToString(), parent, Center, Center, Center, new Vector2(250f, 50f), anchoredPosition);
            Image background = rect.gameObject.AddComponent<Image>();
            background.sprite = _sprites.difficultyOff;
            Toggle toggle = rect.gameObject.AddComponent<Toggle>();
            toggle.group = group;
            toggle.targetGraphic = background;
            toggle.transition = Selectable.Transition.None;

            Text label = MakeText("Label", rect, DifficultyLabel(difficulty), 18, PanelText, TextAnchor.MiddleCenter, Vector2.zero, new Vector2(220f, 24f), Center, Center, Center);
            toggle.onValueChanged.AddListener(isOn =>
            {
                background.sprite = isOn ? _sprites.difficultyOn : _sprites.difficultyOff;
                label.color = isOn ? Accent : PanelText;
                if (isOn)
                {
                    _settings.difficulty = difficulty;
                    RefreshSummary();
                }
            });
            return toggle;
        }

        void MakeRuleToggle(RectTransform parent, NewGameRuleFlags flag, Vector2 anchoredPosition)
        {
            RectTransform row = MakeRect(flag.ToString(), parent, Center, Center, Center, new Vector2(250f, 28f), anchoredPosition);
            Toggle toggle = row.gameObject.AddComponent<Toggle>();
            toggle.transition = Selectable.Transition.None;
            toggle.isOn = _settings.HasFlag(flag);

            Image off = MakeImage("Off", row, _sprites.checkboxOff, Color.white, Center, Center, Center, new Vector2(-112f, 0f), new Vector2(14f, 14f));
            Image on = MakeImage("On", row, _sprites.checkboxOn, Color.white, Center, Center, Center, new Vector2(-112f, 0f), new Vector2(14f, 14f));
            off.raycastTarget = true;
            on.enabled = toggle.isOn;
            toggle.targetGraphic = off;
            toggle.graphic = on;

            Text label = MakeText("Label", row, RuleLabel(flag), 15, toggle.isOn ? Accent : PanelText, TextAnchor.MiddleLeft, Vector2.zero, new Vector2(214f, 20f), Center, Center, Center);
            toggle.onValueChanged.AddListener(isOn =>
            {
                on.enabled = isOn;
                label.color = isOn ? Accent : PanelText;
                _settings.SetFlag(flag, isOn);
                RefreshSummary();
            });
        }

        InputField MakeInput(RectTransform parent, Vector2 anchoredPosition, Vector2 size,
            string placeholderText = "Littlepip", string objectName = "Input")
        {
            RectTransform rect = MakeRect(objectName, parent, Center, Center, Center, size, anchoredPosition);
            Image background = rect.gameObject.AddComponent<Image>();
            background.sprite = _sprites.inputBackground;
            var input = rect.gameObject.AddComponent<InputField>();
            input.characterLimit = 32;
            input.lineType = InputField.LineType.SingleLine;
            input.selectionColor = new Color(0.1f, 1f, 0.72f, 0.25f);

            RectTransform area = MakeRect("TextArea", rect, Vector2.zero, Vector2.one, Center, new Vector2(-28f, -10f), Vector2.zero);
            Text text = MakeText("Text", area, string.Empty, 18, Accent, TextAnchor.MiddleCenter, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.one, Center);
            Text placeholder = MakeText("Placeholder", area, placeholderText, 18, new Color(0.12f, 0.6f, 0.46f, 0.8f), TextAnchor.MiddleCenter, Vector2.zero, Vector2.zero, Vector2.zero, Vector2.one, Center);
            input.textComponent = text;
            input.placeholder = placeholder;
            return input;
        }

        Button MakeMenuButton(RectTransform parent, string label, Vector2 anchoredPosition, Vector2 size, int fontSize, Action onClick, string localisationKey = null)
        {
            // The GameObject is named from the ENGLISH label on purpose: the hierarchy names are what
            // tests and the editor overlay look up, and a name that changes with the language would
            // make a menu button impossible to find after a switch.
            RectTransform rect = MakeRect(label.Replace(" ", string.Empty) + "Button", parent,
                new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), size, anchoredPosition);

            // Transparent hit area covers full button width so hover does not flicker when `Fon` is at 0.7x.
            Image hitArea = rect.gameObject.AddComponent<Image>();
            hitArea.color = new Color(0f, 0f, 0f, 0f);
            hitArea.raycastTarget = true;

            // SWF `but*` child `fon`: left-pivoted, starts at scaleX = 0.7, expands to 1.0 on hover (MainMenu.as:229-239).
            RectTransform fonRect = MakeRect("Fon", rect, Vector2.zero, Vector2.one, new Vector2(0f, 0.5f), Vector2.zero, Vector2.zero);
            fonRect.localScale = new Vector3(0.7f, 1f, 1f);
            Image fonImage = fonRect.gameObject.AddComponent<Image>();
            fonImage.sprite = _sprites.menuButton;
            fonImage.color = new Color(1f, 1f, 1f, 0.92f);
            fonImage.raycastTarget = false;

            Button button = rect.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = hitArea;

            Text text = MakeText("Label", rect, label, fontSize, Accent, TextAnchor.MiddleLeft,
                new Vector2(16f, 0f), new Vector2(Mathf.Max(12f, size.x - 24f), size.y),
                new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f));
            text.raycastTarget = false;

            rect.gameObject.AddComponent<MainMenuButtonHover>().Initialize(fonRect, fonImage, text, Accent, Color.white);
            button.onClick.AddListener(() => onClick?.Invoke());

            if (localisationKey != null) SetButtonCaption(button, Gui(localisationKey, label));
            return button;
        }

        /// <summary>
        /// A <c>gui</c> table lookup with the call site's English literal as the fallback.
        ///
        /// <para><b>Why a literal fallback and not the Oracle's marker.</b> <see cref="PipTextTable.Gui"/>
        /// returns <c>*gui_key</c> for a miss, which is the right answer for a debug surface and the
        /// wrong one for a menu button. Every call site here passes the English it used to hardcode, so
        /// a pack that is 99 % complete shows English in the gaps instead of an asterisk.</para>
        ///
        /// <para><b>Resolved at build time, not bound.</b> The menu is rebuilt from code on every
        /// language change (<see cref="OnLanguagePressed"/>), so a value read while building is already
        /// correct for the new language. <c>LocalisedText</c> exists for the screens that are <i>not</i>
        /// rebuilt — the PipBuck and the HUD.</para>
        /// </summary>
        string Gui(string key, string fallback)
        {
            if (key == null) return fallback;
            return PfeTextTableProvider.Shared.TryGet("g", key, 0, out string text) && !string.IsNullOrEmpty(text)
                ? text
                : fallback;
        }

        /// <summary>
        /// The same resolution against the PipBuck's own table (<c>Res.pipText</c>) — the vocabulary the
        /// Oracle uses for save slots and inventory chrome, which lives in <c>&lt;pip&gt;</c> rather than
        /// <c>&lt;gui&gt;</c>.
        /// </summary>
        string Pip(string key, string fallback)
        {
            if (key == null) return fallback;
            return PfeTextTableProvider.Shared.TryGet("p", key, 0, out string text) && !string.IsNullOrEmpty(text)
                ? text
                : fallback;
        }

        /// <summary>Sets a generated button's caption without touching the object's name.</summary>
        static void SetButtonCaption(Button button, string caption)
        {
            if (button == null) return;

            Text label = button.GetComponentInChildren<Text>(true);
            if (label != null) label.text = caption;
        }

        /// <summary>
        /// A difficulty's caption — <c>guiText("dif" + n)</c> (<c>MainMenu.as:290</c>), falling back to
        /// the port's English label when the pack has no such row.
        /// </summary>
        string DifficultyLabel(NewGameDifficulty difficulty) =>
            Gui(NewGameSettings.DifficultyKey(difficulty), NewGameSettings.GetDifficultyLabel(difficulty));

        /// <summary>
        /// A rule flag's caption — <c>guiText("opt" + n)</c> (<c>MainMenu.as:298</c>). The key comes from
        /// <see cref="NewGameSettings.RuleKey"/> because it is not the enum's order.
        /// </summary>
        string RuleLabel(NewGameRuleFlags flag) =>
            Gui(NewGameSettings.RuleKey(flag), NewGameSettings.GetRuleLabel(flag));

        Button MakeActionButton(RectTransform parent, string label, Vector2 anchoredPosition, Vector2 size, Action onClick, string localisationKey = null)
        {
            Button button = MakeButton(parent, label, anchoredPosition, size, 18, _sprites.actionButton, onClick, Center, Center, Center, TextAnchor.MiddleCenter, Vector2.zero, Center, Center, Center);
            if (localisationKey != null) SetButtonCaption(button, Gui(localisationKey, label));
            return button;
        }

        Button MakeMiniActionButton(RectTransform parent, string label, Vector2 anchoredPosition, Action onClick)
        {
            return MakeButton(parent, label, anchoredPosition, new Vector2(32f, 26f), 16, _sprites.actionButton, onClick, Center, Center, Center, TextAnchor.MiddleCenter, Vector2.zero, Center, Center, Center);
        }

        Button MakeLanguageButton(RectTransform parent, string label, Vector2 anchoredPosition, Vector2 size, Action onClick)
        {
            return MakeButton(parent, label, anchoredPosition, size, 16, _sprites.languageButton, onClick, new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(1f, 0f), TextAnchor.MiddleCenter, Vector2.zero, Center, Center, Center);
        }

        Button MakeButton(
            RectTransform parent,
            string label,
            Vector2 anchoredPosition,
            Vector2 size,
            int fontSize,
            Sprite sprite,
            Action onClick,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 pivot,
            TextAnchor textAlignment,
            Vector2 textPosition,
            Vector2 textAnchorMin,
            Vector2 textAnchorMax,
            Vector2 textPivot)
        {
            RectTransform rect = MakeRect(label.Replace(" ", string.Empty) + "Button", parent, anchorMin, anchorMax, pivot, size, anchoredPosition);
            Image background = rect.gameObject.AddComponent<Image>();
            background.sprite = sprite;
            Button button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = background;

            ColorBlock colors = button.colors;
            colors.normalColor = new Color(1f, 1f, 1f, 0.92f);
            colors.highlightedColor = Color.white;
            colors.pressedColor = new Color(0.9f, 0.9f, 0.9f, 1f);
            colors.selectedColor = Color.white;
            colors.fadeDuration = 0.08f;
            button.colors = colors;

            Text text = MakeText("Label", rect, label, fontSize, Accent, textAlignment, textPosition, new Vector2(Mathf.Max(12f, size.x - 24f), size.y), textAnchorMin, textAnchorMax, textPivot);
            rect.gameObject.AddComponent<ButtonTextHover>().Initialize(text, Accent, AccentDim);
            button.onClick.AddListener(() => onClick?.Invoke());
            return button;
        }

        string BuildSelectedRulesSummary()
        {
            if (_settings.ruleFlags == NewGameRuleFlags.None)
            {
                return "Rules: none selected yet.";
            }

            var builder = new StringBuilder();
            builder.Append("Rules: ");

            bool first = true;
            foreach (NewGameRuleFlags flag in RuleOrder)
            {
                if (!_settings.HasFlag(flag))
                {
                    continue;
                }

                if (!first)
                {
                    builder.Append(", ");
                }

                builder.Append(RuleLabel(flag));
                first = false;
            }

            if (_settings.HasFlag(NewGameRuleFlags.WeLiveOnce))
            {
                // AS3 makes this explicit by asking the player to pick the save cell the run will
                // occupy (`MainMenu.as:586-590`, `loadReg = 1` → the load panel) before it starts.
                // The port has one autosave slot per run instead of numbered cells, so the panel says
                // the same thing in words rather than opening a picker that has nothing to pick.
                //
                // Co-op is named separately because the flag does NOT mean the same thing there: the
                // run survives a player's death, so what the tick buys is one revive per character
                // rather than an ending. A panel that only said "death is permanent" would be lying to
                // a player who then watched a teammate get picked up.
                builder.Append("\nWe live once: solo — death is permanent; co-op — one revive, then the " +
                               "character is lost.");
            }

            return builder.ToString();
        }

        CanvasGroup MakePanel(string name, RectTransform parent, Vector2 size)
        {
            RectTransform rect = MakeRect(name, parent, Center, Center, Center, size, Vector2.zero);
            Image background = rect.gameObject.AddComponent<Image>();
            background.sprite = _sprites.dialogBackground;
            background.color = new Color(1f, 1f, 1f, 0.96f);
            CanvasGroup canvasGroup = rect.gameObject.AddComponent<CanvasGroup>();
            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
            return canvasGroup;
        }

        void SetCanvasGroupVisible(CanvasGroup group, bool visible)
        {
            if (group == null)
            {
                return;
            }

            group.alpha = visible ? 1f : 0f;
            group.interactable = visible;
            group.blocksRaycasts = visible;
            group.gameObject.SetActive(true);
        }

        Image MakeCompositionImage(string name, RectTransform parent, Sprite sprite, Vector2 flashPosition, float scale)
        {
            if (sprite == null)
            {
                return null;
            }

            Vector2 size = new(sprite.rect.width * scale, sprite.rect.height * scale);
            Vector2 anchoredPosition = new(flashPosition.x - (RefWidth * 0.5f), (RefHeight * 0.5f) - flashPosition.y);
            return MakeImage(name, parent, sprite, Color.white, Center, Center, Center, anchoredPosition, size);
        }

        Font CreateMenuFont()
        {
            // One chain for every script the game ships — see PfeLocalisationFonts. It already
            // degrades to Arial when none of the listed faces exist, so the try/catch below is only
            // for a Unity version that throws out of CreateDynamicFontFromOSFont.
            return PfeLocalisationFonts.CreateInterfaceFont(18);
        }

        RectTransform MakeRect(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 sizeDelta, Vector2 anchoredPosition)
        {
            GameObject go = new(name, typeof(RectTransform));
            RectTransform rect = go.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.pivot = pivot;
            rect.sizeDelta = sizeDelta;
            rect.anchoredPosition = anchoredPosition;
            rect.localScale = Vector3.one;
            return rect;
        }

        Image MakeImage(string name, RectTransform parent, Sprite sprite, Color color, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPosition, Vector2 sizeDelta)
        {
            RectTransform rect = MakeRect(name, parent, anchorMin, anchorMax, pivot, sizeDelta, anchoredPosition);
            Image image = rect.gameObject.AddComponent<Image>();
            image.sprite = sprite;
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        Text MakeText(string name, RectTransform parent, string content, int fontSize, Color color, TextAnchor alignment, Vector2 anchoredPosition, Vector2 sizeDelta, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot)
        {
            RectTransform rect = MakeRect(name, parent, anchorMin, anchorMax, pivot, sizeDelta, anchoredPosition);
            Text text = rect.gameObject.AddComponent<Text>();
            text.font = _font;
            text.text = content;
            text.fontSize = fontSize;
            text.color = color;
            text.alignment = alignment;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.supportRichText = true;
            return text;
        }

        /// <summary>One rendered save slot on the Load panel. Kept as a view object so a test can
        /// assert how many cards exist and what they say without walking the hierarchy by name.</summary>
        sealed class SaveSlotCardView
        {
            public string SaveId;
            public Button Button;
            public Text HeaderText;
            public Text DetailText;
        }

        sealed class ModRowView
        {
            public PFE.ModAPI.ModManifest Manifest;
            public Toggle Toggle;
            public Text BadgeText;
            public Text HeaderText;
            public Text DescriptionText;
            public Button SettingsButton;
        }

        sealed class CustomizationChannelRow
        {
            public TintCategory channel;
            public Image background;
            public Text label;
            public Image swatch;
            public Text styleValue;
            public Toggle visibilityToggle;
        }

        sealed class RuntimeSprites
        {
            public Sprite menuButton;
            public Sprite languageButton;
            public Sprite dialogBackground;
            public Sprite actionButton;
            public Sprite difficultyOff;
            public Sprite difficultyOn;
            public Sprite checkboxOff;
            public Sprite checkboxOn;
            public Sprite inputBackground;
            public Sprite websiteIcon;
            public Sprite deviantArtIcon;

            public bool IsValid => menuButton != null && languageButton != null && dialogBackground != null &&
                                   actionButton != null && difficultyOff != null && difficultyOn != null &&
                                   checkboxOff != null && checkboxOn != null && inputBackground != null;
        }
    }

    internal sealed class ButtonTextHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler
    {
        Text _text;
        Color _normal;
        Color _hover;

        public void Initialize(Text text, Color normal, Color hover)
        {
            _text = text;
            _normal = normal;
            _hover = hover;
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (_text != null) _text.color = _hover;
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (_text != null) _text.color = _normal;
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_text != null) _text.color = Color.white;
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (_text != null) _text.color = _hover;
        }
    }

    /// <summary>
    /// Reproduces <c>MainMenu.as:229-239</c> (<c>funOver</c>/<c>funOut</c>): main-menu buttons rest
    /// at <c>fon.scaleX = 0.7</c> and expand to <c>1.0</c> with brighter alpha on hover.
    /// </summary>
    internal sealed class MainMenuButtonHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler
    {
        RectTransform _fonRect;
        Image _fonImage;
        Text _text;
        Color _normalText;
        Color _hoverText;

        public void Initialize(RectTransform fonRect, Image fonImage, Text text, Color normalText, Color hoverText)
        {
            _fonRect = fonRect;
            _fonImage = fonImage;
            _text = text;
            _normalText = normalText;
            _hoverText = hoverText;
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (_fonRect != null) _fonRect.localScale = Vector3.one;
            if (_fonImage != null) _fonImage.color = Color.white;
            if (_text != null) _text.color = _hoverText;
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (_fonRect != null) _fonRect.localScale = new Vector3(0.7f, 1f, 1f);
            if (_fonImage != null) _fonImage.color = new Color(1f, 1f, 1f, 0.92f);
            if (_text != null) _text.color = _normalText;
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (_text != null) _text.color = Color.white;
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (_text != null) _text.color = _hoverText;
        }
    }

    /// <summary>
    /// Reproduces Flash <c>StyleSheet</c> <c>a:hover { textDecoration: "underline" }</c>
    /// (<c>MainMenu.as:111-112</c>) for clickable info and footer links.
    /// </summary>
    internal sealed class HyperlinkHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        Text _text;
        Image _underline;
        Color _normal;
        Color _hover;

        public void Initialize(Text text, Image underline, Color normal, Color hover)
        {
            _text = text;
            _underline = underline;
            _normal = normal;
            _hover = hover;
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (_underline != null) _underline.enabled = true;
            if (_text != null) _text.color = _hover;
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (_underline != null) _underline.enabled = false;
            if (_text != null) _text.color = _normal;
        }
    }

    /// <summary>
    /// Reproduces <c>MainMenu.as:136-137, 556-576</c>: left-click advances advice (<c>funAdv</c>)
    /// and right-click steps backward (<c>funAdvR</c>).
    /// </summary>
    internal sealed class MainMenuAdviceClicker : MonoBehaviour, IPointerClickHandler
    {
        Action _onLeftClick;
        Action _onRightClick;

        public void Initialize(Action onLeftClick, Action onRightClick)
        {
            _onLeftClick = onLeftClick;
            _onRightClick = onRightClick;
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData == null) return;
            if (eventData.button == PointerEventData.InputButton.Right)
            {
                _onRightClick?.Invoke();
            }
            else if (eventData.button == PointerEventData.InputButton.Left)
            {
                _onLeftClick?.Invoke();
            }
        }
    }
}
