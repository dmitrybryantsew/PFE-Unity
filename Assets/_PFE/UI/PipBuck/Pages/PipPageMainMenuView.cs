using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Map.Serialization;
using PFE.UI.Common;
using UnityEngine;
using UnityEngine.UI;

namespace PFE.UI.PipBuck.Pages
{
    /// <summary>
    /// Page 5 — the tab the Oracle itself captions <b>"Main menu"</b> (<c>main5</c>,
    /// <c>PipBuck.as:172</c>) and the port of <c>fe.inter.PipPageOpt</c>
    /// (<c>PipPageOpt.as:142-348</c>): Load, Save, Options, Control and Log.
    ///
    /// <para><b>What the Oracle has, and what this page is.</b> Five sub-tabs, of which three are
    /// implemented here:</para>
    /// <list type="bullet">
    /// <item><b>Load</b> — ten slots, select a row, confirm. A load from another land cannot be
    /// applied in place (the room grid belongs to the live land), so it is routed through a scene
    /// reload, where boot builds the saved land first. See <see cref="CrossLandLoadRequested"/>.</item>
    /// <item><b>Save</b> — the same ten slots, select a row, confirm; an occupied row says so before
    /// the press, which is the whole of the Oracle's overwrite confirmation.</item>
    /// <item><b>Options</b> — the two volume sliders and the content filter the Oracle's Options
    /// sub-page carries, plus this port's simulation tick rate, and the confirmed way back to the
    /// title screen.</item>
    /// <item><b>Control</b> — <b>not ported, and says so.</b> The Oracle lists every bindable action
    /// with its two keys and captures a keypress into a popup (<c>:275-292, :456-498, :644-664</c>).
    /// The port has no rebindable input table, so this tab is a read-only statement of the gap rather
    /// than a list of dead buttons.</item>
    /// <item><b>Log</b> — <b>not ported, and says so.</b> <c>:293-303</c> dumps <c>World.w.log</c> into
    /// a scrollable text field. The port keeps no running log buffer, so there is nothing to show.</item>
    /// </list>
    ///
    /// <para><b>Two Oracle features are deliberately absent rather than faked.</b> "From a file" /
    /// "Into a file" (<c>butDef</c>, <c>:769-794</c>) import and export a <c>.sav</c> through
    /// <c>FileReference</c>, which has no browser equivalent here; and the hardcore autosave rule
    /// (<c>:321-330</c>) has nothing to branch on because the port models no hardcore mode. Both are
    /// named in the page's own doc and in the Options hint, so a reader knows they are missing rather
    /// than broken.</para>
    ///
    /// <para><b>The page does not load scenes or write saves itself.</b> It reports what the player
    /// asked for — <see cref="ReturnRequested"/> and <see cref="CrossLandLoadRequested"/> — and
    /// <c>PipBuckBootstrapper</c> owns the ordering, because the device has to close (and release the
    /// world gate) before a scene load starts. Slot selection and confirmation are
    /// <see cref="PipOptPageLogic"/>, which has no Unity in it and is therefore testable offline.</para>
    /// </summary>
    public sealed class PipPageMainMenuView : IPipPage
    {
        /// <summary>The Oracle's page index — <c>pages[5]</c> (<c>PipBuck.as:111</c>).</summary>
        public const int MainMenuPageId = 5;

        /// <summary>
        /// The scene this page returns to. Pinned by <c>PipMainMenuReturnTests</c> against both the
        /// literal string and the scene asset on disk: a rename here that the build settings do not
        /// follow fails at the one moment the player has already lost the session.
        /// </summary>
        public const string MainMenuSceneName = GameBootData.MainMenuSceneName;

        /// <summary>
        /// The gameplay scene a cross-land load reloads into. Same literal the main menu uses to start
        /// a game, so the two cannot name different scenes.
        /// </summary>
        public const string GameSceneName = GameBootData.GameSceneName;

        /// <summary>
        /// How many save slots the Load and Save lists show. Ten, per the request and matching the
        /// Oracle's <c>saveKol</c> plus its autosave row — the autosave is not one of the ten here,
        /// it has its own id and is not overwritable from this page.
        /// </summary>
        public const int SlotCount = PipOptPageLogic.SlotCount;

        /// <summary>
        /// The save id behind slot <paramref name="slot"/> (1-based). Stable and human-readable, so a
        /// save file's name says which slot it is — unlike the GUID the old flow used.
        /// </summary>
        public static string SlotSaveId(int slot) => "slot_" + slot;

        /// <summary>The slot number a save id names, or 0 when it is not one of this page's slots.</summary>
        public static int SlotFromSaveId(string saveId)
        {
            if (string.IsNullOrEmpty(saveId)) return 0;
            if (!saveId.StartsWith("slot_", StringComparison.Ordinal)) return 0;

            if (!int.TryParse(saveId.Substring(5), out int slot)) return 0;
            return slot >= 1 && slot <= SlotCount ? slot : 0;
        }

