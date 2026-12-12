using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;
using PFE.UI.Common;

namespace PFE.UI.PipBuck.Pages
{
    /// <summary>
    /// Which way a row transfer moves — the two halves of the Oracle's <c>chKol</c> the click
    /// gestures map to.
    /// </summary>
    public enum PipVaultTransfer
    {
        /// <summary>The Oracle's <c>itemClick</c> without ctrl (<c>PipPageVault.as:221-235</c>): the
        /// whole carried stack moves to the vault (<c>chKol(int.MAX_VALUE)</c>).</summary>
        PutToVault,

        /// <summary>The Oracle's <c>itemRightClick</c> (and ctrl-click, :223-225): everything stored
        /// moves back to the bag (<c>chKol(0)</c>).</summary>
        TakeFromVault,
    }

    /// <summary>
    /// The bottom strip's inputs — the Oracle's <c>World.w.hardInv</c> gate and
    /// <c>inv.retMass(page2)</c> pair (<c>Invent.as:1504-1526</c>), gathered like
    /// <see cref="PipInventoryFooter"/> so the view refreshes from one provider.
    /// </summary>
    public struct PipVaultFooter
    {
        /// <summary>Oracle <c>World.w.hardInv</c> — the strip exists only in hard mode.</summary>
        public bool HardInventory;

        /// <summary>The category's carried mass — AS3 <c>inv.mass[page2]</c>.</summary>
        public float Mass;

        /// <summary>The category's ceiling — AS3 <c>pers["maxm" + page2]</c>.</summary>
        public float Max;
    }

    /// <summary>
    /// The vault page — <b>page 9</b> of the device, the port of <c>fe.inter.PipPageVault</c>.
    ///
    /// <para><b>Three sub-tabs, the Oracle's <c>page2</c> as <c>invCat</c>.</b> The constructor hides
    /// sub-tabs 4 and 5 (<c>PipPageVault.as:24</c>), so the page lists Equipment / Ammunition / Stuff
    /// (<c>vault1..vault3</c> in the document) — the storage categories the mass system already uses,
    /// not the inventory page's five. Weapons and armour take the Equipment tab: the Oracle's vault
    /// walk never lists them, but this page's transfer role covers them, one row per id with the
    /// carried/stored pair acting as the 1/0 split of an instance.</para>
    ///
    /// <para><b>Why a plain class and not a <c>MonoBehaviour</c></b> — the same reason as
    /// <see cref="PipPageInvView"/>: the page's state is worth testing, and a test that needs a
    /// <c>RectTransform</c> cannot run in this project. The branches live in <see cref="PipVaultList"/>;
    /// this class is the plumbing that draws them.</para>
    ///
    /// <para><b>The NumericStepper is a named gap.</b> The Oracle's row carries a stepper with
    /// <c>maximum = kol + vault</c> and <c>value = vault</c> (<c>PipPageVault.as:161-162</c>), so any
    /// split is one drag. The port moves whole stacks by click — left puts all, right (or ctrl-left)
    /// takes all (<c>:221-244</c>) — and renders the stored count as a column; the clamp arithmetic
    /// that would back the stepper lives in <see cref="PipVaultLogic.ClampedDelta"/> either way.</para>
    /// </summary>
    public sealed class PipPageVaultView : IPipPage
    {
        /// <summary>The Oracle's page index for the vault — <c>pages[9]</c> (<c>PipBuck.as:111</c>).</summary>
        public const int VaultPageId = 9;

        /// <summary>The five visible columns: nazv, kol, mass, mass2, stored.</summary>
        private const int ColumnCount = 5;

        // ── Row geometry ──────────────────────────────────────────────────────
        //
        // PORT-CHOSEN, from the inventory row's attested placements (PipPageInvView): the vault row
        // symbol (visPipVaultItem) was never dumped from the SWF, so the three columns the two rows
        // share (nazv, kol, mass) reuse page 2's numbers and mass2/stored continue rightward in the
        // same rhythm. A wrong number here is a layout choice, not an oracle divergence.

