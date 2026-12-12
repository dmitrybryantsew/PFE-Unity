using NUnit.Framework;
using PFE.UI.PipBuck;
using PFE.UI.PipBuck.Pages;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the slot and confirmation state of <c>PipPageOpt</c> — the half of page 5 that a screenshot
    /// cannot show.
    ///
    /// <para><b>What each rule protects.</b> An empty Load row that arms the confirm button asks the
    /// game to load a file that does not exist; a selection that survives a sub-tab change arms the
    /// button on a page with no action; a failed save that clears the selection makes the player re-pick
    /// the slot they just chose. All three are one-line rules in the Oracle
    /// (<c>PipPageOpt.as:153, :677, :718-727</c>) and all three are asserted below.</para>
    /// </summary>
    [TestFixture]
    public class PipOptPageLogicTests
    {
        private static readonly PipSubTabContext Normal = PipSubTabContext.Default;

        private static PipOptPageLogic WithSlots(params int[] occupiedSlots)
        {
            var logic = new PipOptPageLogic();
            var slots = new PipSaveSlot[PipOptPageLogic.SlotCount];

            for (int i = 0; i < slots.Length; i++)
            {
                int slot = i + 1;
                bool occupied = false;
                foreach (int candidate in occupiedSlots)
                {
                    if (candidate == slot) occupied = true;
                }

                slots[i] = occupied
                    ? new PipSaveSlot(slot, true, "Littlepip", "Equestria", "2026-12-11 09:00", 3600)
                    : PipSaveSlot.Empty(slot);
            }

            logic.SetSlots(slots);
            return logic;
        }

        // ── Sub-page ──────────────────────────────────────────────────────────

        /// <summary>AS3 <c>page2:int = 1</c> (<c>PipPage.as:53</c>), so the page opens on Load.</summary>
        [Test]
        public void SubPage_DefaultsToLoad()
        {
            Assert.That(new PipOptPageLogic().SubPage, Is.EqualTo(PipOptSubPage.Load));
            Assert.That(PipOptSubPage.Load, Is.EqualTo(1), "Load is opt1 — the first sub-tab.");
        }

        [Test]
        public void SubPage_IsTheOracleNumbering()
        {
            Assert.That(PipOptSubPage.Save, Is.EqualTo(2));
            Assert.That(PipOptSubPage.Options, Is.EqualTo(3));
            Assert.That(PipOptSubPage.Control, Is.EqualTo(4));
            Assert.That(PipOptSubPage.Log, Is.EqualTo(5));
        }

        /// <summary>
        /// <c>PipPageOpt.as:502-507</c>: a light-mode device has no Load or Save, and the page parks
        /// itself on Options rather than showing a tab it cannot draw.
        /// </summary>
        [Test]
        public void SetSubPage_CoercesLoadToOptionsInLightMode()
        {
            var logic = new PipOptPageLogic();
            var light = new PipSubTabContext(null, null, null, light: true);

            logic.SetSubPage(PipOptSubPage.Load, light);

            Assert.That(logic.SubPage, Is.EqualTo(PipOptSubPage.Options),
                "A light-mode device cannot draw the Load list, so it must not land on it.");
        }

        /// <summary>
        /// <c>PipPageOpt.as:153</c> — <c>this.nSave = -1;</c> at the top of <c>setSubPages</c>, on every
        /// repaint. A selection that outlived a sub-tab change would arm the confirm button on a page
        /// that has no confirm action.
        /// </summary>
        [Test]
        public void SetSubPage_DropsTheSelection()
        {
            PipOptPageLogic logic = WithSlots(1);
            logic.SetSubPage(PipOptSubPage.Save, Normal);
            Assert.That(logic.SelectSlot(1), Is.True, "Precondition: slot 1 is selectable on Save.");
            Assert.That(logic.CanConfirm, Is.True, "Precondition: the button is armed.");

            logic.SetSubPage(PipOptSubPage.Options, Normal);

            Assert.That(logic.SelectedSlot, Is.Zero, "The selection survived a sub-tab change.");
            Assert.That(logic.CanConfirm, Is.False, "The confirm button stayed armed on the Options tab.");
        }

        [Test]
        public void SetSubPage_ReportsWhetherItChanged()
        {
            var logic = new PipOptPageLogic();

            Assert.That(logic.SetSubPage(PipOptSubPage.Save, Normal), Is.True);
            Assert.That(logic.SetSubPage(PipOptSubPage.Save, Normal), Is.False,
                "Re-requesting the current sub-page is not a change.");
        }

        // ── Selecting a slot ──────────────────────────────────────────────────

        /// <summary>
        /// <c>PipPageOpt.as:677</c> — <c>if(page2 == 1 &amp;&amp; numb.text == "") return;</c>. An empty
        /// row on Load does nothing, and in particular does not arm the button.
        /// </summary>
        [Test]
        public void SelectSlot_OnLoad_RefusesAnEmptySlot()
        {
            PipOptPageLogic logic = WithSlots(1);

            bool selected = logic.SelectSlot(4);

            Assert.That(selected, Is.False);
            Assert.That(logic.SelectedSlot, Is.Zero, "An empty Load row was selected.");
            Assert.That(logic.CanConfirm, Is.False, "An empty Load row armed the confirm button.");
            Assert.That(logic.Status, Does.Contain("empty"),
                "A refused click must say why — a silent nothing reads as a broken row.");
        }

        [Test]
        public void SelectSlot_OnLoad_AcceptsAnOccupiedSlot()
        {
            PipOptPageLogic logic = WithSlots(3);
            logic.SetSubPage(PipOptSubPage.Load, Normal);

            Assert.That(logic.SelectSlot(3), Is.True);
            Assert.That(logic.SelectedSlot, Is.EqualTo(3));
            Assert.That(logic.CanConfirm, Is.True);
            Assert.That(logic.ConfirmAction, Is.EqualTo(PipOptAction.Load));
        }

        /// <summary>
        /// On Save every row is selectable, occupied or not — that is how an overwrite is requested
        /// (<c>:681</c> assigns <c>nSave</c> unconditionally on that branch).
        /// </summary>
        [Test]
        public void SelectSlot_OnSave_AcceptsAnEmptySlot()
        {
            PipOptPageLogic logic = WithSlots();
            logic.SetSubPage(PipOptSubPage.Save, Normal);

            Assert.That(logic.SelectSlot(7), Is.True);
            Assert.That(logic.SelectedSlot, Is.EqualTo(7));
            Assert.That(logic.ConfirmAction, Is.EqualTo(PipOptAction.Save));
        }

        /// <summary>
        /// The overwrite warning has to be visible <i>before</i> the press, because AS3 has no second
        /// dialog — selecting the row and pressing Save is the whole confirmation.
        /// </summary>
        [Test]
        public void SelectSlot_OnSave_SaysTheSlotWillBeOverwritten()
        {
            PipOptPageLogic logic = WithSlots(2);
            logic.SetSubPage(PipOptSubPage.Save, Normal);

            logic.SelectSlot(2);

            Assert.That(logic.Status, Does.Contain("overwrite"),
                "Selecting an occupied Save row did not warn that it would be overwritten.");
        }

        [TestCase(0)]
        [TestCase(-1)]
        [TestCase(PipOptPageLogic.SlotCount + 1)]
        public void SelectSlot_IgnoresAnIndexOutsideTheList(int slot)
        {
            PipOptPageLogic logic = WithSlots(1);
            logic.SetSubPage(PipOptSubPage.Save, Normal);

            Assert.That(logic.SelectSlot(slot), Is.False);
            Assert.That(logic.SelectedSlot, Is.Zero);
        }

        [Test]
        public void SelectSlot_IsRefusedOnASubPageWithoutSlots()
        {
            PipOptPageLogic logic = WithSlots(1);
            logic.SetSubPage(PipOptSubPage.Options, Normal);

            Assert.That(logic.SelectSlot(1), Is.False);
            Assert.That(logic.CanConfirm, Is.False);
            Assert.That(logic.ConfirmAction, Is.EqualTo(PipOptAction.None));
        }

        // ── Confirming ────────────────────────────────────────────────────────

        [Test]
        public void TryConfirm_WithoutASelection_DoesNothing()
        {
            PipOptPageLogic logic = WithSlots(1);

            Assert.That(logic.TryConfirm(out PipOptAction action, out int slot), Is.False);
            Assert.That(action, Is.EqualTo(PipOptAction.None));
            Assert.That(slot, Is.Zero);
        }

        [Test]
        public void TryConfirm_OnLoad_ReportsLoadAndTheSlot()
        {
            PipOptPageLogic logic = WithSlots(5);
            logic.SetSubPage(PipOptSubPage.Load, Normal);
            logic.SelectSlot(5);

            Assert.That(logic.TryConfirm(out PipOptAction action, out int slot), Is.True);
            Assert.That(action, Is.EqualTo(PipOptAction.Load));
            Assert.That(slot, Is.EqualTo(5));
        }

        [Test]
        public void TryConfirm_OnSave_ReportsSaveAndTheSlot()
        {
            PipOptPageLogic logic = WithSlots();
            logic.SetSubPage(PipOptSubPage.Save, Normal);
            logic.SelectSlot(9);

            Assert.That(logic.TryConfirm(out PipOptAction action, out int slot), Is.True);
            Assert.That(action, Is.EqualTo(PipOptAction.Save));
            Assert.That(slot, Is.EqualTo(9));
        }

        /// <summary><c>PipPageOpt.as:718-722</c> — a successful save sets <c>nSave = -1</c> and repaints.</summary>
        [Test]
        public void ReportSaved_ClearsTheSelection()
        {
            PipOptPageLogic logic = WithSlots();
            logic.SetSubPage(PipOptSubPage.Save, Normal);
            logic.SelectSlot(4);

            logic.ReportSaved(4);

            Assert.That(logic.SelectedSlot, Is.Zero);
            Assert.That(logic.CanConfirm, Is.False);
            Assert.That(logic.Status, Does.Contain("Saved"));
        }

        /// <summary>
        /// <c>:724-727</c> — the Oracle's <c>catch</c> shows the error and does <b>not</b> reset
        /// <c>nSave</c>. Clearing it would make the player re-pick the slot they just chose.
        /// </summary>
        [Test]
        public void ReportFailure_KeepsTheSelectionArmed()
        {
            PipOptPageLogic logic = WithSlots();
            logic.SetSubPage(PipOptSubPage.Save, Normal);
            logic.SelectSlot(4);

            logic.ReportFailure("The save failed.");

            Assert.That(logic.SelectedSlot, Is.EqualTo(4), "A failed save cleared the selection.");
            Assert.That(logic.CanConfirm, Is.True, "A failed save disarmed the button, so a retry needs a re-pick.");
            Assert.That(logic.Status, Is.EqualTo("The save failed."));
        }

        [Test]
        public void ReportFailure_WithNoMessage_StillSaysSomething()
        {
            var logic = new PipOptPageLogic();

            logic.ReportFailure(null);

            Assert.That(logic.Status, Is.Not.Null.And.Not.Empty,
                "A null message must not leave the status strip blank — blank reads as 'nothing happened'.");
        }

        // ── Refreshing the list ───────────────────────────────────────────────

        [Test]
        public void SetSlots_AlwaysYieldsTenRows()
        {
            var logic = new PipOptPageLogic();

            logic.SetSlots(new[] { new PipSaveSlot(1, true, "A", "B", "C", 0) });
            Assert.That(logic.Slots.Count, Is.EqualTo(PipOptPageLogic.SlotCount));
            Assert.That(logic.Slots[0].Occupied, Is.True);
            Assert.That(logic.Slots[9].Occupied, Is.False);

            logic.SetSlots(null);
            Assert.That(logic.Slots.Count, Is.EqualTo(PipOptPageLogic.SlotCount));
            Assert.That(logic.Slots[0].Occupied, Is.False, "A null list must clear the rows, not keep them.");
        }

        /// <summary>
        /// A selection whose slot has been emptied must be dropped — otherwise the Load button stays
        /// armed against a file that no longer exists.
        /// </summary>
        [Test]
        public void SetSlots_DropsASelectionWhoseSlotBecameEmpty()
        {
            PipOptPageLogic logic = WithSlots(2);
            logic.SetSubPage(PipOptSubPage.Load, Normal);
            logic.SelectSlot(2);
            Assert.That(logic.CanConfirm, Is.True, "Precondition.");

            logic.SetSlots(new PipSaveSlot[0]);

            Assert.That(logic.SelectedSlot, Is.Zero);
            Assert.That(logic.CanConfirm, Is.False);
        }

        [Test]
        public void SetSlots_KeepsASelectionWhoseSlotIsStillOccupied()
        {
            PipOptPageLogic logic = WithSlots(2);
            logic.SetSubPage(PipOptSubPage.Load, Normal);
            logic.SelectSlot(2);

            logic.SetSlots(new[] { PipSaveSlot.Empty(1), new PipSaveSlot(2, true, "Still here", "Land", "Date", 5) });

            Assert.That(logic.SelectedSlot, Is.EqualTo(2), "A refresh dropped a still-valid selection.");
        }

        // ── Slot presentation ─────────────────────────────────────────────────

        [Test]
        public void Slot_CaptionMatchesTheOracle()
        {
            Assert.That(PipSaveSlot.Empty(3).Caption, Is.EqualTo("Empty slot"),
                "AS3 `freeslot` (PipPageOpt.as:59).");
            Assert.That(new PipSaveSlot(3, true, "Pip", "Land", "Date", 0).Caption, Is.EqualTo("Slot 3"),
                "AS3 `saveslot + \" \" + n` (PipPageOpt.as:65).");
        }

        [Test]
        public void Slot_DetailIsEmptyForAnUnoccupiedSlot()
        {
            Assert.That(PipSaveSlot.Empty(1).Detail, Is.Empty,
                "An empty row must read as empty, not as a row full of placeholders.");
        }

        [Test]
        public void Slot_DetailNamesTheSave()
        {
            var slot = new PipSaveSlot(1, true, "Littlepip", "Equestria", "2026-12-11 09:00", 60);

            Assert.That(slot.Detail, Does.Contain("Littlepip"));
            Assert.That(slot.Detail, Does.Contain("Equestria"));
            Assert.That(slot.Detail, Does.Contain("2026-12-11"));
        }

        [Test]
        public void Slot_DetailSubstitutesAPlaceholderForAMissingName()
        {
            var slot = new PipSaveSlot(1, true, null, null, null, 0);

            Assert.That(slot.Detail, Does.Contain("Unknown wanderer"));
        }

        // ── The slot id contract ──────────────────────────────────────────────

        /// <summary>
        /// The slot ids are the interface between this page and the save files on disk. Pinned in both
        /// directions, and against the ids that are <i>not</i> slots — a quick save must not appear in
        /// slot 1 because its id happens to parse.
        /// </summary>
        [Test]
        public void SlotIds_RoundTripAndRejectNonSlotIds()
        {
            for (int slot = 1; slot <= PipOptPageLogic.SlotCount; slot++)
            {
                Assert.That(PipPageMainMenuView.SlotFromSaveId(PipPageMainMenuView.SlotSaveId(slot)),
                    Is.EqualTo(slot));
            }

            Assert.That(PipPageMainMenuView.SlotSaveId(1), Is.EqualTo("slot_1"));
            Assert.That(PipPageMainMenuView.SlotSaveId(10), Is.EqualTo("slot_10"));

            Assert.That(PipPageMainMenuView.SlotFromSaveId("quicksave"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId("autosave"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId("slot_0"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId("slot_11"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId("slot_"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId("slot_abc"), Is.Zero);
            Assert.That(PipPageMainMenuView.SlotFromSaveId(null), Is.Zero);
        }
    }
}