        // ── Geometry ──────────────────────────────────────────────────────────
        //
        // Page space is the Oracle's `vis` frame and the rows sit on the same grid every list page
        // uses (PipBuckLayout.PageRowPosition(0) = (30, 100), pitch 30). Ten rows therefore occupy
        // y = 100..370 and the status strip sits where the Oracle puts `bottext` (:653).

        private const float RowX = 30f;
        private const float RowY0 = 100f;
        private const float RowPitch = 30f;
        private const float RowWidth = PipRowChrome.RowBackWidth;

        private const float CaptionX = 6f;
        private const float CaptionWidth = 132f;
        private const float DetailX = 144f;
        private const float DetailWidth = 400f;

        private const float HeaderY = 72f;
        private const float StatusY = 616f;
        private const float HintY = 644f;
        private const float ConfirmY = 578f;

        private const float ButtonWidth = 187f;
        private const float ButtonHeight = 28f;

        private const int TitleFontSize = 17;
        private const int RowFontSize = 15;
        private const int SmallFontSize = 13;

        // ── Copy ──────────────────────────────────────────────────────────────
        //
        // The Load/Save hints are the Oracle's own (`infoload` / `infosave`, PipPageOpt.as:314, :320).
        // The Control and Log notes have no key in text_en.xml because the screens do not exist in the
        // port, and inventing a key would put a port string into a document the importer regenerates.

        private const string LoadHint = "[click] - load game";
        private const string SaveHint = "[click] - save game";

        private const string ControlNote =
            "Controls are not ported yet.\n\n" +
            "The original game lists every bindable action with its two keys and lets you capture a " +
            "new one. This port has no rebindable input table — the bindings live in the Input System " +
            "asset — so there is nothing here to show or change.\n\n" +
            "Keyboard: WASD to move, [TAB] to close the PipBuck, [E] to interact.";

        private const string LogNote =
            "The message log is not ported yet.\n\n" +
            "The original game dumps its running log here, newest line last. This port keeps no log " +
            "buffer to dump — the messages exist as they arrive and are not retained.";

        private const string ConfirmLoadCaption = "Load";
        private const string ConfirmSaveCaption = "Save";
        private const string ReturnCaption = "Return to main menu";
        private const string ReturningCaption = "Returning…";

        // ── Wiring ────────────────────────────────────────────────────────────

        private PipBuckCompositionDefinition _composition;
        private Font _font;
        private PipTextTable _text = PipTextTable.Empty;

        private readonly PipSubTabBar _subTabs = new PipSubTabBar();
        private readonly PipOptPageLogic _logic = new PipOptPageLogic();

        /// <summary>
        /// Raised when the player confirms the return to the title screen. Set by
        /// <c>PipBuckBootstrapper</c> to <see cref="PipBuckManager.RequestMainMenu"/>, which is the
        /// only object that knows the device has to close before the scene goes away.
        /// </summary>
        public Action ReturnRequested { get; set; }

        /// <summary>
        /// Raised when a load has to happen in another land: (saveId, landId). The bootstrapper sets
        /// <c>GameBootData.SetPendingLoad</c> and reloads the gameplay scene, where boot builds the
        /// saved land before restoring — see <c>BootLoadLandRules</c>.
        /// </summary>
        public Action<string, string> CrossLandLoadRequested { get; set; }

        /// <summary>
        /// The sub-tab click relay. Set by the bootstrapper to
        /// <see cref="PipBuckManager.SubPageClick"/>, because the handler is the <i>device's</i> —
        /// the Oracle's <c>page2Click</c> plays a device sound (<c>PipPage.as:891</c>).
        /// </summary>
        public Action<int> SubPageClicked { get; set; }

        /// <summary>The live settings object, when one was supplied. Null in a headless build.</summary>
        public GameSettings Settings { get; set; }

        // ── Built objects ─────────────────────────────────────────────────────

        private RectTransform _root;
        private RectTransform _loadRoot;
        private RectTransform _saveRoot;
        private RectTransform _optionsRoot;
        private RectTransform _noteRoot;

        private readonly SlotRowView[] _loadRows = new SlotRowView[SlotCount];
        private readonly SlotRowView[] _saveRows = new SlotRowView[SlotCount];

        private Text _headerText;
        private Text _statusText;
        private Text _hintText;
        private Text _noteText;

        private Button _confirmButton;
        private Text _confirmLabel;

        private Slider _sfxSlider;
        private Slider _musicSlider;
        private Text _sfxValueText;
        private Text _musicValueText;
        private Text _tickRateValueText;
        private Toggle _matureToggle;
        private Text _matureLabel;
        private Text _optionsStatusText;

        /// <summary>
        /// The return button has been pressed and the return is in flight. Re-armed by
        /// <see cref="SetStatus"/>, which is the page's own "I am being shown again" hook — a held
        /// latch that nothing releases would leave the button dead for the rest of the session if the
        /// load failed or the player came back to the device.
        /// </summary>
        private bool _returnRequested;

        /// <summary>Guards the slider/toggle callbacks while the panel is being populated.</summary>
        private bool _suppressOptionEvents;

