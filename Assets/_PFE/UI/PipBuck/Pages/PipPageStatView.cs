using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using PFE.Data.Definitions;
using PFE.UI.Common;

namespace PFE.UI.PipBuck.Pages
{
    /// <summary>
    /// The character sheet — <b>page 1</b> of the device, the port of <c>fe.inter.PipPageStat</c>.
    ///
    /// <para><b>Its five sub-tabs are the Oracle's <c>page2</c> 1..5.</b> Main / Skills / Perks /
    /// Effects / Health are the page's own tabs — the row behind the device's own five page tabs. A
    /// sixth sub-page, the level-up perk picker, has no button: the Oracle reaches it from Perks
    /// (<c>PipPageStat.as:1007-1012</c>) and returns from it through the Cancel button. It is
    /// reachable through <see cref="OpenPerkPicker"/> and left through <see cref="ClosePerkPicker"/>.</para>
    ///
    /// <para><b>Why this is a plain class and not a <c>MonoBehaviour</c>.</b> The page's state — which
    /// sub-page, the scroll offset, the hovered row, which rows a snapshot produces — is worth testing,
    /// and a test that needs a <c>RectTransform</c> cannot run in this project. So the page is built
    /// with <c>new</c>, owns the GameObjects it creates, and takes its per-tick hook through
    /// <see cref="Step"/>. The only components it adds are two small relays that forward Unity's
    /// event-system callbacks back into it, because those callbacks can only arrive at a component.</para>
    ///
    /// <para><b>The row and pane geometry are the Oracle's.</b> The character sheet's row is
    /// <c>visPipStatItem</c> (930): <c>back</c> is the shared 498 panel, <c>nazv</c> starts at visible
    /// x=5 and <c>numb</c> moves per sub-page (525 / 215 / 500 / 335) — all at 16 px. The right pane is
    /// <c>visPipInv</c>'s (the default page class, <c>PipPage.as:84-87</c>): centered 20 px title,
    /// 14 px description and the 254x200 <c>skill</c> illustration shown on hover.</para>
    ///
    /// <para><b>The twenty-pip progress clip is rendered from the Oracle's shapes.</b> Regular and
    /// milestone cells (<c>progress.p1</c>..<c>p20</c>, <c>PipPageStat.as:527-544</c>) use the three
    /// frame colours of sprites 906/910 via <see cref="PipBuckPipArt"/>; the health sub-page keeps the
    /// continuous <c>hpbar</c> stand-in at <see cref="BarWidth"/>.</para>
    /// </summary>
    public sealed class PipPageStatView : IPipPage
    {
        /// <summary>The Oracle's page index for the character sheet — <c>pages[1]</c> (<c>PipBuck.as:111</c>).</summary>
        public const int StatPageId = 1;

        // ── Column geometry ───────────────────────────────────────────────────
        //
        // The row's `nazv` field (899) is placed at x=7 with bounds Xmin=-2, i.e. a visible left edge
        // at x=5; its visible box is 366 x 21.9 at y 1.05. `numb` (901) is 16 px too, moved per
        // sub-page by setStatItem — 525 / 215 / 500 / 335 (PipPageStat.as:499, :509, :522, :545).

        /// <summary>The name column's visible x, inside the row (authored 7 minus the 2 px gutter).</summary>
        private const float NameX = 5f;

        /// <summary>The name field's visible width — 366 px (bounds Xmin -2 .. Xmax 364).</summary>
        private const float NameWidth = 366f;

        /// <summary>The value column's x when the sub-page does not move it — <c>PipPageStat.as:499</c>.</summary>
        private const float ValueXDefault = PipStatList.ValueXDefault;

        /// <summary>The value column's x on the Effects sub-page — <c>PipPageStat.as:509</c>.</summary>
        private const float ValueXEffects = PipStatList.ValueXEffects;

        /// <summary>The value column's x on a <b>post-game</b> skill row — <c>PipPageStat.as:522</c>.</summary>
        private const float ValueXPostSkill = PipStatList.ValueXPostSkill;

        /// <summary>The value column's x on a regular skill row — <c>PipPageStat.as:545</c>.</summary>
        private const float ValueXSkill = PipStatList.ValueXSkill;

        /// <summary>The value field's visible width — 220 px (bounds Xmin -2 .. Xmax 220.45).</summary>
        private const float ValueWidth = 220f;

        /// <summary>Row text vertical box — authored y 3.05 minus the 2 px gutter, height 21.9.</summary>
        private const float RowTextY = 1.05f;
        private const float RowTextHeight = 21.9f;
        private const int RowFontSize = 16;
        private const int HeaderFontSize = 16;

        // ── The Skills page's twenty-pip progress clip (sprite 916) ────────────

        /// <summary><c>progress</c> is placed at (218.55, 12); p1 is its local origin, pitch 12 px.</summary>
        private const float ProgressX0 = 218.55f;
        private const float ProgressY = 12f;
        private const float PipPitch = 12f;
        private const float PipWidth = 11f;
        private const float PipHeight = 21f;

        /// <summary>Milestone numerals 1..5 are 14 px black text; field x = pip centre - 3.8, y 3.8.</summary>
        private const float MilestoneTextXOffset = -3.8f;
        private const float MilestoneTextY = 3.8f;
        private const float MilestoneTextWidth = 14.75f;
        private const float MilestoneTextHeight = 24.8f;
        private const int MilestoneFontSize = 14;

        /// <summary>
        /// The bar's width, under the value column — the health row's stand-in for the un-imported
        /// <c>hpbar</c> clip. Skills no longer draw this bar; they draw the twenty pips instead.
        /// </summary>
        private const float BarWidth = 150f;
        private const float BarHeight = 5f;
        private const float BarY = 24f;

        private const float EmptyTextX = 19.5f;
        private const float EmptyTextY = 86.15f;
        private const float EmptyTextWidth = 571.5f;
        private const float EmptyTextHeight = 72.9f;
        private const int EmptyTextFontSize = 14;

        private const float BottomTextX = 19.5f;
        private const float BottomTextY = 653.1f;
        private const float BottomTextWidth = 875.5f;
        private const float BottomTextHeight = 24.1f;
        private const int BottomTextFontSize = 18;

        /// <summary>
        /// Wide enough for the two columns — and narrow enough to leave the info pane its gutter.
        /// </summary>
        private const float RowWidth = PipRowChrome.RowBackWidth;

        // ── The info pane (visPipInv shared frame) ────────────────────────────
        //
        // PipPageStat does not set pageClass, so the page uses visPipInv (PipPage.as:84-87) and its
        // right pane IS the Oracle's, not a port addition: `nazv` (1014) is centered 20 px text; `info`
        // (1013) is 14 px and moves from y 162.05 down to 380.05 when `setIco(5, id)` shows the
        // 254x200 skill illustration at (657.7, 161.55) (PipPage.as:1096-1109).

        private const float InfoNameX = 630.95f;
        private const float InfoNameY = 85f;
        private const float InfoNameWidth = 285f;
        private const float InfoNameHeight = 63f;
        private const int   InfoNameFontSize = 20;
        private const float InfoTextX = 625.95f;
        private const float InfoTextDefaultY = 162.05f;
        private const float InfoTextSkillY = 380.05f;
        private const float InfoTextWidth = 288f;
        private const float InfoTextBottom = 680f;
        private const int   InfoTextFontSize = 14;

        private const float InfoSkillX = 657.7f;
        private const float InfoSkillY = 161.55f;
        private const float InfoSkillWidth = 254f;
        private const float InfoSkillHeight = 200f;

        // ── Row icons (perk picker's port addition only) ──────────────────────

        /// <summary><c>trol</c>'s centre inside the row — <c>PipPageInvView.RowIconCentre</c>.</summary>
        private static readonly Vector2 RowIconCentre = new Vector2(45f, 12f);

        /// <summary><c>trol</c>'s size — the generated PNGs' 20x19 canvas.</summary>
        private static readonly Vector2 RowIconSize = new Vector2(20f, 19f);

        /// <summary>The name column's x on a row that carries an icon — the inventory's <c>nazv</c> (58.5).</summary>
        private const float NameXWithIcon = 58.5f;

        /// <summary>Gap left between the icon-bearing name field and the value column.</summary>
        private const float NameIconGap = 4f;

        // ── Wiring ────────────────────────────────────────────────────────────

        private readonly IPipStatSource _source;
        private readonly PipSubTabBar _subTabs = new PipSubTabBar();

        private PipBuckCompositionDefinition _composition;
        private Font _font;

        /// <summary>
        /// The Oracle's localisation document — the table <c>Res.pipText</c> resolves against
        /// (<c>Res.as:144-147</c>). Every caption on this page is a lookup in it: the sub-tab names
        /// (<c>stat1</c>..<c>stat5</c>), the param labels (<c>alldamage</c>, <c>reload</c>, …), the
        /// header keys (<c>is1</c>..<c>is5</c>), the skill and perk names (the <c>e</c> table) and the
        /// three empty-list notices.
        ///
        /// <para>Null is legal and means "no document": every caption then degrades to the Oracle's own
        /// missing-key marker (<c>*p_name</c>), which says exactly what is wrong rather than inventing a
        /// word. Set by <c>PipBuckBootstrapper</c> from <c>Resources/Localisation/text_en.xml</c>.</para>
        /// </summary>
        public PipTextTable TextTable { get; set; }

        /// <summary>
        /// Raised when a sub-tab is pressed, so the <i>device</i> can run <c>PipPage.page2Click</c> —
        /// assign <c>page2</c>, call the page's <c>setStatus</c> and play the click sound. The handler
        /// is the device's because on two pages a sub-tab opens a different page entirely; see
        /// <see cref="PipBuckManager.SubPageClick"/>.
        /// </summary>
        public Action<int> SubPageClicked { get; set; }