        private static readonly float[] ColumnX = { 58.5f, 211.5f, 347.4f, 408.4f, 480f };
        private static readonly float[] ColumnWidth = { 283.5f, 124.5f, 55.5f, 63.45f, 63.45f };
        private static readonly bool[] ColumnRight = { false, true, false, true, true };

        private static readonly Vector2 RowHitSize = new Vector2(560f, PipBuckLayout.PageRowPitch);

        private const float RowTextY = 3f;
        private const float RowTextHeight = 21.9f;
        private const int RowFontSize = 16;

        private const float BottomTextX = 19.5f;
        private const float BottomTextY = 653.1f;
        private const float BottomTextWidth = 872.5f;

        private const float EmptyTextX = 19.5f;
        private const float EmptyTextY = 86.2f;
        private const float EmptyTextWidth = 569.45f;

        // ── Wiring ────────────────────────────────────────────────────────────

        private readonly PipBuckViewModel _viewModel;
        private readonly IPipVaultSource _source;

        private PipBuckCompositionDefinition _composition;
        private Font _font;

        /// <summary>The bottom strip's inputs — <c>inv.retMass(page2)</c> and the ceiling, or default
        /// for a page with no inventory behind it.</summary>
        public Func<PipVaultFooter> FooterProvider { get; set; }

        /// <summary>The Oracle's localisation document — sub-tab captions (<c>vault1..3</c>), the four
        /// column headings (<c>ii2/ii7/ii8/ii9</c>, <c>PipPageVault.as:50-55</c>), the strip caption
        /// (<c>allmassN</c>) and the empty-list notice (<c>emptyinv</c>).</summary>
        public PipTextTable TextTable { get; set; }

        /// <summary>
        /// What a row click does — the Oracle's <c>itemClick</c>/<c>itemRightClick</c>
        /// (<c>PipPageVault.as:221-244</c>). The page does not call into <see cref="VaultStorage"/>
        /// itself: the transfer is a write through the live bag, which the device owns (see
        /// <c>PipPageInvView.RowActivated</c>). Returning <c>true</c> means "moved" — the page raises
        /// <see cref="TransferCommitted"/> and repaints; <c>false</c> is the refusal path (equipped
        /// gear, empty side), which the handler has already logged.
        /// </summary>
        public Func<PipVaultRow, PipVaultTransfer, bool> RowActivated { get; set; }

        /// <summary>
        /// What the "to vault" button does — <c>transOk</c> → <c>sbrosHlam</c>
        /// (<c>PipPageVault.as:274-311</c>), visible only on the Ammunition and Stuff sub-pages
        /// (<c>:113-117</c>). The row selection is <see cref="PipVaultList.DumpIds"/>; this is the
        /// write.
        /// </summary>
        public Func<bool> DumpClicked { get; set; }

        /// <summary>The device's handler for a sub-tab press (PipPage.page2Click plays sound 2) —
        /// claimed on the page, like every other page's. See <c>PipBuckManager.SubPageClick</c>.</summary>
        public Action<int> SubPageClicked { get; set; }

        /// <summary>
        /// The Oracle's tail on a moved row: <c>pip.snd(1); showBottext(); pip.setRPanel();</c>
        /// (<c>PipPageVault.as:231-233</c>). The sound and the monitor belong to the device, so the
        /// page raises and the bootstrapper plays/refreshes.
        /// </summary>
        public Action TransferCommitted { get; set; }

        // ── Built objects ─────────────────────────────────────────────────────

        private RectTransform _root;
        private readonly PipSubTabBar _subTabs = new PipSubTabBar();
        private readonly PipRowChrome.Scrollbar _scrollbar = new PipRowChrome.Scrollbar();

        private readonly RectTransform[] _rowRects = new RectTransform[PipBuckLayout.PageRowCount];
        private readonly Image[] _rowFrames = new Image[PipBuckLayout.PageRowCount];
        private readonly Image[] _rowIcons = new Image[PipBuckLayout.PageRowCount];

        /// <summary>Flat: cell <c>row * ColumnCount + column</c>.</summary>
        private readonly Text[] _cells = new Text[PipBuckLayout.PageRowCount * ColumnCount];

        private Text[] _headerCells;
        private Text _emptyText;
        private Text _bottomText;
        private Button _dumpButton;
        private Text _dumpLabel;

