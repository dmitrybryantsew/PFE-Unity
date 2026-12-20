using System.Collections.Generic;
using PFE.Core;
using PFE.Core.Endgame;
using PFE.Entities.Player;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Serialization;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Units;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

namespace PFE.UI.Endgame
{
    /// <summary>
    /// The game-over / endgame screen — a port of <c>World.endgame()</c> (<c>World.as:1607-1634</c>),
    /// the <c>gameover</c> script (<c>GameData.as:1704-1710</c>) and the death sequence
    /// <c>World.ggDieStep()</c> (<c>:1183-1222</c>).
    ///
    /// <para><b>What the oracle actually shows, and what this shows instead.</b> AS3 has no overlay: it
    /// plays a <c>visualScene</c> timeline (<c>showScene("endgame")</c> → <c>vscene.gotoAndStop(sc)</c>)
    /// and writes the ending paragraph into that timeline's own text field. Five of those timelines exist
    /// in the SWF and none of them is in the port. So the state machine talks to
    /// <see cref="IEndgameScenePlayer"/>, and this view supplies the two things that <i>do</i> exist:
    /// the localised text (<c>end_good</c> / <c>end_norm</c> / <c>end_bad</c> from the text table) and
    /// a black backdrop where the art would be. When the timelines are exported they plug in behind the
    /// same seam and this view stops drawing its own backdrop — no state-machine change.</para>
    ///
    /// <para><b>Why the two buttons are not the oracle's.</b> The <c>gameover</c> script ends with
    /// <c>&lt;s act="pip" val="5" n="1"/&gt;</c> — it opens PipBuck page 5, whose Load tab and Return to
    /// Main Menu are the two ways out. That works in AS3 because the device is a world-space object with
    /// a live player and camera to render against; at a game over there is a corpse and a paused world,
    /// and the device has no owner to open. This overlay offers the same two actions directly, through
    /// the same seams page 5 uses (<c>SceneTransition</c>), so the player's two choices are identical
    /// and the device stays closed.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameOverOverlay : MonoBehaviour, IGameOverFlowSink, IEndgameScenePlayer
    {
        /// <summary>How opaque the backdrop is. Not 1: the ending is a vignette, not a blackout.</summary>
        public const float BackdropAlpha = 0.93f;

        private InterfacePauseGate _pauseGate;
        private IScriptPresentationHost _presentation;

        private readonly GameOverFlowLogic _logic = new GameOverFlowLogic();

        private CanvasGroup _root;
        private Text _title;
        private Text _body;
        private Text _status;
        private Button _loadButton;
        private Text _loadLabel;

        private bool _holdsGate;
        private float _frameAccumulator;
        private bool _reportedMissingScene;

        /// <summary>Keys already reported, so a per-frame step cannot flood the log.</summary>
        private readonly HashSet<string> _reported = new HashSet<string>();

        /// <summary>The flow's state, for readbacks and fixtures.</summary>
        public GameOverFlowLogic Logic => _logic;

        /// <summary>Whether this overlay currently holds the world pause gate.</summary>
        public bool HoldsGate => _holdsGate;

        /// <summary>The save "Load last save" would open, or <c>null</c> when there is none.</summary>
        public string LoadTargetSaveId { get; private set; }

        /// <summary>The land that save was made in, for the cross-land report.</summary>
        public string LoadTargetLandId { get; private set; }

        [Inject]
        public void Construct(InterfacePauseGate pauseGate, IScriptPresentationHost presentation)
        {
            _pauseGate = pauseGate;
            _presentation = presentation;
        }

        private void Awake()
        {
            Build();
            SetVisible(false);
        }

        private void OnEnable()
        {
            // The hub is a static and this is the only writer: registering here rather than in Awake
            // means a disabled overlay cannot be handed a death it will not draw.
            GameOverFlow.Current = this;
        }

        private void OnDisable()
        {
            if (ReferenceEquals(GameOverFlow.Current, this)) GameOverFlow.Current = null;
        }

        private void OnDestroy()
        {
            ReleaseGate();
            if (ReferenceEquals(GameOverFlow.Current, this)) GameOverFlow.Current = null;
        }

        // ── The sink ──────────────────────────────────────────────────────────

        /// <summary>
        /// The player died — <c>UnitPlayer.die()</c>'s tail.
        /// </summary>
        public void OnDeath(in DeathContext context)
        {
            _frameAccumulator = 0f;
            _logic.Begin(context);

            // AS3 `die()` calls `controlOff()` before anything else, and `pip.noAct = true` with it —
            // the same flag that blocks saving on PipBuck page 5. The port's equivalent is the script
            // control lock, which the player controller already reads.
            if (_presentation != null) _presentation.SetControlEnabled(false);

            // AS3 `Pers.die()` (`Pers.as:1760`): when an organ/blood reaches 0 (`sost == 3`), show
            // the MAS emergency evacuation toast ("Attention! User's health condition is critical...
            // Commencing emergency evacuation to base") before evacuating to `rbl` at `t_die == 150`.
            if (_logic.EvacuatesToBase && _presentation != null)
            {
                _presentation.ShowMessage(EndgameRules.GameOverMessageKey, down: false, push: false);
            }

            if (_logic.IsTerminal) Open();
        }

        public void OnGameOverCommand()
        {
            _logic.BeginGameOver();
            if (_presentation != null) _presentation.SetControlEnabled(false);
            Open();
        }

        public void OnEndgameCommand()
        {
            // `World.endgame(0)` reads `pers.rep >= pers.repGood`. The port has no reputation counter
            // yet, so the values are the neutral pair — which resolves to the NORMAL ending, never the
            // good one. Granting the good ending by default would hand every player the best text for
            // a score they were never measured on.
            _logic.BeginEndgame(reputation: 0, repGood: 1);

            if (_presentation != null) _presentation.SetControlEnabled(false);
            Open();
        }

        // ── The death delay ───────────────────────────────────────────────────

        private void Update()
        {
            if (_logic.Phase != DeathPhase.DeathDelay && _logic.Phase != DeathPhase.Respawn) return;

            // AS3 counts `t_die` at 30 Hz. Driving it from `Update` at the display rate would make a
            // 144 Hz machine respawn in one second and a 30 fps machine in ten, so the accumulator
            // converts real time into the oracle's frames.
            _frameAccumulator += Time.deltaTime * ScriptVocabulary.FramesPerSecond;

            // Bounded, because a hitch (a land build, a scene load) can hand this loop a hundred
            // frames at once and fast-forwarding the whole sequence would skip the fade entirely.
            int budget = 8;
            while (_frameAccumulator >= 1f && budget-- > 0)
            {
                _frameAccumulator -= 1f;

                DeathStep step = _logic.Tick(WorldPaused);
                if (step == DeathStep.None) continue;

                ApplyStep(step);
            }
        }

        private bool WorldPaused => _pauseGate != null && _pauseGate.IsWorldPaused;

        private void ApplyStep(DeathStep step)
        {
            switch (step)
            {
                case DeathStep.FadeOut:
                    // `cam.dblack = 2.2` (World.as:1189). Reuses the one blackout the script commands
                    // drive, so there is a single alpha and a single fade rate in the game.
                    if (_presentation != null) _presentation.SetBlackFade(GameOverFlowLogic.FadeOutRate);
                    break;

                case DeathStep.Checkpoint:
                    // AS3 World.as:1200-1208: `sost == 3` evacuates to Base Camp (`baseId = "rbl"`),
                    // otherwise `land.gotoCheckPoint()` returns to the active checkpoint (or stays
                    // in place if none is active).
                    if (_logic.EvacuatesToBase)
                    {
                        CampaignManager campaign = CampaignManager.Current;
                        if (campaign != null)
                        {
                            campaign.TransitionToLand(campaign.BaseLandId);
                        }
                        else
                        {
                            ReportOnce("evac-no-campaign",
                                "[GameOverOverlay] Base-camp evacuation reached frame 150, but no " +
                                "CampaignManager is active.");
                        }
                    }
                    else
                    {
                        MapBridge bridge = FindFirstObjectByType<MapBridge>();
                        bridge?.TryRespawnPlayerAtCheckpoint();
                    }

                    // `cam.dblack = -4` (World.as:1209) — fade back in over the restored body.
                    if (_presentation != null) _presentation.SetBlackFade(GameOverFlowLogic.FadeInRate);
                    break;

                case DeathStep.OpenGameOver:
                    // The alicorn branch: `runScript("gameover")` replaces the rest of the delay, so
                    // the screen does NOT fade back in — the ending takes it.
                    if (_presentation != null) _presentation.SetBlackFade(0f);
                    Open();
                    break;

                case DeathStep.Resurrect:
                    // `gg.resurect()` (`World.as:1213-1216`, `UnitPlayer.as:3456-3495`) — restores HP,
                    // clamps rad, clears wounds/effects, refills mana, and grants the `"dead"` ("ERS
                    // User") perk.
                    PlayerController player = FindFirstObjectByType<PlayerController>();
                    if (player != null)
                    {
                        player.Resurrect();
                    }
                    else
                    {
                        ReportOnce("resurrect-no-player",
                            "[GameOverOverlay] The death delay reached its resurrect step, but no " +
                            "PlayerController was found in the scene.");
                    }
                    break;

                case DeathStep.ControlRestored:
                    // `controlOn()` — the mirror of the lock taken in OnDeath. It travels the same path
                    // for the same reason: `PlayerScriptControlLock` re-asserts its remembered value, so
                    // the lock is released by publishing, not by writing the field.
                    if (_presentation != null) _presentation.SetControlEnabled(true);
                    break;
            }
        }

        // ── Opening and closing ───────────────────────────────────────────────

        private void Open()
        {
            // Conditional, and the condition is a rule rather than a guard: the game over takes the
            // world's pause (standing in for the PipBuck page the oracle's `gameover` block opens), and
            // the endgame must NOT, because its own script continues with `wait` / `dialog` / `gotoland`
            // and a paused world would strand it. See GameOverFlowLogic.PauseRequested.
            if (_logic.PauseRequested) AcquireGate();

            ResolveLoadTarget();
            RefreshText();

            // The art seam, called from the one place that decides the ending is being shown. Today it
            // reports and the backdrop stands in; when the five timelines are exported this is the only
            // call site that has to change.
            ShowScene(_logic.SceneId, 0);

            SetVisible(true);
        }

        /// <summary>
        /// Takes the screen down without leaving the world suspended — AS3 <c>World.unshowScene()</c>,
        /// which a land change performs.
        ///
        /// <para><b>Why a land change must dismiss terminal screens, but NOT abort an active respawn.</b>
        /// The authored <c>endgame</c> block ends with <c>gotoland rbl n=2</c> (<c>GameData.as:1691-1703</c>),
        /// so a terminal ending screen must be cleared when <c>rbl</c> loads. Conversely, a
        /// <c>sost == 3</c> base-camp evacuation triggers a land transition at <c>t_die == 150</c>
        /// <i>in the middle</i> of the respawn countdown; resetting <c>_logic</c> there would skip
        /// <c>Resurrect</c> (<c>t_die == 100</c>) and <c>ControlRestored</c> (<c>t_die == 1</c>).</para>
        /// </summary>
        public void Dismiss()
        {
            ReleaseGate();
            UnshowScene();

            if (_logic.IsTerminal)
            {
                _logic.Reset();
                return;
            }

            if (_logic.ControlLocked && _presentation != null)
            {
                _presentation.SetControlEnabled(false);
                if (_logic.FadeRate != 0f) _presentation.SetBlackFade(_logic.FadeRate);
            }
        }

        private void AcquireGate()
        {
            if (_holdsGate || _pauseGate == null) return;

            // AS3 pauses because `pip.active` becomes true after the gameover script's `pip 5`. The port
            // pauses on behalf of this overlay instead, through the same holder-set mechanism every
            // other interface uses.
            _pauseGate.Acquire(this);
            _holdsGate = true;
        }

        private void ReleaseGate()
        {
            if (!_holdsGate || _pauseGate == null) return;

            _pauseGate.Release(this);
            _holdsGate = false;
        }

        private void ResolveLoadTarget()
        {
            LoadTargetSaveId = null;
            LoadTargetLandId = null;

            SaveManager manager = SaveManager.Instance;
            if (manager == null) return;

            List<SaveMetadata> saves = manager.GetAllSaves();
            var candidates = new List<SaveCandidate>(saves.Count);
            for (int i = 0; i < saves.Count; i++)
            {
                SaveMetadata metadata = saves[i];
                if (metadata == null) continue;
                candidates.Add(new SaveCandidate(metadata.saveId, metadata.timestamp));
            }

            string newest = NewestSaveRules.PickNewest(candidates);
            if (string.IsNullOrEmpty(newest)) return;

            LoadTargetSaveId = newest;
            for (int i = 0; i < saves.Count; i++)
            {
                if (saves[i] != null && string.Equals(saves[i].saveId, newest, System.StringComparison.Ordinal))
                {
                    LoadTargetLandId = saves[i].landId;
                    break;
                }
            }
        }

        private void RefreshText()
        {
            PipTextTable text = PfeTextTableProvider.Shared;

            // `TextInTable`, not `Gui`: `Gui` synthesises a visible `*gui_id` marker on a miss where
            // `TextInTable` returns null. Each ref carries its own table (`pip`, `txt`, `gui`) so the
            // two cannot be transposed.
            string fallbackHeading = EndgameRules.HeadingFallbackFor(_logic.Phase, _logic.Outcome, out EndingTextRef? titleRef);
            string resolvedTitle = titleRef.HasValue
                ? text.TextInTable(titleRef.Value.Table, titleRef.Value.Key)
                : null;
            if (_title != null)
            {
                _title.text = string.IsNullOrEmpty(resolvedTitle)
                    ? fallbackHeading
                    : EndgameRules.NormalizeLineBreaks(resolvedTitle);
            }

            EndingTextRef bodyRef = _logic.Text;
            string body = text.TextInTable(bodyRef.Table, bodyRef.Key);
            if (_body != null)
            {
                // A missing ending paragraph is named rather than drawn blank: the last screen of the
                // game must not be an empty black rectangle with two buttons.
                if (string.IsNullOrEmpty(body))
                {
                    _body.text = $"({bodyRef} is missing from text_en.xml)";
                }
                else if (_logic.Phase == DeathPhase.GameOver && _logic.Outcome == DeathOutcome.HardcoreDeath)
                {
                    _body.text = EndgameRules.FormatHardcoreText(body, PlayerName());
                }
                else
                {
                    _body.text = EndgameRules.SubstituteName(body, PlayerName());
                }
            }

            bool canLoad = EndgameRules.CanLoadLastSave(LoadTargetSaveId);
            if (_loadButton != null) _loadButton.interactable = canLoad;
            if (_loadLabel != null)
            {
                _loadLabel.color = canLoad ? PfeUiColors.PageYellow : PfeUiColors.PageR0;
            }

            if (_status != null)
            {
                // The one thing the screen must never do is offer a load that will not happen. Named
                // rather than left as a greyed button with no explanation.
                _status.text = canLoad ? string.Empty : "No save to load.";
            }

            string cue = _logic.MusicCue;
            if (!string.IsNullOrEmpty(cue) && _presentation != null)
            {
                // `harddie` is `Snd.playMusic("harddie", 1)` — one play (UnitPlayer.as:3448).
                // The ending track is `Snd.playMusic("music_fall_2")` — the default looping cue.
                int cueLoops = cue == EndgameRules.HardcoreDeathMusic ? 1 : 0;
                _presentation.PlayMusic(cue, cueLoops);
            }
        }

        private static string PlayerName()
        {
            // `World.w.pers.persName` — the one place the port keeps it, which the dialogue path already
            // reads (PlayerController sets it from the loaded character). A static rather than a lookup
            // through the player object, because on this screen the player is usually a corpse and may
            // already be despawned.
            return ReplicCatalog.PlayerName;
        }

        private void LoadLastSave()
        {
            if (!EndgameRules.CanLoadLastSave(LoadTargetSaveId)) return;

            // Released BEFORE the transition, and that ordering is the contract: a scene load that
            // begins with the world suspended boots a scene nobody has resumed, and the new player
            // stands still forever with no interface open to explain it.
            ReleaseGate();

            SceneTransition.ReloadGameSceneWithPendingLoad(LoadTargetSaveId, LoadTargetLandId);
        }

        private void ReturnToMainMenu()
        {
            ReleaseGate();
            SceneTransition.ReturnToMainMenu();
        }

        // ── The visualScene seam ──────────────────────────────────────────────

        /// <summary>
        /// <see cref="IEndgameScenePlayer.ShowScene"/> — the port has no timeline to play.
        ///
        /// <para>Reported once rather than silently ignored: "the ending art is missing" and "the ending
        /// is broken" must not look the same, and this is the only place that can tell them apart. The
        /// backdrop and the text are drawn regardless, so the screen is usable without the art.</para>
        /// </summary>
        public void ShowScene(string sceneId, int startFrame)
        {
            if (_reportedMissingScene) return;
            _reportedMissingScene = true;

            Debug.LogWarning($"[GameOverOverlay] `{sceneId}` is a visualScene timeline " +
                             "(World.showScene, World.as:1565-1590) that has not been exported from the " +
                             "SWF, so the ending shows its text on a black backdrop instead. Plug the " +
                             "timeline in behind IEndgameScenePlayer and this warning stops.");
        }

        /// <summary><see cref="IEndgameScenePlayer.UnshowScene"/> — AS3 <c>World.unshowScene()</c>.</summary>
        public void UnshowScene()
        {
            SetVisible(false);
        }

        private void ReportOnce(string key, string message)
        {
            if (_reported.Add(key)) Debug.Log(message);
        }

        // ── The UI ────────────────────────────────────────────────────────────

        private void Build()
        {
            GameObject canvasGo = new GameObject("GameOver Canvas",
                typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            // Parented to this component's own transform, so the whole tree dies with it — no handle
            // needs keeping.
            canvasGo.transform.SetParent(transform, false);

            Canvas canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            // Above the HUD and the PipBuck: this screen is the last thing the player sees, and a
            // dialogue window or a toast drawn over it would be the ending with a status line through it.
            canvas.sortingOrder = 900;

            CanvasScaler scaler = canvasGo.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            RectTransform root = MakeRect("Root", canvasGo.transform);
            Stretch(root);
            _root = root.gameObject.AddComponent<CanvasGroup>();
            _root.alpha = 0f;
            _root.blocksRaycasts = false;
            _root.interactable = false;

            Image backdrop = root.gameObject.AddComponent<Image>();
            backdrop.color = new Color(0f, 0f, 0f, BackdropAlpha);
            backdrop.raycastTarget = true;

            Font font = ResolveFont();

            _title = MakeText("Title", root, font, 48, TextAnchor.MiddleCenter, PfeUiColors.PageYellow);
            SetRect(_title.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0f, -150f), new Vector2(1400f, 110f));
            _title.horizontalOverflow = HorizontalWrapMode.Wrap;
            _title.verticalOverflow = VerticalWrapMode.Overflow;

            _body = MakeText("Body", root, font, 24, TextAnchor.UpperLeft, PfeUiColors.PageR0);
            SetRect(_body.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(0f, 40f), new Vector2(1400f, 520f));
            _body.horizontalOverflow = HorizontalWrapMode.Wrap;
            _body.verticalOverflow = VerticalWrapMode.Truncate;

            _status = MakeText("Status", root, font, 20, TextAnchor.MiddleCenter, PfeUiColors.PageR0);
            SetRect(_status.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
                new Vector2(0f, 190f), new Vector2(900f, 30f));

            _loadButton = MakeButton("LoadLastSave", root, font, "Load last save",
                new Vector2(-230f, 120f), out _loadLabel);
            _loadButton.onClick.AddListener(LoadLastSave);

            Button menuButton = MakeButton("ReturnToMenu", root, font, "Return to main menu",
                new Vector2(230f, 120f), out _);
            menuButton.onClick.AddListener(ReturnToMainMenu);
        }

        private void SetVisible(bool visible)
        {
            if (_root == null) return;

            _root.alpha = visible ? 1f : 0f;
            _root.blocksRaycasts = visible;
            _root.interactable = visible;
        }

        private static RectTransform MakeRect(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            RectTransform rect = go.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.localScale = Vector3.one;
            return rect;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private static void SetRect(RectTransform rect, Vector2 anchorMin, Vector2 anchorMax,
            Vector2 anchoredPosition, Vector2 sizeDelta)
        {
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = sizeDelta;
            rect.anchoredPosition = anchoredPosition;
        }

        private static Text MakeText(string name, RectTransform parent, Font font, int size,
            TextAnchor anchor, Color color)
        {
            RectTransform rect = MakeRect(name, parent);
            Text text = rect.gameObject.AddComponent<Text>();
            text.font = font;
            text.fontSize = size;
            text.alignment = anchor;
            text.color = color;
            text.raycastTarget = false;
            text.supportRichText = true;
            return text;
        }

        private static Button MakeButton(string name, RectTransform parent, Font font, string caption,
            Vector2 position, out Text label)
        {
            RectTransform rect = MakeRect(name, parent);
            SetRect(rect, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), position, new Vector2(420f, 54f));

            Image background = rect.gameObject.AddComponent<Image>();
            background.color = new Color(0.08f, 0.16f, 0.14f, 0.95f);

            Button button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = background;

            label = MakeText(name + "Label", rect, font, 24, TextAnchor.MiddleCenter, PfeUiColors.PageYellow);
            label.text = caption;
            Stretch(label.rectTransform);

            return button;
        }

        private static Font ResolveFont()
        {
            // The interface chain first, not the built-in Arial: Arial has no CJK glyphs, so an
            // endgame screen in Chinese would be a wall of boxes — the one screen the player cannot
            // skip past. The chain's own last resort is still Arial, so a machine with no listed face
            // degrades exactly as before.
            Font chained = PFE.UI.Common.PfeLocalisationFonts.CreateInterfaceFont(24);
            if (chained != null) return chained;

            // The same defensive chain HudBootstrapper uses: GetBuiltinResource's behaviour on an
            // unknown name has varied between Unity versions, and a throw here would abort the whole
            // overlay build — leaving a game over with no way out at all.
            Font font = null;
            try
            {
                font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                       ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
            }
            catch (System.Exception)
            {
                // Fall through to the OS font below.
            }

            if (font == null)
            {
                try
                {
                    font = Font.CreateDynamicFontFromOSFont(new[] { "Lucida Console", "Consolas" }, 24);
                }
                catch (System.Exception)
                {
                    // Still null: Unity renders nothing, which is visible but not a crash.
                }
            }

            return font;
        }
    }
}