        /// <summary>
        /// What a row activation does, for the rows the page does not own itself. The Oracle's
        /// <c>itemClick</c> spends a skill point (<c>PipPageStat.as:872-885</c>), uses medicine
        /// (<c>:895-957</c>) or selects a perk (<c>:886-894</c>).
        ///
        /// <para><b>Two of those three never reach here.</b> A skill point and a perk pick are page
        /// state — the pending allocation and <c>selectedPerk</c> — so the page handles them before
        /// consulting this hook (see <see cref="OnRowClicked"/>). What is left is the Health sub-page's
        /// medicine ladder, which needs the player's inventory, and that is what
        /// <c>PipBuckBootstrapper.ActivateStatRow</c> supplies. Returning <c>false</c>, or leaving this
        /// unset, falls through to a report of what the Oracle would have done — which is the honest
        /// answer for the four rows whose medicine the Oracle <i>chooses</i> (<c>hp</c> and the three
        /// organs) and for the info pane the port has not built.</para>
        /// </summary>
        public Func<PipStatRow, bool> RowActivated { get; set; }

        /// <summary>
        /// Raised with the perk id after the picker successfully spends a point on it — the port's
        /// counterpart to the Oracle's <c>pip.setRPanel(); World.w.saveGame();</c> at the end of the
        /// accept branch (<c>PipPageStat.as:1019-1021</c>). A device hangs its panel refresh and its
        /// save off this.
        /// </summary>
        public Action<string> PerkCommitted { get; set; }

        /// <summary>Raised when a row is hovered, so the Health strip can name that row's medicine.</summary>
        public Action<PipStatRow> RowHovered { get; set; }

        /// <summary>
        /// Raised after the Skills page's accept button successfully commits a pending allocation —
        /// the port's counterpart to the Oracle's <c>World.w.gui.setAll(); World.w.saveGame();</c> at
        /// the end of that branch (<c>PipPageStat.as:999-1001</c>). The device refreshes the status
        /// monitor and saves off this, the same way it does for <see cref="PerkCommitted"/>.
        /// </summary>
        public Action SkillsCommitted { get; set; }

        /// <summary>
        /// The page's top help strip — <c>PipPage.setTopText("infoskills")</c> on Skills and an empty
        /// string on every other sub-page (the shell converts the raw text to markup/newlines).
        /// </summary>
        public Action<string> TopTextChanged { get; set; }

        /// <summary>
        /// <c>World.w.gui.infoText(key)</c> — the HUD's corner message. The Skills page raises
        /// <c>noSkillPoint</c> when a click finds no point left, and <c>noAct</c> when
        /// <see cref="ActionsBlocked"/> is set.
        /// </summary>
        public Action<string> InfoTextRequested { get; set; }

        /// <summary><c>pip.noAct</c> — blocks row clicks and accept while a cutscene owns input.</summary>
        public Func<bool> ActionsBlocked { get; set; }

        /// <summary>
        /// <c>World.w.alicorn</c> — true while the player wears Alicorn Armor; selects the skill
        /// pane's <c>id_al</c> rainbow description (<c>PipPageStat.as:718-726</c>).
        /// </summary>
        public Func<bool> AlicornProvider { get; set; }

        /// <summary>
        /// <c>pip.snd(n)</c> — the device's four interface sounds (1 = click, 2 = page, 3 = confirm).
        /// The page raises the number and the device plays it, because the sound bank is the shell's;
        /// every Oracle branch that plays one does so at the click, not at the state change.
        /// </summary>
        public Action<int> SoundRequested { get; set; }

        /// <summary>
        /// The player's <see cref="PFE.Systems.RPG.CharacterStats"/>, for the info pane's rank and
        /// skill-tier reads — <c>PipPage.effStr</c>'s <c>pers.perks[id]</c> and
        /// <c>pers.skills[id].lvl</c> (<c>PipPage.as:262-283</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Named to match <c>PipPageInvView.PlayerStatsProvider</c> on purpose.</b> Both pages
        /// build the same <see cref="PipEffectDescriptionFormatter"/> from it, and the bootstrapper
        /// wires both from one resolver, so the two pages cannot disagree about a rank.</para>
        ///
        /// <para>Resolved per read rather than captured: the player is assembled in
        /// <c>PlayerController.Awake</c>, which Unity does not order against the bootstrapper's
        /// <c>Start</c>. Null degrades the pane to the level-1 wording, which is the Oracle's own
        /// answer for an absent <c>pers</c>.</para>
        /// </remarks>
        public Func<PFE.Systems.RPG.CharacterStats> PlayerStatsProvider { get; set; }

        /// <summary>
        /// <c>World.w.hardInv</c> — gates the info pane's <c>mass2</c> line
        /// (<c>PipPage.as:588-591</c>). Same flag the inventory page's list column reads.
        /// </summary>
        public Func<bool> HardInventoryProvider { get; set; }

        // ── Built objects ─────────────────────────────────────────────────────

        private RectTransform _root;

        /// <summary>
        /// The list scrollbar — the Oracle's <c>scBar</c>. Shared chrome with the inventory page via
        /// <see cref="PipRowChrome.Scrollbar"/>: the character sheet had a working mouse wheel and no
        /// visible bar, so a player could scroll a list with no indication that more existed.
        /// </summary>
        private readonly PipRowChrome.Scrollbar _scrollbar = new PipRowChrome.Scrollbar();

        private readonly RectTransform[] _rowRects = new RectTransform[PipStatList.VisibleRows];
        private readonly CanvasGroup[] _rowGroups = new CanvasGroup[PipStatList.VisibleRows];
        private readonly Text[] _nameCells = new Text[PipStatList.VisibleRows];
        private readonly Text[] _valueCells = new Text[PipStatList.VisibleRows];
        private readonly Image[] _rowBars = new Image[PipStatList.VisibleRows];
        private readonly Image[] _rowIcons = new Image[PipStatList.VisibleRows];
        private readonly Image[][] _rowPips = new Image[PipStatList.VisibleRows][];
        private readonly Text[][] _rowPipNumerals = new Text[PipStatList.VisibleRows][];

        private Text _headerName;
        private Text _headerValue;
        private Text _emptyText;
        private Text _bottomText;

        // The info pane — nazv + skill art + info, filled per hover.
        private Text _infoName;
        private Text _infoText;
        private Image _infoSkill;

        // ── The frame's two buttons (PipPageStat.as:63, :346-350, :446-448) ───
        //
        // `vis.butOk` and `vis.butDef` are children of the page clip, so they are the page's to build.
        // They share the device's confirm art (symbol 508) with page 3, and the same placement page 3
        // uses — the port has no per-page button coordinates because the page symbols were never
        // imported, and one shared placement is easier to keep honest than three guesses.

        private RectTransform _butOk;
        private RectTransform _butDef;
        private Text _butOkLabel;
        private Text _butDefLabel;

        // ── State ─────────────────────────────────────────────────────────────

        private int _subPage = PipStatList.MainSubPage;
        private int _scroll;
        private string _hoveredId = string.Empty;
        private string _infoPaneId = string.Empty;

        /// <summary>The Skills page's pending allocation — the Oracle's <c>this.skills[id].lvl</c> copy, keyed by
        /// skill id and holding the <b>absolute</b> pending level. Only ids the player has raised appear
        /// here; everything else reads its stored level. Cleared whenever the sub-page changes, because
        /// <c>setSubPages</c> rebuilds that copy from <c>pers</c> on every visit
        /// (<c>PipPageStat.as:305-320</c>).
        /// </summary>
        private readonly Dictionary<string, int> _pendingSkillLevels =
            new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// The <c>minlvl</c> baseline captured the first time a skill is allocated: the Oracle keeps it
        /// in its own copy, so an external change to the stored level does not move the floor or the
        /// commit delta until <c>setStatus</c> rebuilds.
        /// </summary>
        private readonly Dictionary<string, int> _skillMinLevels =
            new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>How many points the pending allocation has claimed — <c>this.skillPoint</c>.</summary>
        private int _pendingSkillSpent;

        /// <summary>
        /// Whether <c>butOk</c> has been revealed on the Skills page. The Oracle sets
        /// <c>vis.butOk.visible = true</c> inside <c>selSkill</c> and never hides it again until
        /// <c>setStatus</c> (<c>PipPageStat.as:752</c>), even after <c>unselSkill</c> brings the pending
        /// spend back to zero.
        /// </summary>
        private bool _skillAcceptShown;

        /// <summary>
        /// The perk the player has picked on the level-up page — the Oracle's <c>this.selectedPerk</c>
        /// (<c>PipPageStat.as:890</c>). Empty means nothing is picked, which is the state the page opens
        /// in and the state its bottom strip reads as "choose a perk".
        /// </summary>
        private string _selectedPerk = string.Empty;

        /// <summary>The rows currently drawn. Kept so hover and click can map a row clip back to a row.</summary>
        private readonly List<PipStatRow> _rows = new List<PipStatRow>();

        /// <summary>The snapshot the current rows were built from — what the bottom strip reads.</summary>
        private PipStatSnapshot _snapshot;

        public PipPageStatView(IPipStatSource source)
        {
            _source = source;
        }

        // ── IPipPage ──────────────────────────────────────────────────────────

        public int PageId => StatPageId;

        /// <summary>True: this page has content. The shell's "not implemented" notice stays hidden.</summary>
        public bool IsImplemented => true;

        /// <summary>The sub-page currently listed — the Oracle's <c>page2</c>, 1..6.</summary>
        public int SubPage => _subPage;

        /// <summary>The perk picked on the level-up page, or empty. See <see cref="_selectedPerk"/>.</summary>
        public string SelectedPerk => _selectedPerk;

        /// <summary>The scroll offset, in rows.</summary>
        public int ScrollOffset => _scroll;

        /// <summary>How many points the pending skill allocation has claimed.</summary>
        public int PendingSkillSpent => _pendingSkillSpent;

        /// <summary>Whether the Skills page's accept button has been revealed and stays shown.</summary>
        public bool SkillAcceptShown => _skillAcceptShown;