        // ── Read-only state, for the shell and for fixtures ────────────────────

        public int PageId => MainMenuPageId;

        /// <summary>
        /// True: this page <i>is</i> its contents. Reporting false would make the shell draw its
        /// "PAGE 5 (OPT) HAS NO CONTENTS YET" notice over a working page.
        /// </summary>
        public bool IsImplemented => true;

        /// <summary>The Oracle's <c>page2</c>.</summary>
        public int SubPage => _logic.SubPage;

        /// <summary>The selected slot (1..10), or 0. The Oracle's <c>nSave</c>.</summary>
        public int SelectedSlot => _logic.SelectedSlot;

        /// <summary>True when the confirm button is armed.</summary>
        public bool CanConfirm => _logic.CanConfirm;

        /// <summary>The page's status strip text.</summary>
        public string StatusMessage => _logic.Status;

        /// <summary>The sub-tab row, for the shell to hang the click handler off.</summary>
        public PipSubTabBar SubTabs => _subTabs;

        /// <summary>The selection/confirm rules, exposed so a fixture can drive them without a scene.</summary>
        public PipOptPageLogic Logic => _logic;

        /// <summary>
        /// Supplies the composition (for the button art), the font and the localisation document.
        /// Called by <c>PipBuckBootstrapper</c> before <see cref="Build"/>, for the reason
        /// <c>PipStubPage.Configure</c> gives: <see cref="IPipPage"/>'s seam is
        /// <c>Build(RectTransform)</c> and widening it would make every page claim dependencies it
        /// does not have.
        /// </summary>
        public void Configure(PipBuckCompositionDefinition composition, Font font, PipTextTable text)
        {
            _composition = composition;
            _font = font;
            _text = text ?? PipTextTable.Empty;
        }

        // ── IPipPage ──────────────────────────────────────────────────────────

        /// <summary>
        /// Creates the page under <paramref name="pageRoot"/>.
        ///
        /// <para><b>The root starts inactive</b>, which is the Oracle's own contract for a page:
        /// <c>this.vis.visible = false</c> in <c>PipPage</c>'s constructor (<c>PipPage.as:92</c>), and
        /// <c>PipBuckManager.SetPage</c> reveals exactly one page.</para>
        /// </summary>
        public void Build(RectTransform pageRoot)
        {
            if (pageRoot == null)
            {
                Debug.LogError("[PipPageMainMenuView] Build called with no page root. Page 5 will " +
                               "show the shell's empty frame and nothing else.");
                return;
            }

            if (_font == null)
            {
                Debug.LogWarning("[PipPageMainMenuView] Built before Configure, so every caption on " +
                                 "page 5 will be blank.");
            }

            // Idempotent: a canvas resize re-runs the shell's layout, and a second Build would stack a
            // second copy of every row on top of the first.
            if (_root != null) return;

            _root = CreateRect("PipPageOpt", pageRoot);

            _subTabs.Build(_root, _font, _composition != null ? _composition.subCategoryButton : null);

            // The forwarder, so a handler set after Build still takes effect — Build runs last in
            // PipBuckBootstrapper.RegisterPages, which is the trap the character sheet already hit.
            _subTabs.SubPageClicked = subPage => SubPageClicked?.Invoke(subPage);

            _headerText = CreateText("Header", RowX, HeaderY, 520f, 26f, TitleFontSize,
                PfeUiColors.PageYellow, TextAnchor.MiddleLeft);

            _loadRoot = CreateRect("LoadPage", _root);
            _saveRoot = CreateRect("SavePage", _root);
            _optionsRoot = CreateRect("OptionsPage", _root);
            _noteRoot = CreateRect("NotePage", _root);

            BuildSlotRows(_loadRoot, _loadRows);
            BuildSlotRows(_saveRoot, _saveRows);
            BuildOptionsControls();

            _noteText = CreateText("Note", RowX, RowY0, 620f, 420f, RowFontSize, PfeUiColors.PageR0,
                TextAnchor.UpperLeft, _noteRoot);

            BuildConfirmButton();

            _statusText = CreateText("Status", RowX, StatusY, 620f, 22f, SmallFontSize,
                PfeUiColors.PageOrange, TextAnchor.MiddleLeft);
            _hintText = CreateText("Hint", RowX, HintY, 620f, 22f, SmallFontSize,
                PfeUiColors.PageOrange, TextAnchor.MiddleLeft);

            _root.gameObject.SetActive(false);
            SetStatus(0);
            Arm();
        }

        /// <summary>
        /// The port of <c>PipPage.setStatus</c>: a non-zero <paramref name="subPage"/> moves the page,
        /// and either way the slots are re-read from disk and the page repaints.
        ///
        /// <para><b>Re-read on every activation, not once at build.</b> A save written elsewhere (the
        /// quick-save key, a script, the main menu) must appear the next time the tab is opened; a list
        /// captured at build time would show the session's first state forever.</para>
        /// </summary>
        public void SetStatus(int subPage)
        {
            if (_root == null) return;

            if (subPage > 0)
            {
                _logic.SetSubPage(subPage, PipSubTabContext.Default);
            }

            RefreshSlotsFromDisk();
            RefreshOptionControls();
            Render();
            Arm();
        }