        // ── State ─────────────────────────────────────────────────────────────

        private int _subPage = PipVaultList.EquipmentSubPage;
        private int _scroll;

        public PipPageVaultView(PipBuckViewModel viewModel, IPipVaultSource source)
        {
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            _source = source;
        }

        // ── IPipPage ──────────────────────────────────────────────────────────

        public int PageId => VaultPageId;

        /// <summary>True: this page has content. The shell's "not implemented" notice stays hidden.</summary>
        public bool IsImplemented => true;

        /// <summary>The sub-page currently listed — the Oracle's <c>page2</c>, 1..3.</summary>
        public int SubPage => _subPage;

        /// <summary>The scroll offset, in rows.</summary>
        public int ScrollOffset => _scroll;

        public void Configure(PipBuckCompositionDefinition composition, Font font)
        {
            _composition = composition;
            _font = font;
        }

        /// <summary>
        /// The port of <c>PipPage.setStatus</c> — the same contract as
        /// <see cref="PipPageInvView.SetStatus"/>: a non-zero argument selects the sub-page and
        /// resets the scroll; <c>0</c> leaves both where they were (a plain <c>onoff(9)</c> relies on
        /// it).
        /// </summary>
        public void SetStatus(int subPage)
        {
            if (subPage > 0)
            {
                _subPage = Mathf.Clamp(subPage, 1, PipVaultList.SubPageCount);
                _scroll = 0;
            }

            Rebuild();
        }

        public void SetVisible(bool visible)
        {
            if (_root == null) return;
            if (_root.gameObject.activeSelf != visible)
            {
                _root.gameObject.SetActive(visible);
            }
        }

        /// <summary>One 30 Hz interface tick — the vault page has no per-tick state (no hover dwell).</summary>
        public void Step() { }

        public void Build(RectTransform pageRoot)
        {
            if (pageRoot == null)
            {
                Debug.LogError("[PipPageVaultView] Build called with no page root. The vault page " +
                               "will not exist; the device will show an empty screen for page 9.");
                return;
            }

            // Idempotent, for the same reason PipPageInvView.Build is.
            if (_root != null) return;

            _root = CreateRect("PipVault Page", pageRoot);

            // One relay on the parent serves every row and the gaps between them — see
            // PipPageInvView.Build for the event-system walk-up argument.
            _root.gameObject.AddComponent<ScrollRelay>().Page = this;

            BuildSubTabs();
            BuildHeader();
            BuildRows();
            _scrollbar.Build(_root, _composition);
            BuildDumpButton();
            BuildEmptyText();
            BuildBottomText();

            Rebuild();
        }

        // ── Construction ──────────────────────────────────────────────────────

        private void BuildSubTabs()
        {
            _subTabs.Build(_root, _font,
                _composition != null ? _composition.subCategoryButton : null);
            _subTabs.SubPageClicked = subPage => SubPageClicked?.Invoke(subPage);
        }

        private void BuildHeader()
        {
            _headerCells = new Text[ColumnCount];

            RectTransform header = CreateRowRect("HeaderRow", PipBuckLayout.PageHeaderPosition());

            for (int column = 0; column < ColumnCount; column++)
            {
                _headerCells[column] = CreateCell(header, "Header" + column, column,
                    RowFontSize, PfeUiColors.PageYellow);
            }
        }

        private RectTransform CreateRowRect(string name, Vector2 flash)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = RowHitSize;
            Place(rect, flash.x, flash.y);

            Image hit = go.GetComponent<Image>();
            hit.color = new Color(1f, 1f, 1f, 0f);
            hit.raycastTarget = true;

            return rect;
        }