        /// <summary>The row id the pointer last entered.</summary>
        public string HoveredRowId => _hoveredId;

        /// <summary>The sub-tab row, for the device to hang its click handler off. See <see cref="SubPageClicked"/>.</summary>
        public PipSubTabBar SubTabs => _subTabs;

        /// <summary>The font the page draws with, once <see cref="Configure"/> has run.</summary>
        public Font Font => _font;

        /// <summary>
        /// Supplies the composition (for the sub-tab button sprite) and the font. Called by
        /// <c>PipBuckBootstrapper</c> before <see cref="Build"/>. Same arrangement — and the same
        /// reason — as <c>PipPageInvView.Configure</c>.
        /// </summary>
        public void Configure(PipBuckCompositionDefinition composition, Font font)
        {
            _composition = composition;
            _font = font;
        }

        /// <summary>
        /// The port of <c>PipPage.setStatus</c>'s sub-page half.
        ///
        /// <para><b>The argument's meaning is the Oracle's.</b> <c>PipBuck.setPage</c> assigns
        /// <c>page2</c> only when its own argument is <c>&gt; 0</c> (<c>PipBuck.as:427-430</c>), so
        /// <b>0 means "leave the sub-page and the scroll exactly where they were"</b> — which is what a
        /// plain <c>onoff(1)</c> relies on when the player re-opens the character sheet. A non-zero
        /// value also resets the scroll, because the new sub-page has different contents
        /// (<c>PipPage.as:927-930</c>).</para>
        /// </summary>
        public void SetStatus(int subPage)
        {
            if (subPage > 0)
            {
                _subPage = Mathf.Clamp(subPage, PipStatList.MainSubPage, PipStatList.PerkPickSubPage);
                _scroll = 0;

                // A pick made on the level-up page means nothing on any other sub-page, and the Oracle
                // clears it on the way in (transOk, :1007-1012) — so it is cleared on any move rather
                // than left to leak into a later visit.
                _selectedPerk = string.Empty;
            }

            _hoveredId = string.Empty;
            _infoPaneId = string.Empty;

            // `setSubPages` re-seeds `this.skills` from `pers` on every setStatus call (:305-320) —
            // including `onoff(1)`/SetPage(0) and any sub-tab press — so an allocation the player walked
            // away from is simply gone, and the accept button is hidden again (:63).
            ClearPendingAllocation();

            Rebuild();
        }

        /// <summary>Shows or hides the page's root. The Oracle's <c>vis.visible</c>.</summary>
        public void SetVisible(bool visible)
        {
            if (_root == null) return;
            if (_root.gameObject.activeSelf != visible) _root.gameObject.SetActive(visible);
        }

        /// <summary>
        /// One 30 Hz interface tick — the port of <c>PipPageStat.step</c>.
        ///
        /// <para><b>The Oracle's page does not override <c>step</c>.</b> <c>PipPage.step</c> advances the
        /// list's own hover/scroll animation, and this page's content is static between rebuilds, so
        /// there is nothing to advance. Deliberately silent — <c>Step</c> runs 30 times a second, and a
        /// log line here would be 1800 lines a minute.</para>
        /// </summary>
        public void Step()
        {
        }

        /// <summary>
        /// Creates the page's GameObjects under <paramref name="pageRoot"/>.
        ///
        /// <para><b>The page root is already at the Oracle's <c>vis</c> origin.</b>
        /// <c>PipBuckView</c> places it at <c>PipElement.PageRoot</c>, which is <c>PipPage.as:89-90</c>'s
        /// <c>vis.x = 165; vis.y = 72</c>. Every coordinate here is relative to that, exactly as the
        /// Oracle's are relative to <c>vis</c>.</para>
        /// </summary>
        public void Build(RectTransform pageRoot)
        {
            if (pageRoot == null)
            {
                Debug.LogError("[PipPageStatView] Build called with no page root. The character sheet " +
                               "will not exist; the device will show an empty screen for page 1.");
                return;
            }

            // Idempotent: a canvas resize re-runs the shell's layout, and a second Build would stack a
            // second copy of every row on top of the first — which reads as doubled text, not an error.
            if (_root != null) return;

            _root = CreateRect("PipStat Page", pageRoot);

            // One scroll relay on the page root, not one per row: Unity's event system walks UP from
            // the raycast hit, so a relay on the parent serves every row and the gaps between them.
            _root.gameObject.AddComponent<ScrollRelay>().Page = this;

            _subTabs.Build(_root, _font, _composition != null ? _composition.subCategoryButton : null);

            // **The one writer of the bar's handler, and it forwards to the page's own event.**
            //
            // The device claims the click by setting this page's `SubPageClicked`, not the bar's — see
            // the property, and PipBuckBootstrapper for why. The lambda reads the property at *invoke*
            // time rather than capturing its value here, so a handler set after Build still takes
            // effect. That matters: Build runs last in PipBuckBootstrapper.RegisterPages.
            //
            // Before this, the bootstrapper wrote the bar's slot directly and Build then overwrote it
            // with a forward to a property nobody ever set — so every sub-tab button was built, laid out,
            // lit, and wired to a null action. A play-test reported exactly that: "skills, perks,
            // effects, health is not clickable".
            _subTabs.SubPageClicked = subPage => SubPageClicked?.Invoke(subPage);

            BuildHeader();
            BuildRows();
            BuildInfoPane();
            _scrollbar.Build(_root, _composition);
            BuildEmptyText();
            BuildBottomText();
            BuildButtons();

            Rebuild();

            // PipPage.as:92 — `this.vis.visible = false;` in the Oracle's page constructor. Every page
            // starts hidden and only PipBuckManager.SetPage reveals one. Nothing in the boot order
            // currently opens the device without going through SetPage, so this is a guard rather than
            // a fix — but a page that built itself visible would draw over the shell's backdrop from
            // the moment the scene loaded, and that reads as "the device is stuck open".
            SetVisible(false);
        }

        // ── Construction ──────────────────────────────────────────────────────

        private void BuildHeader()
        {
            // The header is a ROW, one pitch above row 0 — PipBuckLayout.PageHeaderPosition. It is built
            // with the same helper BuildRows uses, and that is the point: parented straight to the page
            // root it landed on the root's top-left corner, because CreateCell writes y = 0 relative to
            // its parent, and the sub-tab strip sits at PipSubTabBar.TabY = 10 below that same corner. The
            // two rows were drawn on top of each other, which a play-test reported as "key, name, in one
            // level with tabs".
            RectTransform header = CreateRowRect("HeaderRow", PipBuckLayout.PageHeaderPosition(), false);

            _headerName = CreateCell(header, "HeaderName", NameX, NameWidth, HeaderFontSize,
                PfeUiColors.PageR0);
            _headerValue = CreateCell(header, "HeaderValue", ValueXDefault, ValueWidth, HeaderFontSize,
                PfeUiColors.PageR0);
        }

        /// <summary>
        /// One of the page's row rects — a list row <b>and</b> the header row, which is a row like any
        /// other. Shared by <see cref="BuildRows"/> and <see cref="BuildHeader"/> so the two cannot drift
        /// apart again: the version of this code that lived only inside <see cref="BuildRows"/> is what
        /// let the header be built somewhere else entirely.
        /// </summary>
        /// <param name="withHitArea">True for a list row, which needs a transparent raycast target so it
        /// can be clicked and hovered; false for the header, which is a caption and must not swallow the
        /// click meant for the row under it.</param>
        private RectTransform CreateRowRect(string name, Vector2 flash, bool withHitArea)
        {
            Type[] parts = withHitArea
                ? new[] { typeof(RectTransform), typeof(CanvasRenderer), typeof(Image) }
                : new[] { typeof(RectTransform) };

            var go = new GameObject(name, parts);
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(RowWidth, PipBuckLayout.PageRowPitch);
            Place(rect, flash.x, flash.y);
            return rect;
        }

        private void BuildRows()
        {
            for (int row = 0; row < PipStatList.VisibleRows; row++)
            {
                RectTransform rect = CreateRowRect("Row" + row, PipBuckLayout.PageRowPosition(row), true);
                _rowRects[row] = rect;
                _rowGroups[row] = rect.gameObject.AddComponent<CanvasGroup>();

                // The Oracle's row `back` (498), behind everything else in the row. `visPipStatItem`
                // (930) uses the same shared 498 panel as the inventory/quest rows, so the imported
                // inventoryRowBack sprite IS the Oracle's art rather than a stand-in.
                //
                // The width is the art's own 560, not this page's 900-px row rect: the Oracle's band ends
                // just before the scrollbar, which sits at x 600 in page-root coordinates, so a
                // full-width band would run under the bar. 560 is also exactly the span the inventory
                // page's identical art occupies.
                PipRowChrome.AddRowBack(rect, _composition != null ? _composition.inventoryRowBack : null,
                    PipRowChrome.RowBackWidth);

                // A fully transparent Image still receives raycasts in Unity UI, so this is what makes
                // the row hoverable and clickable without drawing anything of its own.
                Image background = rect.GetComponent<Image>();
                background.color = new Color(1f, 1f, 1f, 0f);

                var relay = rect.gameObject.AddComponent<RowRelay>();
                relay.Page = this;
                relay.RowIndex = row;

                _nameCells[row] = CreateCell(rect, "Name", NameX, NameWidth, RowFontSize, PfeUiColors.PageR0);
                _valueCells[row] = CreateCell(rect, "Value", ValueXDefault, ValueWidth, RowFontSize,
                    PfeUiColors.PageR0);

                _rowBars[row] = CreateBar(rect, row);
                _rowIcons[row] = CreateRowIcon(rect);
                CreatePipCells(rect, row);
            }
        }