        public void Step()
        {
            // Nothing to advance: no hover countdown, no scroll, no animation. Deliberately silent —
            // Step runs 30 times a second while the device is open.
        }

        public void SetVisible(bool visible)
        {
            if (_root != null) _root.gameObject.SetActive(visible);
        }

        // ── Rendering ─────────────────────────────────────────────────────────

        private void Render()
        {
            if (_root == null) return;

            int subPage = _logic.SubPage;

            bool load = subPage == PipOptSubPage.Load;
            bool save = subPage == PipOptSubPage.Save;
            bool options = subPage == PipOptSubPage.Options;
            bool note = subPage == PipOptSubPage.Control || subPage == PipOptSubPage.Log;

            SetActive(_loadRoot, load);
            SetActive(_saveRoot, save);
            SetActive(_optionsRoot, options);
            SetActive(_noteRoot, note);

            if (load) RenderSlotRows(_loadRows);
            if (save) RenderSlotRows(_saveRows);

            if (note && _noteText != null)
            {
                _noteText.text = subPage == PipOptSubPage.Control ? ControlNote : LogNote;
            }

            if (_headerText != null)
            {
                _headerText.text = HeaderFor(subPage);
            }

            if (_hintText != null)
            {
                _hintText.text = subPage == PipOptSubPage.Load ? LoadHint
                    : subPage == PipOptSubPage.Save ? SaveHint
                    : string.Empty;
            }

            if (_statusText != null)
            {
                _statusText.text = _logic.Status;
            }

            UpdateConfirmButton();

            _subTabs.Refresh(PageId, subPage, _text, PipSubTabContext.Default, PipSubTabSignals.None);
        }

        private string HeaderFor(int subPage)
        {
            switch (subPage)
            {
                case PipOptSubPage.Load: return "Load game";
                case PipOptSubPage.Save: return "Save game";
                case PipOptSubPage.Options: return "Options";
                case PipOptSubPage.Control: return "Controls — not ported";
                case PipOptSubPage.Log: return "Log — not ported";
                default: return string.Empty;
            }
        }

        private void UpdateConfirmButton()
        {
            if (_confirmButton == null) return;

            bool armed = _logic.CanConfirm;
            SetActive(_confirmButton.gameObject, armed);
            _confirmButton.interactable = armed;

            if (_confirmLabel != null)
            {
                _confirmLabel.text = _logic.ConfirmAction == PipOptAction.Save
                    ? ConfirmSaveCaption
                    : ConfirmLoadCaption;
            }
        }

        private void RenderSlotRows(SlotRowView[] rows)
        {
            IReadOnlyList<PipSaveSlot> slots = _logic.Slots;

            for (int i = 0; i < rows.Length && i < slots.Count; i++)
            {
                SlotRowView row = rows[i];
                if (row == null) continue;

                PipSaveSlot slot = slots[i];
                if (row.Caption != null) row.Caption.text = slot.Caption;
                if (row.Detail != null) row.Detail.text = slot.Detail;

                // The selected row is the one the confirm button acts on, so it has to be visible
                // which one that is — the Oracle draws `ramka` (a frame) over it (PipPageOpt.as:429-432).
                bool selected = _logic.SelectedSlot == slot.Index;
                if (row.Background != null)
                {
                    row.Background.color = selected
                        ? new Color(1f, 1f, 1f, 0.30f)
                        : new Color(1f, 1f, 1f, 0.06f);
                }

                if (row.Caption != null)
                {
                    row.Caption.color = slot.Occupied ? PfeUiColors.PageR0 : PfeUiColors.PageOrange;
                }
            }
        }

        private static void SetActive(RectTransform rect, bool active)
        {
            if (rect != null && rect.gameObject.activeSelf != active)
            {
                rect.gameObject.SetActive(active);
            }
        }