        private void BuildRows()
        {
            for (int row = 0; row < PipBuckLayout.PageRowCount; row++)
            {
                RectTransform rect = CreateRowRect("Row" + row, PipBuckLayout.PageRowPosition(row));
                _rowRects[row] = rect;

                var relay = rect.gameObject.AddComponent<RowRelay>();
                relay.Page = this;
                relay.RowIndex = row;

                for (int column = 0; column < ColumnCount; column++)
                {
                    _cells[row * ColumnCount + column] = CreateCell(rect, "Col" + column, column,
                        RowFontSize, PfeUiColors.PageR0);
                }

                _rowIcons[row] = CreateRowArt(rect, "trol", null, RowIconSize, RowIconCentre);
                _rowIcons[row].raycastTarget = false;

                _rowFrames[row] = CreateRowArt(rect, "ramka",
                    _composition != null ? _composition.inventoryRowFrame : null,
                    RowFrameSize, RowFrameCentre);
                _rowFrames[row].raycastTarget = false;
                _rowFrames[row].enabled = false;   // lit per row by RefreshRows for the equipped entry
            }
        }

        private static readonly Vector2 RowIconCentre = new Vector2(45f, 12f);
        private static readonly Vector2 RowIconSize = new Vector2(20f, 19f);
        private static readonly Vector2 RowFrameSize = new Vector2(559f, 26f);
        private static readonly Vector2 RowFrameCentre = new Vector2(277.9f, 12f);

        private static Image CreateRowArt(RectTransform parent, string name, Sprite sprite,
            Vector2 size, Vector2 centre)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = new Vector2(centre.x, -centre.y);