        /// <summary>
        /// The row's twenty-pip progress clip (sprite 916): twenty 11x21 cells at a 12 px pitch plus
        /// the five black milestone numerals (1..5) over pips 2, 5, 9, 14 and 20.
        /// </summary>
        private void CreatePipCells(RectTransform row, int rowIndex)
        {
            _rowPips[rowIndex] = new Image[PipStatList.MaxSkillLevel];
            _rowPipNumerals[rowIndex] = new Text[PipStatList.MilestonePipIndices.Length];

            for (int i = 0; i < PipStatList.MaxSkillLevel; i++)
            {
                int pipNumber = i + 1;

                var go = new GameObject("p" + pipNumber, typeof(RectTransform), typeof(CanvasRenderer),
                    typeof(Image));
                var rect = (RectTransform)go.transform;
                rect.SetParent(row, false);
                rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(PipWidth, PipHeight);
                rect.anchoredPosition = new Vector2(ProgressX0 + i * PipPitch, -ProgressY);

                Image image = go.GetComponent<Image>();
                image.raycastTarget = false;
                image.preserveAspect = false;
                image.enabled = false;
                _rowPips[rowIndex][i] = image;

                int milestoneNumber = PipStatList.MilestoneNumberFor(pipNumber);
                if (milestoneNumber <= 0) continue;

                var numGo = new GameObject("num" + milestoneNumber, typeof(RectTransform),
                    typeof(CanvasRenderer), typeof(Text));
                var numRect = (RectTransform)numGo.transform;
                numRect.SetParent(row, false);
                AnchorTopLeft(numRect);
                numRect.sizeDelta = new Vector2(MilestoneTextWidth, MilestoneTextHeight);
                Place(numRect, ProgressX0 + i * PipPitch + MilestoneTextXOffset, MilestoneTextY);

                Text text = numGo.GetComponent<Text>();
                text.font = _font;
                text.fontSize = MilestoneFontSize;
                text.color = Color.black;
                text.alignment = TextAnchor.UpperLeft;
                text.horizontalOverflow = HorizontalWrapMode.Overflow;
                text.verticalOverflow = VerticalWrapMode.Overflow;
                text.raycastTarget = false;
                text.text = milestoneNumber.ToString();
                numGo.SetActive(false);
                _rowPipNumerals[rowIndex][milestoneNumber - 1] = text;
            }
        }

        /// <summary>
        /// The row's icon holder — created for every row and left disabled, because the sprite depends
        /// on the row's id and the id is only known at repaint time. Same shape as
        /// <c>PipPageInvView</c>'s <c>trol</c>: centre-registered at the art's own placement, so the
        /// child takes that placement as its <c>anchoredPosition</c> with the one y-negation this file
        /// owns.
        /// </summary>
        private static Image CreateRowIcon(RectTransform row)
        {
            var go = new GameObject("trol", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var rect = (RectTransform)go.transform;
            rect.SetParent(row, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = RowIconSize;
            rect.anchoredPosition = new Vector2(RowIconCentre.x, -RowIconCentre.y);

            Image image = go.GetComponent<Image>();
            image.raycastTarget = false;
            image.enabled = false;
            return image;
        }

        /// <summary>
        /// The page's two frame buttons — <c>vis.butOk</c> and <c>vis.butDef</c>. Both start hidden, as
        /// the Oracle's constructor hides them (<c>PipPageStat.as:63</c>), and
        /// <see cref="RefreshButtons"/> decides which are shown and what they say.
        ///
        /// <para><b>One handler each, and it is the Oracle's <c>transOk</c>/<c>gotoDef</c>.</b> The
        /// Oracle has a single pair of buttons whose meaning depends on <c>page2</c> — accept a skill
        /// allocation on 2, open the picker on 3, commit a perk on 6 — so the port routes them the same
        /// way rather than building three buttons that would each have to be positioned and hidden.</para>
        /// </summary>
        private void BuildButtons()
        {
            _butOk = CreateFrameButton("butOk", PipInfoFrame.ConfirmButtonX, () => TransOk(), out _butOkLabel);
            _butDef = CreateFrameButton("butDef", PipInfoFrame.CancelButtonX,
                GotoDef, out _butDefLabel);

            _butOk.gameObject.SetActive(false);
            _butDef.gameObject.SetActive(false);
        }

        /// <summary>
        /// One button of the frame's pair: the confirm art (symbol 508) with the Oracle's own caption
        /// child over it (<c>vis.butOk.text.text = …</c>, <c>PipPageStat.as:310</c>), because the art is
        /// a blank plate. Falls back to the sub-category sprite when the composition has no confirm art,
        /// which is what page 3 does for the same symbol.
        /// </summary>
        private RectTransform CreateFrameButton(string name, float x, UnityEngine.Events.UnityAction onClick,
            out Text label)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer),
                typeof(Image), typeof(Button));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(PipInfoFrame.ButtonWidth, PipInfoFrame.ButtonHeight);
            Place(rect, x, PipInfoFrame.ButtonY);

            Image background = go.GetComponent<Image>();

            // Symbol 508's exported PNG has the design-time "OK" baked in; the clean plate comes from
            // PipBuckButtonArt so the Oracle's own caption is the only text on the button.
            background.sprite = PipBuckButtonArt.GetSprite();
            background.color = Color.white;

            var labelGo = new GameObject("text", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var labelRect = (RectTransform)labelGo.transform;
            labelRect.SetParent(rect, false);
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = Vector2.zero;
            labelRect.offsetMax = Vector2.zero;

            label = labelGo.GetComponent<Text>();
            label.font = _font;
            label.fontSize = 14;
            label.color = PfeUiColors.PageR0;
            label.alignment = TextAnchor.MiddleCenter;
            label.raycastTarget = false;

            var button = go.GetComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.onClick.AddListener(onClick);

            return rect;
        }

        private Image CreateBar(RectTransform row, int index)
        {
            var go = new GameObject("Bar", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var rect = (RectTransform)go.transform;
            rect.SetParent(row, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(BarWidth, BarHeight);
            rect.anchoredPosition = new Vector2(ValueXDefault, -BarY);

            Image image = go.GetComponent<Image>();
            image.type = Image.Type.Filled;
            image.fillMethod = Image.FillMethod.Horizontal;
            image.fillOrigin = (int)Image.OriginHorizontal.Left;
            image.color = PfeUiColors.PageGreen;
            image.raycastTarget = false;
            image.enabled = false;
            return image;
        }

        private Text CreateCell(RectTransform parent, string name, float x, float width,
            int fontSize, Color colour)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(width, RowTextHeight);
            rect.anchoredPosition = new Vector2(x, -RowTextY);

            Text text = go.GetComponent<Text>();
            text.font = _font;
            text.fontSize = fontSize;
            text.color = colour;
            text.alignment = TextAnchor.MiddleLeft;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.raycastTarget = false;
            text.text = string.Empty;
            return text;
        }

        /// <summary>
        /// The info pane — <c>nazv</c>, the skill illustration <c>skill</c> and <c>info</c>. The page
        /// shares <c>visPipInv</c> (PipPageStat does not set pageClass), so all three are the Oracle's
        /// own children at their own coordinates. Built once, filled per hover.
        /// </summary>
        private void BuildInfoPane()
        {
            _infoName = CreatePaneText("nazv", InfoNameX, InfoNameY, InfoNameWidth, InfoNameHeight,
                InfoNameFontSize, TextAnchor.UpperCenter);

            var skillGo = new GameObject("skill", typeof(RectTransform), typeof(CanvasRenderer),
                typeof(Image));
            var skillRect = (RectTransform)skillGo.transform;
            skillRect.SetParent(_root, false);
            AnchorTopLeft(skillRect);
            skillRect.sizeDelta = new Vector2(InfoSkillWidth, InfoSkillHeight);
            Place(skillRect, InfoSkillX, InfoSkillY);

            _infoSkill = skillGo.GetComponent<Image>();
            _infoSkill.preserveAspect = true;
            _infoSkill.raycastTarget = false;
            _infoSkill.enabled = false;

            _infoText = CreatePaneText("info", InfoTextX, InfoTextDefaultY, InfoTextWidth,
                InfoTextBottom - InfoTextDefaultY, InfoTextFontSize, TextAnchor.UpperLeft);
            _infoText.supportRichText = true;   // the stat block arrives with <color> spans
        }

        /// <summary>A pane text field with its attested top-left and width.</summary>
        private Text CreatePaneText(string name, float x, float y, float width, float height,
            int fontSize, TextAnchor alignment)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(width, height);
            Place(rect, x, y);

            Text text = go.GetComponent<Text>();
            text.font = _font;
            text.fontSize = fontSize;
            text.color = PfeUiColors.PageR0;
            text.alignment = alignment;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.raycastTarget = false;
            text.text = string.Empty;
            return text;
        }

        /// <summary>
        /// Fills the pane for one row, or blanks it when there is nothing to describe.
        /// </summary>
        /// <remarks>
        /// <para><b>The tip follows the sub-page, and the ids are the Oracle's own.</b> A skill row's id
        /// is a skill id (<c>AllData.d.skill</c>), a perk row's is a perk id (<c>AllData.d.perk</c>),
        /// and an effect row's is an effect id (<c>AllData.d.eff</c>) — so the formatter's four <c>tip</c>
        /// arms map one-to-one onto this page's sub-pages. Main and Health describe nothing: those rows
        /// are parameter readouts, not AllData elements, and the formatter would find no element and
        /// return an empty description. Blanks are the honest answer there.</para>
        /// </remarks>
        private void RefreshInfoPane(PipStatRow? row)
        {
            if (_infoName == null || _infoText == null) return;

            if (row == null || string.IsNullOrEmpty(row.Value.Id))
            {
                ClearInfoPane();
                return;
            }

            string tip = TipForSubPage(_subPage);
            if (tip == null)
            {
                ClearInfoPane();
                return;
            }

            string id = row.Value.Id;

            // `PipPageStat.as:569` (Steam): page2 == 2 || 3 || 6 calls setIco(5, id), which shows
            // the matching vskill frame and pushes `info` down to ico.y + 220. A perk without a
            // frame (the five trauma_* perks) takes setIco's catch path: no icon, info at the top.
            Sprite art = PipStatList.UsesVskillIcon(_subPage) ? IconFor(id) : null;
            if (_infoSkill != null)
            {
                _infoSkill.sprite = art;
                _infoSkill.enabled = art != null;
            }

            MoveInfoText(art != null ? InfoTextSkillY : InfoTextDefaultY);

            _infoName.text = row.Value.Name;
            _infoText.text = Describe(tip, id, PipStatList.DescriptionDlvlFor(_subPage));
            _infoPaneId = id;
        }

