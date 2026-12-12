using System;
using System.Collections.Generic;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The Oracle's <c>PipPageOpt</c> sub-pages, in the order <c>PipPage.as:143-152</c> builds their
    /// buttons. The numbers are the values of AS3's <c>page2</c>, not array indices:
    /// <c>PipPageOpt.as:154</c> branches on <c>page2 == 3</c> for Options, <c>:216</c> on 6 for the
    /// auto-take sub-list, <c>:275</c> on 4 for Control, <c>:293</c> on 5 for the Log and <c>:304</c>
    /// on 1/2 for Load and Save.
    /// </summary>
    public static class PipOptSubPage
    {
        /// <summary><c>opt1</c> — "Load". <c>PipPageOpt.as:304-317</c>.</summary>
        public const int Load = 1;

        /// <summary><c>opt2</c> — "Save". <c>PipPageOpt.as:318-332</c>.</summary>
        public const int Save = 2;

        /// <summary><c>opt3</c> — "Options". <c>PipPageOpt.as:154-215</c>.</summary>
        public const int Options = 3;

        /// <summary><c>opt4</c> — "Control". <c>PipPageOpt.as:275-292</c>.</summary>
        public const int Control = 4;

        /// <summary><c>opt5</c> — "Log". <c>PipPageOpt.as:293-303</c>.</summary>
        public const int Log = 5;

        /// <summary>True for the two sub-pages that list save slots.</summary>
        public static bool IsSlotPage(int subPage) => subPage == Load || subPage == Save;
    }

    /// <summary>What the page's confirm button would do, if it is armed.</summary>
    public enum PipOptAction
    {
        /// <summary>Nothing is selected, so the button is not armed.</summary>
        None = 0,

        /// <summary>Restore the selected slot. <c>PipPageOpt.as:707</c>.</summary>
        Load = 1,

        /// <summary>Write the selected slot. <c>PipPageOpt.as:718</c>.</summary>
        Save = 2,
    }

    /// <summary>
    /// One row of the Load or Save list — the port of what <c>PipPageOpt.saveObj</c>
    /// (<c>PipPageOpt.as:54-93</c>) builds per slot and <c>setStatItem</c> (<c>:408-433</c>) draws.
    ///
    /// <para><b>Why the strings are pre-formatted.</b> The Oracle formats at row-build time
    /// (<c>Res.getDate</c>, <c>Res.gameTime</c>) and stores the result on the row object. Doing the
    /// same keeps this struct free of a locale, a clock and a save-file reader — which is what makes
    /// the selection rules testable offline.</para>
    /// </summary>
    public readonly struct PipSaveSlot
    {
        public PipSaveSlot(int index, bool occupied, string name, string land, string date, int playTimeSeconds)
        {
            Index = index;
            Occupied = occupied;
            Name = name ?? string.Empty;
            Land = land ?? string.Empty;
            Date = date ?? string.Empty;
            PlayTimeSeconds = playTimeSeconds < 0 ? 0 : playTimeSeconds;
        }

        /// <summary>The slot number, 1..10. AS3's <c>param2</c> in <c>saveObj</c>.</summary>
        public int Index { get; }

        /// <summary>False for a slot with no file behind it — AS3's <c>est == null</c> branch.</summary>
        public bool Occupied { get; }

        /// <summary>The character's name (<c>pers.persName</c>), or empty.</summary>
        public string Name { get; }

        /// <summary>The land, already resolved to its display name (<c>Res.txt("m", land)</c>).</summary>
        public string Land { get; }

        /// <summary>The save's date, already formatted (<c>Res.getDate</c>).</summary>
        public string Date { get; }

        /// <summary>Played time in seconds; 0 when the save predates it.</summary>
        public int PlayTimeSeconds { get; }

        /// <summary>An unoccupied slot at <paramref name="index"/>.</summary>
        public static PipSaveSlot Empty(int index) => new PipSaveSlot(index, false, null, null, null, 0);

        /// <summary>
        /// The row's first line — AS3 <c>nazv</c>: <c>freeslot</c> for an empty slot, otherwise
        /// <c>saveslot + " " + n</c> (<c>PipPageOpt.as:59-65</c>).
        /// </summary>
        public string Caption => Occupied ? "Slot " + Index : "Empty slot";

        /// <summary>
        /// The row's second line — AS3 draws <c>gg</c> (name + level), <c>land</c> and <c>date</c> in
        /// three columns; the port's rows are one column wider, so they are joined. Empty for an
        /// unoccupied slot, which is what makes "empty" readable at a glance rather than by absence.
        /// </summary>
        public string Detail
        {
            get
            {
                if (!Occupied) return string.Empty;

                string name = string.IsNullOrEmpty(Name) ? "Unknown wanderer" : Name;
                string land = string.IsNullOrEmpty(Land) ? "unknown land" : Land;
                string date = string.IsNullOrEmpty(Date) ? "unknown date" : Date;
                return $"{name}  —  {land}  —  {date}";
            }
        }

        public override string ToString() => Caption + (Occupied ? " | " + Detail : string.Empty);
    }

    /// <summary>
    /// The slot and confirmation state of <c>PipPageOpt</c>, with no Unity in it.
    ///
    /// <para><b>What this is the port of.</b> AS3 keeps three fields — <c>page2</c> (the sub-page),
    /// <c>nSave</c> (the selected slot, −1 for none) and the <c>butOk</c> button's visibility — and
    /// mutates them from four handlers: <c>page2Click</c> (a sub-tab), <c>itemClick</c> (a row),
    /// <c>transOk</c> (the confirm button) and <c>setStatus</c> (a repaint). Those handlers are where
    /// the rules live, and every one of them is a rule that a screenshot cannot show: a Load click on
    /// an empty slot must do nothing, a sub-tab change must drop the selection, a successful save must
    /// clear it again.</para>
    ///
    /// <para><b>Why the rules are here and not in the view.</b> The view needs a
    /// <see cref="UnityEngine.RectTransform"/>, which an offline fixture cannot make. Everything
    /// below is a function of its inputs, so the fixture can drive the whole selection/confirm
    /// lifecycle — and the mutants that prove the tests can fail are one-token edits instead of
    /// scene surgery.</para>
    ///
    /// <para><b>Not modelled: hardcore.</b> AS3's Save sub-page forces the target to the autosave slot
    /// in hardcore mode and hides the confirm button unless the player is on that row
    /// (<c>PipPageOpt.as:321-330, :341-344, :672-675</c>). The port has no hardcore mode
    /// (<c>Pers.hardcore</c> is not modelled anywhere), so there is nothing to branch on; when it
    /// lands, the rule goes here rather than in the view.</para>
    /// </summary>
    public sealed class PipOptPageLogic
    {
        /// <summary>Ten slots — the Oracle's <c>World.w.saveKol</c> plus the autosave row.</summary>
        public const int SlotCount = 10;

        /// <summary>
        /// AS3 <c>pages[5]</c> (<c>PipBuck.as:111</c>). Declared here rather than reached for through
        /// the view so this file has no dependency on a class that needs a <c>RectTransform</c> to
        /// exist — the same reason <see cref="PipSubTabs"/> keeps its own copy of the table.
        /// </summary>
        private const int OptPageId = 5;

        private readonly PipSaveSlot[] _slots = new PipSaveSlot[SlotCount];

        public PipOptPageLogic()
        {
            for (int i = 0; i < SlotCount; i++)
            {
                _slots[i] = PipSaveSlot.Empty(i + 1);
            }
        }

        /// <summary>The Oracle's <c>page2</c>.</summary>
        public int SubPage { get; private set; } = PipOptSubPage.Load;

        /// <summary>
        /// The Oracle's <c>nSave</c>, 1-based: <b>0 means nothing is selected</b>. AS3 uses −1 for the
        /// same idea; 0 is used here because slot 0 is a real slot in AS3 (the autosave) and the two
        /// meanings would otherwise collide.
        /// </summary>
        public int SelectedSlot { get; private set; }

        /// <summary>A one-line message for the page's status strip. Never null.</summary>
        public string Status { get; private set; } = string.Empty;

        /// <summary>The slots, in order. Length is always <see cref="SlotCount"/>.</summary>
        public IReadOnlyList<PipSaveSlot> Slots => _slots;

        /// <summary>
        /// True when the confirm button is armed — AS3's <c>vis.butOk.visible</c>.
        ///
        /// <para><b>Deliberately just "a slot is selected".</b> An earlier version also re-checked
        /// <see cref="PipOptSubPage.IsSlotPage"/> here, and a killed-mutant pass showed the clause
        /// could not be falsified: <see cref="SelectSlot"/> refuses a click on the three non-slot
        /// sub-pages, and <see cref="SetSubPage"/> clears the selection on <i>every</i> call —
        /// including the one that does not change the page. A condition no input can make false is
        /// not a guard, it is a line that reads like one; the invariant it claimed to hold is pinned
        /// by <c>PipOptPageLogicTests.SetSubPage_DropsTheSelection</c> instead.</para>
        /// </summary>
        public bool CanConfirm => SelectedSlot >= 1 && SelectedSlot <= SlotCount;

        /// <summary>What <see cref="TryConfirm"/> would report, for the button's caption.</summary>
        public PipOptAction ConfirmAction
        {
            get
            {
                if (!CanConfirm) return PipOptAction.None;
                return SubPage == PipOptSubPage.Load ? PipOptAction.Load : PipOptAction.Save;
            }
        }

        /// <summary>The slot a confirm would act on, or 0.</summary>
        public int ConfirmSlot => CanConfirm ? SelectedSlot : 0;

        /// <summary>
        /// Switch sub-page. Always drops the selection and the status — <c>PipPageOpt.as:153</c> runs
        /// <c>this.nSave = -1;</c> at the top of <c>setSubPages</c>, on every repaint, so a slot picked
        /// on Load is not still armed after the player wanders to Save.
        /// </summary>
        /// <returns>True when the sub-page actually changed.</returns>
        public bool SetSubPage(int subPage, in PipSubTabContext context)
        {
            // The Oracle's own coercion, so a light-mode device cannot land on Load/Save: it parks the
            // page on Options instead (PipPageOpt.as:502-507, via PipSubTabs.Coerce).
            int coerced = PipSubTabs.Coerce(OptPageId, subPage, context);

            SelectedSlot = 0;
            Status = string.Empty;

            if (coerced == SubPage) return false;

            SubPage = coerced;
            return true;
        }

        /// <summary>
        /// Replace the slot list — after a save, a delete, or a page open. Keeps the selection only if
        /// the slot it names is still there <i>and</i> still selectable on the current sub-page, so a
        /// Load selection cannot survive the slot being emptied.
        /// </summary>
        public void SetSlots(IReadOnlyList<PipSaveSlot> slots)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                _slots[i] = PipSaveSlot.Empty(i + 1);
            }

            if (slots != null)
            {
                int count = Math.Min(slots.Count, SlotCount);
                for (int i = 0; i < count; i++)
                {
                    PipSaveSlot slot = slots[i];
                    _slots[i] = new PipSaveSlot(i + 1, slot.Occupied, slot.Name, slot.Land, slot.Date,
                        slot.PlayTimeSeconds);
                }
            }

            if (SelectedSlot > 0 && !IsSelectable(SelectedSlot))
            {
                SelectedSlot = 0;
                Status = string.Empty;
            }
        }

        /// <summary>
        /// Select a row — AS3 <c>itemClick</c> (<c>PipPageOpt.as:665-685</c>).
        ///
        /// <para><b>An empty slot is not selectable on Load.</b> <c>:677</c> returns before assigning
        /// <c>nSave</c> when the row's date column is blank, so clicking an empty slot leaves the
        /// button unarmed rather than arming it against a file that does not exist. On Save every slot
        /// is selectable, occupied or not — that is how an overwrite is requested.</para>
        /// </summary>
        /// <returns>True when the click changed the selection.</returns>
        public bool SelectSlot(int slotIndex)
        {
            if (!PipOptSubPage.IsSlotPage(SubPage)) return false;
            if (!IsSelectable(slotIndex))
            {
                if (slotIndex >= 1 && slotIndex <= SlotCount && SubPage == PipOptSubPage.Load)
                {
                    Status = "That slot is empty.";
                }
                return false;
            }

            SelectedSlot = slotIndex;
            PipSaveSlot slot = _slots[slotIndex - 1];

            if (SubPage == PipOptSubPage.Load)
            {
                Status = "Press Load to restore " +
                         (string.IsNullOrEmpty(slot.Name) ? "this slot" : slot.Name) + ".";
            }
            else if (slot.Occupied)
            {
                // The overwrite warning. AS3 has no second dialog — selecting the row and pressing
                // Save IS the confirmation — so the warning has to be visible before the press.
                Status = $"Slot {slotIndex} already holds " +
                         (string.IsNullOrEmpty(slot.Name) ? "a save" : slot.Name) +
                         ". Press Save to overwrite it.";
            }
            else
            {
                Status = $"Press Save to write slot {slotIndex}.";
            }

            return true;
        }

        /// <summary>Drop the selection — a cancel, or a sub-tab change.</summary>
        public void ClearSelection()
        {
            SelectedSlot = 0;
            Status = string.Empty;
        }

        /// <summary>
        /// The confirm button — AS3 <c>transOk</c> (<c>PipPageOpt.as:688-729</c>).
        ///
        /// <para><b>Reports the decision; it does not perform it.</b> The Oracle calls
        /// <c>World.w.saveGame</c> directly from the handler, which is what makes that handler
        /// untestable. Here the caller performs the I/O and reports back through
        /// <see cref="ReportSaved"/> / <see cref="ReportLoaded"/> / <see cref="ReportFailure"/>, so the
        /// page can tell a failed save from a successful one and keep the selection armed on failure
        /// (<c>:724-727</c> shows the error and does NOT reset <c>nSave</c>).</para>
        /// </summary>
        public bool TryConfirm(out PipOptAction action, out int slotIndex)
        {
            action = PipOptAction.None;
            slotIndex = 0;

            if (!CanConfirm) return false;

            action = ConfirmAction;
            slotIndex = SelectedSlot;
            return true;
        }

        /// <summary>A save landed. <c>:718-722</c>: <c>nSave = -1</c>, hide the button, repaint.</summary>
        public void ReportSaved(int slotIndex)
        {
            SelectedSlot = 0;
            Status = $"Saved to slot {slotIndex}.";
        }

        /// <summary>A load was accepted (the scene change or the in-place restore is in flight).</summary>
        public void ReportLoaded(int slotIndex)
        {
            SelectedSlot = 0;
            Status = $"Loading slot {slotIndex}…";
        }

        /// <summary>The action failed. The selection stays armed so the player can retry.</summary>
        public void ReportFailure(string message)
        {
            Status = string.IsNullOrEmpty(message) ? "That did not work." : message;
        }

        private bool IsSelectable(int slotIndex)
        {
            if (slotIndex < 1 || slotIndex > SlotCount) return false;
            if (!PipOptSubPage.IsSlotPage(SubPage)) return false;

            // Load needs a file behind the row; Save does not (PipPageOpt.as:677).
            return SubPage != PipOptSubPage.Load || _slots[slotIndex - 1].Occupied;
        }
    }
}