            Image image = go.GetComponent<Image>();
            image.sprite = sprite;
            image.color = Color.white;
            return image;
        }

        private Text CreateCell(RectTransform parent, string name, int column,
            int fontSize, Color colour)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(ColumnWidth[column], RowTextHeight);
            rect.anchoredPosition = new Vector2(ColumnX[column], -RowTextY);

            Text text = go.GetComponent<Text>();
            text.font = _font;
            text.fontSize = fontSize;
            text.color = colour;
            text.alignment = ColumnRight[column] ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft;
            text.horizontalOverflow = column == 0 ? HorizontalWrapMode.Wrap : HorizontalWrapMode.Overflow;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.raycastTarget = false;
            text.text = string.Empty;
            return text;
        }

        /// <summary>
        /// The "to vault" button — the Oracle's <c>butOk</c> with the <c>tovault</c> caption
        /// (<c>PipPageVault.as:113-117</c>), visible only on the Ammunition and Stuff sub-pages.
        /// </summary>
        private void BuildDumpButton()
        {
            var go = new GameObject("DumpButton", typeof(RectTransform), typeof(CanvasRenderer),
                typeof(Image), typeof(Button));
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            AnchorTopLeft(rect);
            rect.sizeDelta = new Vector2(150f, 32f);
            Place(rect, 452f, 615f);

            Image background = go.GetComponent<Image>();
            background.sprite = _composition != null ? _composition.subCategoryButton : null;
            background.color = Color.white;

            var labelGo = new GameObject("Label", typeof(RectTransform), typeof(CanvasRenderer),
                typeof(Text));
            var labelRect = (RectTransform)labelGo.transform;
            labelRect.SetParent(rect, false);
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = Vector2.zero;
            labelRect.offsetMax = Vector2.zero;

            _dumpLabel = labelGo.GetComponent<Text>();
            _dumpLabel.font = _font;
            _dumpLabel.fontSize = 15;
            _dumpLabel.color = PfeUiColors.PageR0;
            _dumpLabel.alignment = TextAnchor.MiddleCenter;
            _dumpLabel.raycastTarget = false;

            var button = go.GetComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.onClick.AddListener(OnDumpClicked);

            _dumpButton = button;
        }

        private void BuildEmptyText()
        {
            _emptyText = CreatePaneText("emptytext", EmptyTextX, EmptyTextY, EmptyTextWidth, 71f,
                14, TextAnchor.UpperLeft);
        }

        private void BuildBottomText()
        {
            _bottomText = CreatePaneText("bottext", BottomTextX, BottomTextY, BottomTextWidth, 23f,
                18, TextAnchor.UpperLeft);
            _bottomText.supportRichText = true;   // the mass total arrives as a <color> tag
        }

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

        // ── Rendering ─────────────────────────────────────────────────────────

        /// <summary>Re-reads the source and repaints everything — the port of <c>setSubPages</c>.</summary>
        public void Rebuild()
        {
            if (_root == null) return;

            bool showHidden = _viewModel != null && _viewModel.ShowHidden.Value;

            IReadOnlyList<PipVaultEntry> entries = _source != null ? _source.Read() : null;
            List<PipVaultRow> rows = PipVaultList.RowsFor(entries, _subPage, showHidden);

            int maxScroll = PipInventoryList.MaxScroll(rows.Count, PipBuckLayout.PageRowCount);
            if (_scroll > maxScroll) _scroll = maxScroll;
            if (_scroll < 0) _scroll = 0;

            _subTabs.Refresh(PageId, _subPage, TextTable, PipSubTabContext.Default, PipSubTabSignals.None);
            RefreshHeader(rows.Count > 0);
            RefreshRows(rows);
            _scrollbar.Refresh(rows.Count, PipBuckLayout.PageRowCount, _scroll, maxScroll);
            RefreshEmptyText(rows.Count == 0);
            RefreshBottomText();
            RefreshDumpButton();
        }

        private void RefreshHeader(bool listHasRows)
        {
            if (_headerCells == null) return;

            string[] captions = HeaderCaptions();
            for (int column = 0; column < ColumnCount; column++)
            {
                if (_headerCells[column] == null) continue;
                _headerCells[column].text = listHasRows ? captions[column] : string.Empty;
            }
        }

        /// <summary>The Oracle's captions resolved through the document; the readable words are the
        /// no-document fallback. Same honest-choice split as <see cref="PipPageInvView"/>.</summary>
        ///
        /// <para><b>Four of the five columns are titled, and that is the Oracle's shape.</b>
        /// <c>PipPageVault.as:50-55</c> writes four header cells — <c>ii2</c> nazv, <c>ii7</c> kol,
        /// <c>ii8</c> mass, <c>ii9</c> mass2. The fifth column is the NumericStepper, which has no
        /// caption at all, so it stays blank: the same "deliberately blank column" page 2 expresses
        /// as an empty key (<see cref="PipInventoryList.HeaderKeysFor"/> returns <c>""</c> for
        /// armour's unused slots). <see cref="PipVaultList.HeaderKeys"/> is pinned to those four by
        /// <c>PipVaultListTests.HeaderKeys_AreTheOraclesFourColumns</c>.</para>
        ///
        /// <para><b>Why the loop is clamped.</b> Looping to <see cref="ColumnCount"/> read
        /// <c>keys[4]</c>/<c>labels[4]</c> past the end of a four-element array and threw
        /// <c>IndexOutOfRangeException</c> from <c>PipBuckBootstrapper.Start</c> — a boot abort that
        /// happened before the netcheck session could open, so every replication assertion went red
        /// for a reason that had nothing to do with replication.</para>
        private string[] HeaderCaptions()
        {
            string[] captions = new string[ColumnCount];
            string[] keys = PipVaultList.HeaderKeys;
            string[] labels = PipVaultList.HeaderLabels;

            // The titled columns are the ones both arrays carry — never more than the row draws.
            int titled = Math.Min(ColumnCount, Math.Min(keys.Length, labels.Length));

            for (int column = 0; column < ColumnCount; column++)
            {
                // Past the Oracle's titled columns: the stepper's column, captioned by nothing.
                if (column >= titled)
                {
                    captions[column] = string.Empty;
                    continue;
                }

                if (TextTable != null && !TextTable.IsEmpty && TextTable.TryGet("p", keys[column], 0, out string localised))
                {
                    captions[column] = localised;
                }
                else
                {
                    captions[column] = labels[column];
                }
            }

            return captions;
        }

        private void RefreshRows(List<PipVaultRow> rows)
        {
            for (int row = 0; row < PipBuckLayout.PageRowCount; row++)
            {
                int entryIndex = PipInventoryList.EntryIndexForRow(
                    row, rows.Count, _scroll, PipBuckLayout.PageRowCount);

                bool visible = entryIndex >= 0;

                if (_rowRects[row] != null && _rowRects[row].gameObject.activeSelf != visible)
                {
                    _rowRects[row].gameObject.SetActive(visible);
                }

                if (!visible) continue;

                PipVaultRow entry = rows[entryIndex];

                SetCell(row, 0, entry.Name);
                SetCell(row, 1, entry.Carried);
                SetCell(row, 2, entry.Mass);
                SetCell(row, 3, entry.Mass2);
                SetCell(row, 4, entry.Stored);

                // PipPageVault.as:153-156 — a row the bag holds none of draws its name at half alpha.
                // The port has no per-field alpha, so the dimming is the page's dark colour, the same
                // substitution the inventory page makes for an unavailable weapon.
                Text nameCell = Cell(row, 0);
                if (nameCell != null)
                {
                    nameCell.color = entry.Dimmed ? PfeUiColors.PageDark : PfeUiColors.PageR0;
                }

                if (_rowIcons[row] != null)
                {
                    int iconIndex = PipBuckCompositionDefinition.InventoryRowIconIndexFor(entry.Category);
                    Sprite[] icons = _composition != null ? _composition.inventoryRowIcons : null;
                    _rowIcons[row].sprite = icons != null && iconIndex < icons.Length
                        ? icons[iconIndex]
                        : null;
                }

                // The ramka marks the equipped weapon or armour — the inventory page's rule.
                if (_rowFrames[row] != null)
                {
                    _rowFrames[row].enabled = entry.Equipped;
                }
            }
        }

        private void RefreshEmptyText(bool isEmpty)
        {
            if (_emptyText == null) return;

            // The page inherits the device's empty-list notice (the Oracle's emptytext is set by the
            // base page's setStatus); with no document the port's own word, as on page 2.
            if (!isEmpty)
            {
                _emptyText.text = string.Empty;
                return;
            }

            _emptyText.text = TextTable != null && TextTable.TryGet("p", "emptyinv", 0, out string localised)
                ? localised
                : "EMPTY";
        }

        private void RefreshBottomText()
        {
            if (_bottomText == null) return;

            PipVaultFooter footer = FooterProvider != null ? FooterProvider() : default;

            // PipPageVault.as:122-132 — the strip is the category mass and NOTHING else (page 2's
            // caps line does not appear on this page), and only in hard mode; with the flag off the
            // Oracle assigns "" and the strip stays blank.
            if (!footer.HardInventory)
            {
                _bottomText.text = string.Empty;
                return;
            }

            string label = TextTable != null
                ? TextTable.Pip("allmass" + _subPage)
                : string.Empty;

            _bottomText.text = PipVaultList.BottomText(footer.Mass, footer.Max, label);
        }

        private void RefreshDumpButton()
        {
            if (_dumpButton == null) return;

            // PipPageVault.as:113-117 — butOk exists only on the Ammunition and Stuff sub-pages.
            bool visible = _subPage == PipVaultList.AmmunitionSubPage
                           || _subPage == PipVaultList.StuffSubPage;
            if (_dumpButton.gameObject.activeSelf != visible)
            {
                _dumpButton.gameObject.SetActive(visible);
            }

            if (!visible) return;

            if (_dumpLabel != null)
            {
                _dumpLabel.text = TextTable != null && TextTable.TryGet("p", "tovault", 0, out string localised)
                    ? localised
                    : "TO VAULT";
            }
        }

        // ── Events ────────────────────────────────────────────────────────────

        /// <summary>The port of the Oracle's click pair (<c>PipPageVault.as:221-244</c>): a plain
        /// left click stashes the whole carried stack; a right click — or a ctrl-left-click, the
        /// Oracle's own alias — takes the whole stored stack back.</summary>
        internal void OnRowClicked(int rowIndex, PointerEventData eventData)
        {
            if (_viewModel != null && _viewModel.NoAct.Value)
            {
                Debug.Log("[PipPageVaultView] Transfers are refused: the Oracle's `noAct` is set " +
                          "(PipPageInv.as:534-538 gates every PipPage click).");
                return;
            }

            PipVaultRow? row = RowAt(rowIndex);
            if (row == null) return;

            bool take = eventData != null
                        && eventData.button == PointerEventData.InputButton.Right;
            if (!take && eventData != null && eventData.button == PointerEventData.InputButton.Left)
            {
                // The Oracle's ctrl branch (PipPageVault.as:223-225) routes a ctrl-click to the
                // take-all path. The new Input System carries the modifier; absent keyboard (a
                // fixture) is "not pressed".
                var keyboard = UnityEngine.InputSystem.Keyboard.current;
                take = keyboard != null
                       && (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed);
            }

            PipVaultTransfer transfer = take ? PipVaultTransfer.TakeFromVault : PipVaultTransfer.PutToVault;

            if (RowActivated != null && RowActivated(row.Value, transfer))
            {
                // The Oracle's tail — `pip.snd(1); showBottext(); pip.setRPanel();` (:231-233). The
                // repaint is the caller's (the transfer changed the rows); this is the device's half.
                TransferCommitted?.Invoke();
                return;
            }

            string verb = transfer == PipVaultTransfer.PutToVault
                ? "stash (PipPageVault.as:227-229)"
                : "take back (PipPageVault.as:237-243)";
            Debug.Log($"[PipPageVaultView] '{row.Value.Id}' — the Oracle would {verb}, and the host " +
                      "declined: nothing moved. See the host's own log line for the reason (typically " +
                      "the equipped weapon/armour guard or an empty side).");
        }

        internal void OnDumpClicked()
        {
            if (_viewModel != null && _viewModel.NoAct.Value)
            {
                Debug.Log("[PipPageVaultView] The dump is refused: the Oracle's `noAct` is set.");
                return;
            }

            if (DumpClicked != null && DumpClicked())
            {
                TransferCommitted?.Invoke();
            }
        }

        /// <summary>Scrolls the list. Positive moves the window down the list — same sign contract
        /// as <see cref="PipPageInvView.ScrollRows"/>.</summary>
        public void ScrollRows(int delta)
        {
            if (delta == 0) return;

            bool showHidden = _viewModel != null && _viewModel.ShowHidden.Value;
            int rowCount = PipVaultList.RowsFor(
                _source != null ? _source.Read() : null, _subPage, showHidden).Count;

            int maxScroll = PipInventoryList.MaxScroll(rowCount, PipBuckLayout.PageRowCount);
            int next = Mathf.Clamp(_scroll + delta, 0, maxScroll);
            if (next == _scroll) return;

            _scroll = next;
            Rebuild();
        }

        /// <summary>The row shown at a row-clip index, or null when that clip is empty.</summary>
        private PipVaultRow? RowAt(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= PipBuckLayout.PageRowCount) return null;
            if (_rowRects[rowIndex] == null || !_rowRects[rowIndex].gameObject.activeSelf) return null;

            bool showHidden = _viewModel != null && _viewModel.ShowHidden.Value;
            List<PipVaultRow> rows = PipVaultList.RowsFor(
                _source != null ? _source.Read() : null, _subPage, showHidden);

            int entryIndex = PipInventoryList.EntryIndexForRow(
                rowIndex, rows.Count, _scroll, PipBuckLayout.PageRowCount);
            if (entryIndex < 0) return null;

            return rows[entryIndex];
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

        private static void AnchorTopLeft(RectTransform rect)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
        }

        private static void Place(RectTransform rect, float flashX, float flashY)
        {
            rect.anchoredPosition = new Vector2(flashX, -flashY);
        }

        private Text Cell(int row, int column) => _cells[row * ColumnCount + column];

        private void SetCell(int row, int column, string value)
        {
            Text cell = Cell(row, column);
            if (cell != null) cell.text = value ?? string.Empty;
        }

        // ── Event relays ──────────────────────────────────────────────────────
        //
        // Unity delivers pointer and scroll callbacks to a COMPONENT; this page is a plain class, so
        // these thin components hand the event straight back — same split as PipPageInvView.

        private sealed class RowRelay : MonoBehaviour, IPointerClickHandler
        {
            public PipPageVaultView Page;
            public int RowIndex;

            public void OnPointerClick(PointerEventData eventData)
            {
                Page?.OnRowClicked(RowIndex, eventData);
            }
        }

        private sealed class ScrollRelay : MonoBehaviour, IScrollHandler
        {
            public PipPageVaultView Page;

            public void OnScroll(PointerEventData eventData)
            {
                // Same mapping as PipPageInvView.ScrollRelay: a positive Unity y (wheel up) is -1 row.
                Page?.ScrollRows(eventData.scrollDelta.y > 0f ? -1 : 1);
            }
        }
    }
}