        private void MoveInfoText(float flashY)
        {
            if (_infoText == null) return;

            // PipPage.as:1238 — `vis.info.height = 680 - this.vis.info.y`.
            _infoText.rectTransform.anchoredPosition = new Vector2(InfoTextX, -flashY);
            _infoText.rectTransform.sizeDelta = new Vector2(InfoTextWidth, InfoTextBottom - flashY);
        }

        private void ClearInfoPane()
        {
            if (_infoName != null) _infoName.text = string.Empty;
            if (_infoText != null) _infoText.text = string.Empty;
            if (_infoSkill != null) _infoSkill.enabled = false;
            MoveInfoText(InfoTextDefaultY);
            _infoPaneId = string.Empty;
        }

        /// <summary>The AllData element family a sub-page's rows belong to, or null for none.</summary>
        private string TipForSubPage(int subPage)
        {
            if (subPage == PipStatList.SkillsSubPage)  return "skill";
            if (subPage == PipStatList.PerksSubPage ||
                subPage == PipStatList.PerkPickSubPage) return "perk";
            if (subPage == PipStatList.EffectsSubPage) return "eff";
            return null;
        }

        /// <summary>
        /// One element's description, through the shared formatter — the same call
        /// <c>PipPageInvView.EffStr</c> makes, which is what keeps the two pages from describing the
        /// same perk differently.
        /// </summary>
        private string Describe(string tip, string id, int dlvl = 0)
        {
            var formatter = new PipEffectDescriptionFormatter(
                stats:         PlayerStatsProvider != null ? PlayerStatsProvider() : null,
                resTxt:        (alias, key, razd) => TextTable != null ? TextTable.Text(alias, key, razd) : string.Empty,
                label:         key => TextTable != null ? TextTable.Pip(key) : PipTextTable.MarkerFor("p", key),
                yellow:        text => PipSharedText.Yel(text),
                red:           text => PipSharedText.Red(text),
                massSpan:      text => PipSharedText.Mass(text),
                hardInventory: HardInventoryProvider,
                allData:       () => PipSharedText.AllData,
                alicorn:       AlicornProvider,
                rainbow:       text => PipSharedText.Rainbow(text));

            return formatter.Describe(tip, id, dlvl);
        }