        private static void SetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active)
            {
                go.SetActive(active);
            }
        }

        // ── Save/load ─────────────────────────────────────────────────────────

        /// <summary>
        /// Rebuilds the slot list from the files on disk. Called on every activation and after every
        /// save, which is what makes "instant list refresh" true rather than a repaint of stale data.
        /// </summary>
        private void RefreshSlotsFromDisk()
        {
            var slots = new List<PipSaveSlot>(SlotCount);
            Dictionary<string, SaveMetadata> byId = null;

            SaveManager manager = SaveManager.Instance;
            if (manager != null)
            {
                List<SaveMetadata> saves = manager.GetAllSaves();
                byId = new Dictionary<string, SaveMetadata>(saves.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < saves.Count; i++)
                {
                    SaveMetadata metadata = saves[i];
                    if (metadata != null && !string.IsNullOrEmpty(metadata.saveId))
                    {
                        byId[metadata.saveId] = metadata;
                    }
                }
            }

            for (int slot = 1; slot <= SlotCount; slot++)
            {
                if (byId != null && byId.TryGetValue(SlotSaveId(slot), out SaveMetadata metadata))
                {
                    slots.Add(new PipSaveSlot(
                        slot,
                        occupied: true,
                        name: metadata.playerName,
                        land: LandLabel(metadata.landId),
                        date: metadata.GetDateTime().ToString("yyyy-MM-dd HH:mm"),
                        playTimeSeconds: metadata.playTime));
                }
                else
                {
                    slots.Add(PipSaveSlot.Empty(slot));
                }
            }

            _logic.SetSlots(slots);
        }

        /// <summary>
        /// The land's display name — AS3 <c>Res.txt("m", land)</c> (<c>PipPageOpt.as:67</c>). Resolved
        /// through the campaign catalogue, which is where the imported <c>landName</c> lives; the raw
        /// id is the fallback so a save naming an unloaded land still reads as something.
        /// </summary>
        private static string LandLabel(string landId)
        {
            if (string.IsNullOrEmpty(landId)) return string.Empty;

            CampaignManager campaign = CampaignManager.Current;
            LandDefinition definition = campaign != null ? campaign.Catalog?.GetLand(landId) : null;
            return definition != null && !string.IsNullOrEmpty(definition.DisplayName)
                ? definition.DisplayName
                : landId;
        }

        private void OnSlotClicked(int slot)
        {
            if (_logic.SelectSlot(slot))
            {
                Render();
            }
            else if (_statusText != null)
            {
                // A refused click still explains itself: an empty Load row does nothing in the Oracle,
                // and a silent nothing is indistinguishable from a broken row.
                _statusText.text = _logic.Status;
            }
        }

        private void OnConfirm()
        {
            if (!_logic.TryConfirm(out PipOptAction action, out int slot)) return;

            if (action == PipOptAction.Save)
            {
                SaveManager manager = SaveManager.Instance;
                bool saved = manager != null && manager.SaveGame(SlotSaveId(slot));

                if (saved)
                {
                    // Re-read BEFORE reporting: the row now has a file behind it, and ReportSaved
                    // clears the selection afterwards so the list is not left armed.
                    RefreshSlotsFromDisk();
                    _logic.ReportSaved(slot);
                }
                else
                {
                    // The Oracle keeps `nSave` on failure so the player can retry (:724-727).
                    _logic.ReportFailure("The save failed — see the log.");
                }
            }
            else
            {
                StartLoad(slot);
            }

            Render();
        }

        /// <summary>
        /// Loads a slot, choosing between an in-place restore and a scene reload.
        ///
        /// <para><b>Why a cross-land load cannot happen here.</b> The room grid belongs to the live
        /// land; writing another land's rooms into it puts the player at coordinates that land does not
        /// have. Rebuilding the land needs <c>MapBridge.PerformLandTransition</c>, an asynchronous
        /// coroutine that replaces the whole <c>LandMap</c> — issuing it inside a load destroys the map
        /// the load writes into. The scene reload path exists precisely so boot can build the right
        /// land <i>before</i> restoring into it.</para>
        /// </summary>
        private void StartLoad(int slot)
        {
            SaveMetadata metadata = FindMetadata(SlotSaveId(slot));
            string liveLandId = CampaignManager.Current?.CurrentLandId?.CurrentValue;

            SaveLoadRoute route = BootLoadLandRules.Route(metadata?.landId, liveLandId);

            _logic.ReportLoaded(slot);

            if (route == SaveLoadRoute.SceneReload)
            {
                if (CrossLandLoadRequested == null)
                {
                    _logic.ReportFailure("This save is from another land, and the reload path is not wired.");
                    return;
                }

                Debug.Log($"[PipPageMainMenuView] slot {slot} was saved in '{metadata?.landId}' but the " +
                          $"live land is '{liveLandId}' — reloading the scene so boot can build it.");
                CrossLandLoadRequested.Invoke(SlotSaveId(slot), metadata?.landId);
                return;
            }

            SaveManager manager = SaveManager.Instance;
            if (manager == null || !manager.LoadGame(SlotSaveId(slot)))
            {
                _logic.ReportFailure("The load failed — see the log.");
            }
        }

        private static SaveMetadata FindMetadata(string saveId)
        {
            SaveManager manager = SaveManager.Instance;
            if (manager == null) return null;

            List<SaveMetadata> saves = manager.GetAllSaves();
            for (int i = 0; i < saves.Count; i++)
            {
                if (saves[i] != null && string.Equals(saves[i].saveId, saveId, StringComparison.OrdinalIgnoreCase))
                {
                    return saves[i];
                }
            }

            return null;
        }

        // ── Options ───────────────────────────────────────────────────────────

        private void BuildOptionsControls()
        {
            _sfxSlider = CreateVolumeSlider(_optionsRoot, "SfxVolume", "Sound volume", RowY0, out _sfxValueText);
            _musicSlider = CreateVolumeSlider(_optionsRoot, "MusicVolume", "Music volume", RowY0 + RowPitch, out _musicValueText);

            CreateText("TickRateLabel", RowX + CaptionX, RowY0 + RowPitch * 2f, 220f, 26f, RowFontSize,
                PfeUiColors.PageR0, TextAnchor.MiddleLeft, _optionsRoot);

            _tickRateValueText = CreateText("TickRateValue", RowX + 250f, RowY0 + RowPitch * 2f, 120f, 26f,
                RowFontSize, PfeUiColors.PageYellow, TextAnchor.MiddleLeft, _optionsRoot);

            CreateButton("ChangeTickRate", _optionsRoot, "Change", RowX + 380f, RowY0 + RowPitch * 2f,
                110f, 24f, CycleTickRate);

            _matureToggle = CreateToggle("MatureFilter", _optionsRoot, "Filter obscene language",
                RowX + CaptionX, RowY0 + RowPitch * 3f, out _matureLabel);

            _optionsStatusText = CreateText("OptionsStatus", RowX, RowY0 + RowPitch * 4f, 600f, 22f,
                SmallFontSize, PfeUiColors.PageOrange, TextAnchor.MiddleLeft, _optionsRoot);

            // The one destructive action on the page, and the reason the Oracle's tab is captioned
            // "Main menu". Kept at the bottom, away from the sliders, so it cannot be hit while
            // dragging a volume.
            CreateButton("ReturnToMainMenu", _optionsRoot, ReturnCaption, RowX, ConfirmY, ButtonWidth,
                ButtonHeight, OnReturnConfirmed);

            CreateText("OptionsHint", RowX, ConfirmY + 34f, 620f, 40f, SmallFontSize,
                PfeUiColors.PageR0, TextAnchor.UpperLeft, _optionsRoot,
                "Volumes apply immediately. The simulation rate applies when the game is next started.\n" +
                "Fullscreen, zoom, camera shake and hit numbers are not ported yet.");
        }

        private Slider CreateVolumeSlider(RectTransform parent, string name, string label, float y,
            out Text valueText)
        {
            CreateText(name + "Label", RowX + CaptionX, y, 180f, 26f, RowFontSize, PfeUiColors.PageR0,
                TextAnchor.MiddleLeft, parent, label);

            RectTransform track = CreateRect(name + "Slider", parent);
            track.anchorMin = track.anchorMax = new Vector2(0f, 1f);
            track.pivot = new Vector2(0f, 1f);
            track.sizeDelta = new Vector2(260f, 16f);
            track.anchoredPosition = new Vector2(RowX + 190f, -(y + 5f));

            Image background = track.gameObject.AddComponent<Image>();
            background.color = new Color(0f, 0.18f, 0.14f, 0.92f);

            RectTransform fillArea = CreateRect("FillArea", track);
            fillArea.anchorMin = Vector2.zero;
            fillArea.anchorMax = Vector2.one;
            fillArea.offsetMin = new Vector2(7f, 4f);
            fillArea.offsetMax = new Vector2(-7f, -4f);

            Image fill = CreateImage("Fill", fillArea, PfeUiColors.PageGreen);
            fill.rectTransform.anchorMin = Vector2.zero;
            fill.rectTransform.anchorMax = Vector2.one;
            fill.rectTransform.offsetMin = Vector2.zero;
            fill.rectTransform.offsetMax = Vector2.zero;

            RectTransform handle = CreateRect("Handle", track);
            handle.anchorMin = handle.anchorMax = new Vector2(0f, 0.5f);
            handle.pivot = new Vector2(0.5f, 0.5f);
            handle.sizeDelta = new Vector2(10f, 18f);

            Image handleImage = handle.gameObject.AddComponent<Image>();
            handleImage.color = Color.white;

            Slider slider = track.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.minValue = 0f;
            slider.maxValue = 100f;
            slider.wholeNumbers = true;
            slider.targetGraphic = handleImage;
            slider.fillRect = fill.rectTransform;
            slider.handleRect = handle;

            Text value = CreateText(name + "Value", RowX + 460f, y, 60f, 26f, RowFontSize,
                PfeUiColors.PageYellow, TextAnchor.MiddleLeft, parent);
            valueText = value;

            bool isSfx = name == "SfxVolume";
            slider.onValueChanged.AddListener(percent =>
            {
                value.text = Mathf.RoundToInt(percent) + "%";
                OnVolumeChanged(isSfx, percent);
            });

            return slider;
        }

        private Toggle CreateToggle(string name, RectTransform parent, string label, float x, float y,
            out Text labelText)
        {
            RectTransform row = CreateRect(name + "Row", parent);
            row.anchorMin = row.anchorMax = new Vector2(0f, 1f);
            row.pivot = new Vector2(0f, 1f);
            row.sizeDelta = new Vector2(520f, 24f);
            row.anchoredPosition = new Vector2(x, -y);

            Toggle toggle = row.gameObject.AddComponent<Toggle>();
            toggle.transition = Selectable.Transition.None;

            // The imported checkbox art is a pair (up / selected_up), the same pair the main menu's
            // new-game rules use. A transparent hit area behind them makes the whole label clickable.
            Image hit = row.gameObject.AddComponent<Image>();
            hit.color = new Color(1f, 1f, 1f, 0f);
            hit.raycastTarget = true;
            toggle.targetGraphic = hit;

            RectTransform box = CreateRect("Box", row);
            box.anchorMin = box.anchorMax = new Vector2(0f, 1f);
            box.pivot = new Vector2(0f, 1f);
            box.sizeDelta = new Vector2(14f, 14f);
            box.anchoredPosition = new Vector2(0f, -4f);

            Image boxImage = box.gameObject.AddComponent<Image>();
            boxImage.color = Color.white;
            boxImage.raycastTarget = false;
            toggle.graphic = boxImage;

            Text labelView = CreateText("Label", x + 24f, y - 2f, 460f, 22f, RowFontSize,
                PfeUiColors.PageR0, TextAnchor.MiddleLeft, parent);
            labelText = labelView;

            toggle.onValueChanged.AddListener(isOn =>
            {
                // The port has no imported checkbox sprite in the PipBuck's composition, so the state
                // is a tint: green filled for on, dark for off. Visible without art, and the label
                // colour repeats it so the state does not depend on a 14-px square.
                boxImage.color = isOn ? PfeUiColors.PageGreen : new Color(0f, 0.18f, 0.14f, 0.92f);
                labelView.color = isOn ? PfeUiColors.PageYellow : PfeUiColors.PageR0;
                OnMatureFilterChanged(isOn);
            });

            return toggle;
        }

        private void RefreshOptionControls()
        {
            _suppressOptionEvents = true;
            try
            {
                bool hasSettings = Settings != null;

                if (_sfxSlider != null)
                {
                    _sfxSlider.interactable = hasSettings;
                    _sfxSlider.value = hasSettings ? Mathf.RoundToInt(Settings.SfxVolume * 100f) : 0f;
                }

                if (_musicSlider != null)
                {
                    _musicSlider.interactable = hasSettings;
                    _musicSlider.value = hasSettings ? Mathf.RoundToInt(Settings.MusicVolume * 100f) : 0f;
                }

                if (_sfxValueText != null) _sfxValueText.text = Mathf.RoundToInt(_sfxSlider != null ? _sfxSlider.value : 0f) + "%";
                if (_musicValueText != null) _musicValueText.text = Mathf.RoundToInt(_musicSlider != null ? _musicSlider.value : 0f) + "%";

                if (_tickRateValueText != null)
                {
                    _tickRateValueText.text = hasSettings ? Settings.SimulationTicksPerSecond + " Hz" : "n/a";
                }

                if (_matureToggle != null)
                {
                    _matureToggle.interactable = hasSettings;
                    _matureToggle.isOn = hasSettings && Settings.MatureContentFilter;
                }

                if (_matureLabel != null)
                {
                    _matureLabel.color = _matureToggle != null && _matureToggle.isOn
                        ? PfeUiColors.PageYellow
                        : PfeUiColors.PageR0;
                }

                if (_optionsStatusText != null && !hasSettings)
                {
                    _optionsStatusText.text = "No settings object was supplied, so these controls are read-only.";
                }
            }
            finally
            {
                _suppressOptionEvents = false;
            }
        }

        private void OnVolumeChanged(bool isSfx, float percent)
        {
            if (_suppressOptionEvents || Settings == null) return;

            float volume = Mathf.Clamp01(percent / 100f);
            if (isSfx) Settings.SfxVolume = volume;
            else Settings.MusicVolume = volume;

            SettingsRuntime.Apply(Settings);
            SettingsRuntime.Save(Settings);

            if (_optionsStatusText != null) _optionsStatusText.text = "Saved.";
        }

        private void OnMatureFilterChanged(bool isOn)
        {
            if (_suppressOptionEvents || Settings == null) return;

            Settings.MatureContentFilter = isOn;
            SettingsRuntime.Apply(Settings);
            SettingsRuntime.Save(Settings);

            if (_optionsStatusText != null) _optionsStatusText.text = "Saved.";
        }

        private void CycleTickRate()
        {
            if (Settings == null) return;

            Settings.SimulationTicksPerSecond = SimClock.NextSupported(Settings.SimulationTicksPerSecond);
            SettingsRuntime.Save(Settings);

            if (_tickRateValueText != null) _tickRateValueText.text = Settings.SimulationTicksPerSecond + " Hz";
            if (_optionsStatusText != null)
            {
                _optionsStatusText.text = $"Simulation rate set to {Settings.SimulationTicksPerSecond} Hz — " +
                                          "takes effect on the next start.";
            }
        }

        // ── Return to the title screen ────────────────────────────────────────

        private void OnReturnConfirmed()
        {
            if (_returnRequested) return;

            // A page that was registered but never wired would otherwise swallow the click and show
            // "Returning…" forever.
            if (ReturnRequested == null)
            {
                Debug.LogError("[PipPageMainMenuView] The return-to-main-menu button has no handler. " +
                               "PipBuckBootstrapper must wire ReturnRequested to " +
                               "PipBuckManager.RequestMainMenu. The click was ignored.");
                return;
            }

            _returnRequested = true;

            if (_statusText != null) _statusText.text = ReturningCaption;
            ReturnRequested.Invoke();
        }

        /// <summary>
        /// Puts the page back into its armed state. The explicit release half of
        /// <see cref="_returnRequested"/>: every path that does not end in a scene load has to come
        /// through here, and <see cref="SetStatus"/> is the page's only such path.
        /// </summary>
        private void Arm()
        {
            _returnRequested = false;
        }

        // ── Construction helpers ──────────────────────────────────────────────

        private void BuildSlotRows(RectTransform parent, SlotRowView[] rows)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                int slot = i + 1;
                float y = RowY0 + i * RowPitch;

                RectTransform rect = CreateRect("Slot" + slot, parent);
                rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
                rect.pivot = new Vector2(0f, 1f);
                rect.sizeDelta = new Vector2(RowWidth, RowPitch);
                rect.anchoredPosition = new Vector2(RowX, -y);

                // A hit area that draws its own selection tint. The Oracle's row `back` art is not in
                // the PipBuck's composition, so the band is a flat tint — the same substitution the
                // inventory rows make, and it keeps the row clickable.
                Image background = rect.gameObject.AddComponent<Image>();
                background.color = new Color(1f, 1f, 1f, 0.06f);
                background.raycastTarget = true;

                var button = rect.gameObject.AddComponent<Button>();
                button.transition = Selectable.Transition.None;
                button.targetGraphic = background;
                // Captured by value: the loop reuses `slot`, and a closure over the loop variable
                // would make every row open the last one.
                int clickSlot = slot;
                button.onClick.AddListener(() => OnSlotClicked(clickSlot));

                Text caption = CreateText("Caption", CaptionX, 0f, CaptionWidth, RowPitch, RowFontSize,
                    PfeUiColors.PageR0, TextAnchor.MiddleLeft, rect);
                Text detail = CreateText("Detail", DetailX, 0f, DetailWidth, RowPitch, RowFontSize,
                    PfeUiColors.PageR0, TextAnchor.MiddleLeft, rect);

                rows[i] = new SlotRowView
                {
                    Background = background,
                    Button = button,
                    Caption = caption,
                    Detail = detail,
                };
            }
        }

        private void BuildConfirmButton()
        {
            _confirmButton = CreateButton("butOk", _root, ConfirmLoadCaption, RowX, ConfirmY,
                ButtonWidth, ButtonHeight, OnConfirm);
            _confirmLabel = _confirmButton.GetComponentInChildren<Text>();
        }

        private Button CreateButton(string name, RectTransform parent, string caption, float x, float y,
            float width, float height, Action onClick)
        {
            RectTransform rect = CreateRect(name, parent);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = new Vector2(width, height);
            rect.anchoredPosition = new Vector2(x, -y);

            Image background = rect.gameObject.AddComponent<Image>();

            // The device's own confirm button art when it exists; a nearly transparent tint when it
            // does not, because a click target is still a click target and a button drawn as nothing
            // is indistinguishable from a missing one.
            Sprite art = _composition != null ? _composition.infoConfirmButton : null;
            background.sprite = art != null
                ? art
                : _composition != null ? _composition.subCategoryButton : null;
            background.color = _composition != null ? Color.white : new Color(0f, 0f, 0f, 0.01f);

            Text label = CreateText("Label", 0f, 0f, width, height, SmallFontSize, PfeUiColors.PageR0,
                TextAnchor.MiddleCenter, rect);
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = Vector2.zero;
            label.rectTransform.offsetMax = Vector2.zero;
            label.rectTransform.anchoredPosition = Vector2.zero;
            label.text = caption;

            var button = rect.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = background;
            button.onClick.AddListener(() => onClick());

            return button;
        }

        /// <summary>
        /// A text node at page-space (x, y), anchored top-left like every other page element.
        /// </summary>
        private Text CreateText(string name, float x, float y, float width, float height, int fontSize,
            Color color, TextAnchor alignment, Transform parent = null, string content = null)
        {
            RectTransform rect = CreateRect(name, parent != null ? (RectTransform)parent : _root);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = new Vector2(width, height);
            rect.anchoredPosition = new Vector2(x, -y);

            Text text = rect.gameObject.AddComponent<Text>();
            text.font = _font;
            text.text = content ?? string.Empty;
            text.fontSize = fontSize;
            text.color = color;
            text.alignment = alignment;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.raycastTarget = false;
            return text;
        }

        private Image CreateImage(string name, RectTransform parent, Color color)
        {
            RectTransform rect = CreateRect(name, parent);
            Image image = rect.gameObject.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        private static RectTransform CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = Vector2.zero;
            rect.anchoredPosition = Vector2.zero;
            return rect;
        }

        /// <summary>One rendered slot row. A view object so a fixture can assert what it says.</summary>
        private sealed class SlotRowView
        {
            public Image Background;
            public Button Button;
            public Text Caption;
            public Text Detail;
        }
    }
}