        private void BuildEmptyText()
        {
            var go = new GameObject("Empty", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(EmptyTextWidth, EmptyTextHeight);
            Place(rect, EmptyTextX, EmptyTextY);

            _emptyText = go.GetComponent<Text>();
            _emptyText.font = _font;
            _emptyText.fontSize = EmptyTextFontSize;
            _emptyText.color = PfeUiColors.PageR0;
            _emptyText.alignment = TextAnchor.UpperLeft;
            _emptyText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _emptyText.raycastTarget = false;
            _emptyText.text = string.Empty;
        }

        private void BuildBottomText()
        {
            var go = new GameObject("bottext", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(BottomTextWidth, BottomTextHeight);
            Place(rect, BottomTextX, BottomTextY);

            _bottomText = go.GetComponent<Text>();
            _bottomText.font = _font;
            _bottomText.fontSize = BottomTextFontSize;
            _bottomText.color = PfeUiColors.PageR0;
            _bottomText.alignment = TextAnchor.UpperLeft;
            _bottomText.supportRichText = true;   // the counts arrive as <color> tags
            _bottomText.raycastTarget = false;
            _bottomText.text = string.Empty;
        }

        // ── Rendering ─────────────────────────────────────────────────────────

        /// <summary>
        /// Re-reads the source and repaints everything — the port of <c>setSubPages</c> plus the row
        /// loop in <c>setStatItems</c>.
        /// </summary>
        public void Rebuild()
        {
            if (_root == null) return;

            _snapshot = _source?.Read() ?? new PipStatSnapshot();

            // The page's pending allocation rides on the snapshot rather than in it: the source knows
            // nothing about a click that has not been committed, and the row builder needs the number.
            // See PipStatSnapshot.PendingSkillLevels.
            _snapshot.PendingSkillLevels = _pendingSkillLevels;
            _snapshot.PendingSkillMinLevels = _skillMinLevels;
            _snapshot.PendingSkillSpent = _pendingSkillSpent;

            _rows.Clear();
            _rows.AddRange(PipStatList.RowsFor(_snapshot, _subPage, TextTable));

            // The Oracle clamps implicitly through the scrollbar's own min/max (PipPage.as:944-949);
            // the port clamps here because a rebuild can shorten the list under a scrolled page — lose
            // a perk and an unclamped offset would show blank rows.
            int maxScroll = PipStatList.MaxScroll(_rows.Count);
            if (_scroll > maxScroll) _scroll = maxScroll;
            if (_scroll < 0) _scroll = 0;

            string empty = PipStatList.EmptyTextFor(_subPage, _snapshot, TextTable);
            bool hasList = empty == null && _rows.Count > 0;

            RefreshSubTabs();
            RefreshHeader(hasList);
            RefreshRows(hasList);
            _scrollbar.Refresh(_rows.Count, PipStatList.VisibleRows, _scroll, maxScroll);
            RefreshEmptyText(empty);
            RefreshBottomText();
            RefreshButtons();
            RefreshTopText();

            // A rebuild means the list itself changed — a sub-page switch, a spent point, a committed
            // perk. The pane is cleared and, if the pointer is still over a row that survived the
            // rebuild, immediately refilled: leaving `_hoveredId` stale with an empty pane made the
            // description vanish after every skill click until the pointer moved to another row.
            string hovered = _hoveredId;
            ClearInfoPane();

            if (!string.IsNullOrEmpty(hovered))
            {
                bool found = false;
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (string.Equals(_rows[i].Id, hovered, StringComparison.Ordinal))
                    {
                        RefreshInfoPane(_rows[i]);
                        found = true;
                        break;
                    }
                }

                if (!found) _hoveredId = string.Empty;
            }
        }

        private void RefreshTopText()
        {
            // `setSubPages` hides the strip at the top of setStatus and then Skills calls
            // `setTopText("infoskills")` (PipPageStat.as:301). The shell resolves the markup.
            TopTextChanged?.Invoke(PipStatList.TopTextFor(_subPage, TextTable));
        }

        private void RefreshSubTabs()
        {
            // The sign markers are the Oracle's setSigns override (PipPageStat.as:453-471): a marker on
            // Skills when a point is unspent, on Perks when a perk point is, and a two- or three-level
            // one on Health as the player's limbs degrade. The values come from the same snapshot the
            // rows do, so the row and its marker can never disagree.
            var signals = new PipSubTabSignals(
                _snapshot.SkillPoints,
                _snapshot.PerkPoints,
                HasVitals(_snapshot),
                LowestVitalFraction(_snapshot),
                false);

            _subTabs.Refresh(PageId, _subPage, TextTable, PipSubTabContext.Default, signals);
        }

        private static bool HasVitals(PipStatSnapshot s) =>
            s?.Vitals != null && s.Vitals.InMaxHp > 0f;

        private static float LowestVitalFraction(PipStatSnapshot s)
        {
            PipStatVitals v = s?.Vitals;
            if (v == null || v.InMaxHp <= 0f) return 1f;

            float lowest = v.HeadHp;
            if (v.TorsoHp < lowest) lowest = v.TorsoHp;
            if (v.LegsHp < lowest) lowest = v.LegsHp;
            if (v.BloodHp < lowest) lowest = v.BloodHp;
            return lowest / v.InMaxHp;
        }

        private void RefreshHeader(bool hasList)
        {
            (string name, string value) = PipStatList.HeaderFor(_subPage, TextTable);

            // PipPageStat.as:60-63 — the header row is hidden when the page has nothing to list,
            // except the picker, whose captions are assigned unconditionally (:411-449).
            bool visible = (name.Length > 0 || value.Length > 0) &&
                           PipStatList.HeaderVisibleFor(_subPage, hasList);
            if (_headerName != null)
            {
                _headerName.text = visible ? name : string.Empty;
                _headerName.gameObject.SetActive(visible);
            }

            if (_headerValue != null)
            {
                _headerValue.text = visible ? value : string.Empty;
                _headerValue.gameObject.SetActive(visible);
                ((RectTransform)_headerValue.transform).anchoredPosition =
                    new Vector2(PipStatList.HeaderValueXFor(_subPage), -RowTextY);
            }
        }

        private void RefreshRows(bool hasList)
        {
            for (int row = 0; row < PipStatList.VisibleRows; row++)
            {
                int entryIndex = hasList
                    ? PipStatList.EntryIndexForRow(row, _rows.Count, _scroll)
                    : -1;

                bool visible = entryIndex >= 0;
                if (_rowRects[row] != null && _rowRects[row].gameObject.activeSelf != visible)
                {
                    _rowRects[row].gameObject.SetActive(visible);
                }

                if (!visible) continue;

                PipStatRow entry = _rows[entryIndex];

                RefreshRow(row, entry);
            }
        }

        private void RefreshRow(int row, PipStatRow entry)
        {
            // A skill row carries NO icon in the Oracle (`visPipStatItem` has only back/nazv/numb/
            // progress/hpbar): the illustration belongs in the info pane's `skill` clip. The perk
            // surfaces (Perks and the picker) show the Steam vskill frames.
            bool showsIcon = _subPage == PipStatList.PerksSubPage ||
                             _subPage == PipStatList.PerkPickSubPage;
            Sprite icon = showsIcon ? IconFor(entry.Id) : null;

            float valueX = ValueColumnX(entry);

            // PipPageStat.as:548-554 — `param1.alpha = 0.4` dims the WHOLE row clip for an
            // ineligible picker candidate. A CanvasGroup covers back, icon, text and bars at once.
            if (_rowGroups[row] != null) _rowGroups[row].alpha = entry.Alpha;

            if (_rowIcons[row] != null)
            {
                _rowIcons[row].sprite = icon;
                _rowIcons[row].enabled = icon != null;
            }

            if (_nameCells[row] != null)
            {
                RectTransform nameRect = (RectTransform)_nameCells[row].transform;
                nameRect.anchoredPosition =
                    new Vector2(icon != null ? NameXWithIcon : NameX, -RowTextY);

                // Keep an icon-bearing name clear of the value column.
                float nameWidth = icon != null
                    ? Mathf.Max(0f, valueX - NameXWithIcon - NameIconGap)
                    : NameWidth;
                nameRect.sizeDelta = new Vector2(nameWidth, RowTextHeight);

                _nameCells[row].text = entry.Name;
                _nameCells[row].color = PfeUiColors.PageR0;
            }

            if (_valueCells[row] != null)
            {
                _valueCells[row].text = entry.Value;
                _valueCells[row].color = PfeUiColors.PageR0;

                // PipPageStat.as:499/509/522/545 — the Oracle moves the value column per sub-page,
                // and on the Skills page per *row* (a post-game skill's value carries a longer
                // string, so it starts further left). The numbers are on the row model.
                ((RectTransform)_valueCells[row].transform).anchoredPosition =
                    new Vector2(valueX, -RowTextY);
            }

            RefreshPips(row, entry);
            RefreshBar(row, entry);
        }

        /// <summary>Where a row's value column sits — the Oracle's per-sub-page (and per-row) x.</summary>
        private float ValueColumnX(PipStatRow entry)
        {
            if (_subPage == PipStatList.EffectsSubPage) return ValueXEffects;

            if (_subPage == PipStatList.SkillsSubPage)
            {
                // `param2.post > 0` moves the value to 215, a regular skill's to 525.
                return entry.IsPost || IsPostSkillRow(entry.Id) ? ValueXPostSkill : ValueXSkill;
            }

            return entry.ValueX > 0f ? entry.ValueX : ValueXDefault;
        }

        private void RefreshPips(int row, PipStatRow entry)
        {
            Image[] pips = _rowPips[row];
            Text[] numerals = _rowPipNumerals[row];
            if (pips == null) return;

            bool show = _subPage == PipStatList.SkillsSubPage && entry.ShowProgress;

            for (int i = 0; i < pips.Length; i++)
            {
                int pipNumber = i + 1;
                Image pip = pips[i];
                if (pip == null) continue;

                if (!show)
                {
                    pip.enabled = false;
                    continue;
                }

                bool milestone = PipStatList.IsMilestonePip(pipNumber);
                PipBuckPipArt.PipFill fill = PipBuckPipArt.FillFor(pipNumber, entry.MinLevel, entry.Level);
                pip.sprite = PipBuckPipArt.GetSprite(milestone, fill);
                pip.enabled = true;
            }

            if (numerals == null) return;
            for (int m = 0; m < numerals.Length; m++)
            {
                Text numeral = numerals[m];
                if (numeral == null) continue;
                bool visible = show;
                if (numeral.gameObject.activeSelf != visible) numeral.gameObject.SetActive(visible);
            }
        }

        /// <summary>
        /// Whether a Skills-page row belongs to a post-game skill. The row id <i>is</i> the skill id
        /// (<c>PipPageStat.as:312</c>), and <c>Pers.skillIsPost</c> is a fixed three-name list — so the
        /// page can answer this without the row carrying a flag.
        /// </summary>
        private static bool IsPostSkillRow(string id)
        {
            return id == "attack" || id == "defense" || id == "knowl";
        }

        private void RefreshBar(int row, PipStatRow entry)
        {
            Image bar = _rowBars[row];
            if (bar == null) return;

            if (!entry.HasBar)
            {
                bar.enabled = false;
                return;
            }

            bar.enabled = true;
            bar.fillAmount = entry.Bar;
            ((RectTransform)bar.transform).anchoredPosition = new Vector2(ValueColumnX(entry), -BarY);
        }

        private void RefreshEmptyText(string empty)
        {
            if (_emptyText == null) return;
            _emptyText.text = empty ?? string.Empty;
        }

        private void RefreshBottomText()
        {
            if (_bottomText == null) return;

            // The Health strip names the medicine of the row the pointer is over, so the hovered id
            // has to reach the builder — it is the Oracle's `infoItemId`, and it is a field of the
            // snapshot rather than a parameter for the same reason the rest of the state is. The
            // picker's selection travels the same way: both are page state the source cannot know.
            _snapshot.HoveredRowId = _hoveredId;
            _snapshot.SelectedPerk = _selectedPerk;
            _bottomText.text = PipStatList.BottomText(_snapshot, _subPage, TextTable);
        }

        /// <summary>
        /// The row's icon, or null when this sub-page has none for it.
        ///
        /// <para><b>Steam's <c>vskill</c> carries both id spaces.</b> The Oracle's clip (symbol 383)
        /// has the sixteen skill frames; the Steam build's (541) has 95 — the same sixteen plus the
        /// seventy-nine perk frames after them. The Steam
        /// <c>PipPageStat.statInfo</c> condition is <c>page2 == 2 || page2 == 3 || page2 == 6</c>
        /// (Skills, Perks, picker), so all three sub-pages show a frame when the id has one. The five
        /// <c>trauma_*</c> perks have no frame; the caller hides the icon for them.</para>
        /// </summary>
        private Sprite IconFor(string id)
        {
            if (_composition == null || string.IsNullOrEmpty(id)) return null;
            if (!PipStatList.UsesVskillIcon(_subPage)) return null;

            if (_subPage == PipStatList.SkillsSubPage) return SkillArtFor(id);

            Sprite[] icons = _composition.perkIcons;
            int index = PipBuckCompositionDefinition.PerkIconIndexFor(id);
            return icons != null && index >= 0 && index < icons.Length ? icons[index] : null;
        }

        /// <summary>
        /// The 254x200 skill illustration from <c>vskill</c> (symbol 383 / Steam 541) for the info
        /// pane's <c>skill</c> clip (<c>PipPageStat.as:571</c> / <c>PipPage.as:1096-1109</c>).
        /// </summary>
        private Sprite SkillArtFor(string id)
        {
            if (_composition == null || string.IsNullOrEmpty(id)) return null;

            Sprite[] icons = _composition.skillIcons;
            int index = PipBuckCompositionDefinition.SkillIconIndexFor(id);
            return icons != null && index >= 0 && index < icons.Length ? icons[index] : null;
        }

        /// <summary>
        /// Shows and captions the frame's two buttons for the current sub-page — the Oracle's own three
        /// rules: <c>selSkill</c> reveals <c>butOk</c> on Skills (<c>PipPageStat.as:749-753</c>), the
        /// Perks branch reveals it only while a perk point is unspent and captions it <c>choose</c>
        /// (<c>:346-350</c>), and the picker shows both with <c>accept</c>/<c>cancel</c>
        /// (<c>:446-448</c>). Every other sub-page hides them, which is what the constructor does
        /// (<c>:63</c>) and what <c>setSubPages</c> re-asserts on each entry.
        /// </summary>
        private void RefreshButtons()
        {
            if (_butOk == null || _butDef == null) return;

            bool showOk = false;
            bool showDef = false;
            string okCaption = string.Empty;
            string defCaption = string.Empty;

            switch (_subPage)
            {
                case PipStatList.SkillsSubPage:
                    // :749-753 — `selSkill` sets `vis.butOk.visible = true` once and never hides it
                    // again until `setStatus`; unspending back to zero leaves the button on screen.
                    showOk = _skillAcceptShown;
                    okCaption = PipStatList.AcceptCaption(TextTable);
                    break;

                case PipStatList.PerksSubPage:
                    showOk = _snapshot != null && _snapshot.PerkPoints > 0;
                    okCaption = PipStatList.ChooseCaption(TextTable);
                    break;

                case PipStatList.PerkPickSubPage:
                    // :886-893 — the picker reveals `butOk` only when a row with alpha >= 1 is clicked;
                    // `butDef` (cancel) and the accept caption are set at entry (:446-448).
                    showOk = !string.IsNullOrEmpty(_selectedPerk);
                    showDef = true;
                    okCaption = PipStatList.AcceptCaption(TextTable);
                    defCaption = PipStatList.CancelCaption(TextTable);
                    break;
            }

            if (_butOkLabel != null) _butOkLabel.text = okCaption;
            if (_butDefLabel != null) _butDefLabel.text = defCaption;

            if (_butOk.gameObject.activeSelf != showOk) _butOk.gameObject.SetActive(showOk);
            if (_butDef.gameObject.activeSelf != showDef) _butDef.gameObject.SetActive(showDef);
        }

        // ── Interaction ───────────────────────────────────────────────────────

        /// <summary>
        /// Enters the level-up perk picker — the Oracle's <c>transOk</c> on the Perks sub-page
        /// (<c>PipPageStat.as:1007-1012</c>), which sets <c>page2 = 6</c>, plays sound 2 and clears the
        /// selection. <b>Not a sub-tab click</b>: there is no button for sub-page 6, and it must not go
        /// through <c>SubPageClick</c>, which would play the wrong sound and re-run the sub-tab rules.
        /// </summary>
        public void OpenPerkPicker()
        {
            _subPage = PipStatList.PerkPickSubPage;
            _scroll = 0;
            _hoveredId = string.Empty;
            _infoPaneId = string.Empty;
            _selectedPerk = string.Empty;
            ClearPendingAllocation();
            Rebuild();
        }

        /// <summary>
        /// Leaves the perk picker — the Oracle's <c>gotoDef</c> (<c>PipPageStat.as:1027-1035</c>):
        /// back to Perks, sound 2.
        /// </summary>
        public void ClosePerkPicker()
        {
            if (_subPage != PipStatList.PerkPickSubPage) return;
            _subPage = PipStatList.PerksSubPage;
            _scroll = 0;
            _hoveredId = string.Empty;
            _infoPaneId = string.Empty;
            _selectedPerk = string.Empty;
            ClearPendingAllocation();
            Rebuild();
        }

        /// <summary>The port of a row's <c>MouseEvent.MOUSE_OVER</c> handler, <c>statInfo</c>.</summary>
        internal void OnRowHover(int rowIndex)
        {
            PipStatRow? row = RowAt(rowIndex);
            if (row == null) return;

            string id = row.Value.Id;
            if (id == _hoveredId && id == _infoPaneId) return;

            _hoveredId = id;

            // The pane fills here rather than in RefreshRows: the Oracle's statInfo is a per-row
            // hover handler (PipPageStat.as:566-573), so the description belongs to the row under
            // the cursor, not to the list.
            RefreshInfoPane(row);

            RowHovered?.Invoke(row.Value);
            RefreshBottomText();
        }

        /// <summary>The port of the row's click handler, <c>itemClick</c> (<c>PipPageStat.as:863-959</c>).</summary>
        /// <param name="rowIndex">Which row clip was hit.</param>
        /// <param name="secondary">
        /// True for the right button. The Oracle's <c>itemRightClick</c> (<c>:961-975</c>) takes a skill
        /// point back, which is the same operation as its ctrl-click arm (<c>:877</c>); a uGUI
        /// <c>PointerEventData</c> carries no modifier keys, so the right button is the port's only
        /// available way to say "take it back" and the ctrl arm is left to the Oracle.
        /// </param>
        internal void OnRowClicked(int rowIndex, bool secondary)
        {
            PipStatRow? row = RowAt(rowIndex);
            if (row == null) return;

            if (ActionsBlocked != null && ActionsBlocked())
            {
                InfoTextRequested?.Invoke("noAct");
                return;
            }

            // PipPageStat.as:872-957 — itemClick has no `page2 == 3` arm: a Perks row is
            // informational only, so a click (or right-click) changes nothing.
            if (_subPage == PipStatList.PerksSubPage) return;

            // The Skills page's click is page state, so the page handles it before consulting any
            // command hook: `selSkill`/`unselSkill` move the page's own copy of the level and nothing
            // reaches Pers until the accept button (:744-768).
            if (_subPage == PipStatList.SkillsSubPage && ToggleSkill(row.Value.Id, secondary)) return;

            // The picker's click is page state too: PipPageStat.as:886-894 sets `selectedPerk` and
            // reveals the accept button.
            if (_subPage == PipStatList.PerkPickSubPage && SelectPerk(row.Value)) return;

            if (RowActivated != null && RowActivated(row.Value)) return;

            // No handler: say what the Oracle would have done, rather than nothing at all. See
            // RowActivated for why the port cannot do it yet.
            string verb;
            switch (_subPage)
            {
                case PipStatList.SkillsSubPage:
                    verb = "spend a skill point on '" + row.Value.Id + "' (PipPageStat.as:872-885)";
                    break;
                case PipStatList.PerkPickSubPage:
                    verb = "select the perk '" + row.Value.Id + "' (PipPageStat.as:886-894)";
                    break;
                case PipStatList.HealthSubPage:
                    verb = "use medicine for '" + row.Value.Id + "' (PipPageStat.as:895-957)";
                    break;
                default:
                    verb = "open the info pane for '" + row.Value.Id + "' (PipPageStat.as:562-742)";
                    break;
            }

            Debug.Log($"[PipPageStatView] Row '{row.Value.Id}' — the Oracle would {verb}, but the port " +
                      "has no RPG command for it. Set RowActivated to supply one.");
        }

        // ── The Skills page's pending allocation (PipPageStat.as:744-768) ─────

        /// <summary>
        /// <c>selSkill</c> / <c>unselSkill</c> — move one point into or out of the page's copy of a
        /// skill level. Nothing is written to the player here; <see cref="CommitSkillSpend"/> is.
        /// </summary>
        /// <returns>Always true when the row is a skill: the click was the page's, whether or not it
        /// changed the allocation, so the caller must not fall through to the "no command" report.</returns>
        private bool ToggleSkill(string skillId, bool unspend)
        {
            if (_snapshot == null) return false;
            if (!TryFindSkill(skillId, out PipStatSkill skill)) return false;

            // :884 / :974 — itemClick and itemRightClick always play `pip.snd(1)`, including a click
            // that hits the cap or the floor and changes nothing.
            SoundRequested?.Invoke(1);

            int level = _pendingSkillLevels.TryGetValue(skillId, out int pending) ? pending : skill.Level;
            int minLevel = _skillMinLevels.TryGetValue(skillId, out int storedMin) ? storedMin : skill.Level;

            if (unspend)
            {
                // :761-768 — `if(this.skills[id].lvl > this.skills[id].minlvl) { --lvl; ++skillPoint; }`.
                if (level <= minLevel) return true;

                if (level - 1 == minLevel)
                {
                    _pendingSkillLevels.Remove(skillId);
                    _skillMinLevels.Remove(skillId);
                }
                else
                {
                    _pendingSkillLevels[skillId] = level - 1;
                }

                _pendingSkillSpent--;
                if (_pendingSkillSpent < 0) _pendingSkillSpent = 0;

                Rebuild();
                return true;
            }

            // :746 — `if(pers.skillIsPost(id) && lvl < Pers.maxPostSkLvl || lvl < this.maxSkLvl)`. The
            // post arm is the wider one, so it dominates: a post skill runs to 100 and a regular one
            // to 20. At the ceiling the Oracle does nothing at all.
            int cap = skill.IsPost ? PipStatList.MaxPostSkillLevel : PipStatList.MaxSkillLevel;
            if (level >= cap) return true;

            // :748-757 — no point left is the one refusal the Oracle announces (`noSkillPoint`).
            if (_pendingSkillSpent >= _snapshot.SkillPoints)
            {
                if (InfoTextRequested != null)
                {
                    InfoTextRequested.Invoke("noSkillPoint");
                }
                else
                {
                    Debug.Log("[PipPageStatView] No skill point left to spend — the Oracle shows " +
                              "`noSkillPoint` here (PipPageStat.as:755). The pending allocation already " +
                              $"claims all {_snapshot.SkillPoints}.");
                }
                return true;
            }

            if (!_skillMinLevels.ContainsKey(skillId)) _skillMinLevels[skillId] = skill.Level;
            _pendingSkillLevels[skillId] = level + 1;
            _pendingSkillSpent++;
            _skillAcceptShown = true;

            Rebuild();
            return true;
        }

        /// <summary>The skill behind an id, from the snapshot the current rows were built from.</summary>
        private bool TryFindSkill(string skillId, out PipStatSkill skill)
        {
            IReadOnlyList<PipStatSkill> skills = _snapshot != null ? _snapshot.Skills : null;
            if (skills != null)
            {
                for (int i = 0; i < skills.Count; i++)
                {
                    if (string.Equals(skills[i].Id, skillId, StringComparison.Ordinal))
                    {
                        skill = skills[i];
                        return true;
                    }
                }
            }

            skill = default;
            return false;
        }

        /// <summary>
        /// Drops the pending allocation without writing anything — the Oracle's implicit rebuild of
        /// <c>this.skills</c> on every entry to the sub-page, which also hides <c>butOk</c> again
        /// (<c>PipPageStat.as:63</c>).
        /// </summary>
        private void ClearPendingAllocation()
        {
            if (_pendingSkillLevels.Count > 0) _pendingSkillLevels.Clear();
            if (_skillMinLevels.Count > 0) _skillMinLevels.Clear();
            _pendingSkillSpent = 0;
            _skillAcceptShown = false;
        }

        /// <summary>
        /// The Skills page's accept — <c>PipPageStat.as:989-1001</c>, the <c>page2 == 2</c> arm of
        /// <c>transOk</c>. Commits every pending delta in one batch, because the Oracle tests the
        /// <i>sum</i> against <c>pers.skillPoint</c> before it writes any of them.
        /// </summary>
        public bool CommitSkillSpend()
        {
            if (_snapshot == null || _pendingSkillSpent <= 0)
            {
                Debug.Log("[PipPageStatView] Accept with nothing allocated — the Oracle only reveals " +
                          "the button after a point is placed (PipPageStat.as:749-753).");
                return false;
            }

            var spends = new List<PipSkillSpend>(_pendingSkillLevels.Count);
            foreach (KeyValuePair<string, int> pair in _pendingSkillLevels)
            {
                if (!TryFindSkill(pair.Key, out PipStatSkill skill)) continue;

                int minLevel = _skillMinLevels.TryGetValue(pair.Key, out int baseline)
                    ? baseline
                    : skill.Level;
                int delta = pair.Value - minLevel;
                if (delta > 0) spends.Add(new PipSkillSpend(pair.Key, delta));
            }

            bool committed = _source != null && _source.TrySpendSkillPoints(spends);

            // `setStatus()` runs either way (:1002): a refused batch still repaints, and the pending
            // copy is rebuilt from `pers` — which, on a refusal, is the unchanged level.
            ClearPendingAllocation();
            Rebuild();

            if (committed)
            {
                SkillsCommitted?.Invoke();
                Debug.Log($"[PipPageStatView] Committed {spends.Count} skill allocation(s) " +
                          "(PipPageStat.as:995-1001).");
            }
            else
            {
                Debug.LogWarning("[PipPageStatView] The skill allocation was refused — it costs more " +
                                 "than the balance, or no skill moved. Nothing was spent.");
            }

            return committed;
        }

        /// <summary>
        /// The frame's accept button — AS3 <c>transOk</c> (<c>PipPageStat.as:981-1024</c>), whose body is
        /// a three-way switch on <c>page2</c>. The port keeps the switch rather than giving each
        /// sub-page its own button, because that is the shape the Oracle's single <c>butOk</c> has.
        /// </summary>
        public bool TransOk()
        {
            if (ActionsBlocked != null && ActionsBlocked())
            {
                InfoTextRequested?.Invoke("noAct");
                return false;
            }

            switch (_subPage)
            {
                case PipStatList.SkillsSubPage:
                    // :999-1001 — commit, `setAll()`, sound 3, save.
                    bool committed = CommitSkillSpend();
                    SoundRequested?.Invoke(3);
                    return committed;

                case PipStatList.PerksSubPage:
                    // :1007-1012 — enter the picker, sound 2, clear the selection.
                    OpenPerkPicker();
                    SoundRequested?.Invoke(2);
                    return true;

                case PipStatList.PerkPickSubPage:
                    // :1013-1022 — commit the perk (or refuse it), leave the picker, sound 3, refresh
                    // the status panel and save. CommitSelectedPerk already raises PerkCommitted, which
                    // is where the device hangs the last two.
                    bool spent = CommitSelectedPerk();
                    SoundRequested?.Invoke(3);
                    return spent;

                default:
                    // The Oracle's `transOk` has no arm for Main, Effects or Health; the button is
                    // hidden there, so this is unreachable rather than a refusal.
                    return false;
            }
        }

        /// <summary>
        /// The frame's cancel button — AS3 <c>gotoDef</c> (<c>PipPageStat.as:1027-1035</c>), which does
        /// one thing: leave the picker. It is not a general "back", and on any other sub-page the button
        /// is hidden.
        /// </summary>
        public void GotoDef()
        {
            if (_subPage != PipStatList.PerkPickSubPage) return;

            ClosePerkPicker();
            SoundRequested?.Invoke(2);
        }

        /// <summary>
        /// The picker's row click — <c>PipPageStat.as:886-894</c>: <c>if(alpha &gt;= 1)</c> then
        /// <c>selectedPerk = id</c> and the accept button appears.
        ///
        /// <para><b>The alpha guard <i>is</i> the eligibility rule, and it has already run.</b>
        /// <c>setStatItem</c> dims a candidate the player cannot take yet to <c>alpha = 0.4</c>
        /// (<c>:550-553</c>) and this handler refuses anything below 1 — so
        /// <see cref="PipStatRow.Alpha"/> decides, and re-deriving eligibility here would be a second
        /// copy of a rule the model already applied.</para>
        ///
        /// <para><b>Where the commit happens.</b> The Oracle applies the pick through its accept button
        /// (<c>butOk</c> → <c>transOk</c>, <c>:1013-1022</c>), which is <see cref="TransOk"/>; the pick
        /// itself only reveals that button and sets <c>selectedPerk</c>. A second click on the same row
        /// does <i>not</i> commit — the Oracle would simply set the same id again — so the port does not
        /// either, now that the button exists.</para>
        ///
        /// <para>Always returns true: the click has been handled, whether or not it changed anything,
        /// so the caller must not fall through to the "no command" report.</para>
        /// </summary>
        private bool SelectPerk(PipStatRow row)
        {
            // :883 / :893 — `pip.snd(1)` plays on every picker click, including a dimmed row.
            SoundRequested?.Invoke(1);

            // :887-888 — a dimmed row cannot be picked. Silent, exactly as the Oracle is.
            if (row.Alpha < 1f) return true;

            _selectedPerk = row.Id;

            // :889-891 — `vis.butOk.visible = true` and the bottom strip switches from the instruction
            // to the perk's name. The button's own visibility is derived in RefreshButtons, so the two
            // cannot disagree about whether the page is in a committable state.
            RefreshBottomText();
            RefreshButtons();

            Debug.Log($"[PipPageStatView] Perk '{row.Id}' picked (PipPageStat.as:886-894). " +
                      "The accept button commits it.");

            return true;
        }

        /// <summary>
        /// Commits the picker's selection — the body of AS3 <c>PipPageStat.as:1007-1012</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The Oracle's rule, term for term.</b> <c>if(this.selectedPerk != "" &amp;&amp;
        /// this.pers.perkPoint &gt; 0) this.pers.addPerk(this.selectedPerk, true);</c> — and then
        /// <c>page2 = 3</c>, which runs <b>unconditionally</b>, so a refused pick still leaves the
        /// picker.</para>
        ///
        /// <para><b>The <c>true</c> is load-bearing, and it is why this goes through the source rather
        /// than calling <c>AddPerk</c> with one argument.</b> The one-argument form is the Oracle's
        /// default and is <b>free</b> — it is what a script's <c>perk</c> action uses
        /// (<c>Script.as:327</c>). The picker's form charges. A commit that used the free form would
        /// hand the player every perk in the game.</para>
        ///
        /// <para><b>Why it is a method and not a button handler.</b> The Oracle's accept is the frame's
        /// <c>butOk</c>; the port builds it (<see cref="BuildButtons"/>) and routes it through
        /// <see cref="TransOk"/>, which is the Oracle's own handler name. Exposing the commit on its own
        /// as well means the device — or a debug overlay — can apply a pick without a pointer.</para>
        /// </remarks>
        public bool CommitSelectedPerk()
        {
            string picked = _selectedPerk;
            bool committed = !string.IsNullOrEmpty(picked) && _source != null && _source.TryCommitPerk(picked);

            // `page2 = 3` runs either way (:1018-1019) — an empty selection or a refused pick still
            // leaves the picker.
            _selectedPerk = string.Empty;
            _subPage = PipStatList.PerksSubPage;
            _scroll = 0;
            _hoveredId = string.Empty;
            _infoPaneId = string.Empty;
            Rebuild();

            // `pip.setRPanel(); World.w.saveGame();` run unconditionally after the page switch
            // (:1020-1022), even when nothing was committed; the device hangs the monitor refresh
            // and the save off this callback.
            PerkCommitted?.Invoke(picked);

            if (committed)
            {
                Debug.Log($"[PipPageStatView] Spent a perk point on '{picked}' " +
                          "(PipPageStat.as:1016-1018).");
            }
            else if (string.IsNullOrEmpty(picked))
            {
                Debug.Log("[PipPageStatView] Accept with no perk selected — leaving the picker " +
                          "(PipPageStat.as:1015-1019).");
            }
            else
            {
                Debug.LogWarning($"[PipPageStatView] '{picked}' was picked but not applied — no perk " +
                                 "point to spend, or it is already at its rank ceiling. The Oracle " +
                                 "closes the picker here regardless (:1018).");
            }

            return committed;
        }

        /// <summary>Scrolls the list. Positive moves the window down the list.</summary>
        public void ScrollRows(int delta)
        {
            if (delta == 0) return;

            int next = Mathf.Clamp(_scroll + delta, 0, PipStatList.MaxScroll(_rows.Count));
            if (next == _scroll) return;

            _scroll = next;
            Rebuild();
        }

        /// <summary>The row shown at a row-clip index, or null when that clip is empty.</summary>
        private PipStatRow? RowAt(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= PipStatList.VisibleRows) return null;
            if (_rowRects[rowIndex] == null || !_rowRects[rowIndex].gameObject.activeSelf) return null;

            int entryIndex = PipStatList.EntryIndexForRow(rowIndex, _rows.Count, _scroll);
            if (entryIndex < 0 || entryIndex >= _rows.Count) return null;

            return _rows[entryIndex];
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static RectTransform CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = Vector2.zero;
            rect.anchoredPosition = Vector2.zero;
            return rect;
        }

        /// <summary>
        /// Top-left anchoring, because every coordinate in this file is a Flash coordinate: the Oracle
        /// measures from the page clip's top-left corner with +y pointing <b>down</b>.
        /// </summary>
        private static void AnchorTopLeft(RectTransform rect)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
        }

        /// <summary>
        /// Places a child at a Flash coordinate. The single y-negation for this file — see
        /// <c>PipAnchor.ToUnityAnchoredPosition</c>, the same flip the shell and the inventory page use.
        /// </summary>
        private static void Place(RectTransform rect, float flashX, float flashY)
        {
            rect.anchoredPosition = new Vector2(flashX, -flashY);
        }

        // ── Event relays ──────────────────────────────────────────────────────
        //
        // Unity delivers pointer and scroll callbacks to a COMPONENT, and this page is a plain class,
        // so these two thin components exist to hand the event straight back. They hold no state and
        // decide nothing — every rule stays in the page, which is the half that can be tested.

        private sealed class RowRelay : MonoBehaviour, IPointerEnterHandler, IPointerClickHandler
        {
            public PipPageStatView Page;
            public int RowIndex;

            public void OnPointerEnter(PointerEventData eventData) => Page?.OnRowHover(RowIndex);

            // uGUI raises this for both buttons and puts which one in `eventData.button`; the page
            // needs the distinction because the Oracle's right-click is `unselSkill` (:961-975).
            public void OnPointerClick(PointerEventData eventData) =>
                Page?.OnRowClicked(RowIndex,
                    eventData.button == PointerEventData.InputButton.Right);
        }

        private sealed class ScrollRelay : MonoBehaviour, IScrollHandler
        {
            public PipPageStatView Page;

            public void OnScroll(PointerEventData eventData)
            {
                // Unity: wheel up is a positive y. Flash: wheel up is a positive delta, and the Oracle
                // decrements the scroll position for it (PipPage.as:1674-1677). So a positive Unity y
                // is -1 row here.
                Page?.ScrollRows(eventData.scrollDelta.y > 0f ? -1 : 1);
            }
        }
    }
}
