using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the character sheet's <b>progression</b> half — the pending skill allocation
    /// (<c>PipPageStat.as:744-768</c>), the accept that commits it (<c>:989-1001</c>), and the two
    /// pieces of frame state the picker needs (its button, and the level-up entry from Perks).
    ///
    /// <para><b>Why this needed its own fixture.</b> The page used to be read-only: <c>RowActivated</c>
    /// and <c>PerkCommitted</c> were left null in <c>PipBuckBootstrapper</c> and <c>OpenPerkPicker</c>
    /// had no caller anywhere, so a player could look at their skills and their perks and change
    /// neither. The engine underneath was complete — <c>CharacterStats.AddSkill(…, true)</c> and
    /// <c>AddPerk(…, true)</c> both work — which is exactly the shape of bug that no engine test can
    /// see: the defect is a missing wire, not a missing rule.</para>
    ///
    /// <para><b>What is asserted where.</b> The allocation's arithmetic is pure and runs here. The
    /// wiring cannot run outside the editor — it needs a <c>RectTransform</c> and a <c>Button</c> — so
    /// it is pinned by <see cref="PipProgressionWiringLintTests"/>, which reads the shipping source and
    /// fails if the wire is removed.</para>
    /// </summary>
    [TestFixture]
    public sealed class PipSkillAllocationTests
    {
        // ── Fixtures ──────────────────────────────────────────────────────────

        /// <summary>Two regular skills, both well below the cap, and a balance to spend.</summary>
        private static PipStatSnapshot Skills(int points)
        {
            return new PipStatSnapshot
            {
                Level = 1,
                SkillPoints = points,
                Skills = new List<PipStatSkill>
                {
                    new PipStatSkill("melee", 2, false, 0, 0),
                    new PipStatSkill("tele", 0, false, 0, 0),
                },
            };
        }

        private static PipStatRow RowFor(PipStatSnapshot s, string id)
        {
            foreach (PipStatRow row in PipStatList.RowsFor(s, PipStatList.SkillsSubPage, null))
            {
                if (row.Id == id) return row;
            }

            Assert.Fail("No skill row for '" + id + "' — the fixture's snapshot and the model disagree.");
            return default;
        }

        // ── The pending level is what the row shows (:748-753) ────────────────

        /// <summary>
        /// A pending point moves the value <b>and</b> the bar. The Oracle increments the page's own copy
        /// and re-runs <c>setStatItem</c> on it, so both readings come from the pending level; a port
        /// that updated only the bar would show "0" beside a bar that says otherwise.
        /// </summary>
        [Test]
        public void APendingPoint_RaisesTheTierAndThePendingLevel_WithoutTouchingTheStoredLevel()
        {
            PipStatSnapshot s = Skills(3);
            s.PendingSkillLevels = new Dictionary<string, int> { { "melee", 3 } };

            PipStatRow row = RowFor(s, "melee");

            // `Pers.getSkLevel(3)` is tier 1 (>=2); the pip clip colours i <= MinLevel committed
            // (frame 2) and MinLevel < i <= Level pending (frame 3).
            Assert.AreEqual("1", row.Value, "The value is the TIER, not the level (:526).");
            Assert.AreEqual(2f, row.MinLevel, "The stored level is minlvl — committed pips.");
            Assert.AreEqual(3f, row.Level, "The pending level is lvl — the extra pending pip.");
            Assert.AreEqual(2, s.Skills[0].Level,
                "The snapshot's stored level is untouched: a click is page state until the accept.");
        }

        /// <summary>With no pending entry the row is exactly the stored level's row.</summary>
        [Test]
        public void WithNoPendingEntry_TheRowIsTheStoredLevel()
        {
            PipStatRow row = RowFor(Skills(3), "melee");

            Assert.AreEqual("1", row.Value);
            Assert.AreEqual(2f, row.MinLevel);
            Assert.AreEqual(2f, row.Level);
            Assert.IsTrue(row.ShowProgress);
        }

        /// <summary>
        /// The pending copy keeps its own <c>minlvl</c>: if the stored level changes under a live
        /// allocation, what was committed at page entry stays committed and only the delta is pending.
        /// </summary>
        [Test]
        public void APendingAllocation_KeepsItsCapturedMinLevel_WhenTheStoredLevelMoves()
        {
            PipStatSnapshot s = Skills(3);
            s.PendingSkillLevels = new Dictionary<string, int> { { "melee", 4 } };
            s.PendingSkillMinLevels = new Dictionary<string, int> { { "melee", 2 } };
            s.Skills = new List<PipStatSkill>
            {
                new PipStatSkill("melee", 3, false, 0, 0),
                new PipStatSkill("tele", 0, false, 0, 0),
            };

            PipStatRow row = RowFor(s, "melee");

            Assert.AreEqual(2f, row.MinLevel, "minlvl is the captured baseline, not the moved stored 3.");
            Assert.AreEqual(4f, row.Level);
        }

        /// <summary>
        /// A post skill's tier and ceiling are re-derived from the pending level, because they are
        /// functions of it. Crossing 26 is the case that matters: the Oracle prints
        /// <c>lvl (+target - lvl) level: tier</c>, and a stale target would print <c>(+1)</c> for a
        /// level that has already passed the ceiling.
        /// </summary>
        [Test]
        public void APendingPoint_OnAPostSkill_MovesTheTierAndItsCeiling()
        {
            PipStatSnapshot s = new PipStatSnapshot
            {
                Level = 20,
                SkillPoints = 1,
                Skills = new List<PipStatSkill>
                {
                    // Stored 25: tier 3 (>=18), whose ceiling is 26 — one point short.
                    new PipStatSkill("attack", 25, true, 3, 26),
                },
            };

            string before = RowFor(s, "attack").Value;

            s.PendingSkillLevels = new Dictionary<string, int> { { "attack", 26 } };
            string after = RowFor(s, "attack").Value;

            Assert.AreEqual("25  (+1)  *pip_level: 3", before,
                "The stored row is the source's own tier and target, verbatim.");
            Assert.AreEqual("26  (+9)  *pip_level: 4", after,
                "At 26 the tier becomes 4 and its ceiling 35 — a stale target would still read (+1).");
        }

        // ── The bottom strip counts down (:751) ───────────────────────────────

        /// <summary>
        /// The strip prints the page's <c>this.skillPoint</c>, not the player's balance: two points
        /// allocated out of five must read exactly like a player who holds three and has allocated
        /// nothing.
        /// </summary>
        [Test]
        public void TheBottomStrip_PrintsTheUnallocatedRemainder()
        {
            PipStatSnapshot allocated = Skills(5);
            allocated.PendingSkillSpent = 2;

            Assert.AreEqual(PipStatList.BottomText(Skills(3), PipStatList.SkillsSubPage, null),
                PipStatList.BottomText(allocated, PipStatList.SkillsSubPage, null),
                "The strip shows what is left, which is the same string as a 3-point balance.");
            Assert.AreEqual(3, PipStatList.RemainingSkillPoints(allocated));
        }

        /// <summary>
        /// The marker on the Skills sub-tab still reads the player's <b>real</b> balance
        /// (<c>PipPageStat.as:456-459</c>), so the snapshot's own <c>SkillPoints</c> must not be
        /// overwritten by the remainder — that is why the page carries the spend separately.
        /// </summary>
        [Test]
        public void TheSubTabMarker_StillReadsTheRealBalance()
        {
            PipStatSnapshot s = Skills(5);
            s.PendingSkillSpent = 5;

            Assert.AreEqual(0, PipStatList.RemainingSkillPoints(s), "Everything is allocated…");
            Assert.AreEqual(5, s.SkillPoints, "…but the player still holds five, so the marker stays on.");
        }

        /// <summary>A spend larger than the balance cannot print a minus sign.</summary>
        [Test]
        public void TheRemainder_NeverGoesNegative()
        {
            PipStatSnapshot s = Skills(1);
            s.PendingSkillSpent = 4;

            Assert.AreEqual(0, PipStatList.RemainingSkillPoints(s));
        }

        // ── The post-skill table (Pers.as:511, :1054-1071) ────────────────────

        /// <summary>
        /// The table's own edges. <c>getPostSkLevel</c> keeps the last ceiling the level has reached, so
        /// the boundary is inclusive and the value one below it belongs to the previous tier.
        /// </summary>
        [Test]
        public void ThePostSkillTier_IsInclusiveAtEachCeiling()
        {
            Assert.AreEqual(0, PipStatList.PostSkillTier(4), "Below the first ceiling there is no tier.");
            Assert.AreEqual(1, PipStatList.PostSkillTier(5), "5 is the first ceiling, and it is inclusive.");
            Assert.AreEqual(1, PipStatList.PostSkillTier(10));
            Assert.AreEqual(2, PipStatList.PostSkillTier(11));
            Assert.AreEqual(10, PipStatList.PostSkillTier(100), "The last ceiling is the top tier.");
            Assert.AreEqual(10, PipStatList.PostSkillTier(140),
                "Past the table the tier stops — the Oracle's loop cannot produce an eleventh.");
        }

        /// <summary>
        /// <c>postSkTab[tier]</c>, with the Oracle's out-of-range answer of 100
        /// (<c>PipPageStat.as:516-520</c>).
        /// </summary>
        [Test]
        public void ThePostSkillTarget_IsTheTiersCeiling_And100PastTheTable()
        {
            Assert.AreEqual(5, PipStatList.PostSkillTarget(0));
            Assert.AreEqual(26, PipStatList.PostSkillTarget(3));
            Assert.AreEqual(100, PipStatList.PostSkillTarget(9));
            Assert.AreEqual(100, PipStatList.PostSkillTarget(10), "Past the table the Oracle writes 100.");
        }

        // ── Captions (PipPageStat.as:310, :346, :447) ─────────────────────────

        /// <summary>
        /// The three captions, by their exact table and key. With no document they degrade to the
        /// Oracle's own missing-key marker, which is how the keys themselves are pinned here — a
        /// swapped alias (<c>p</c> for <c>g</c>) or a renamed key changes this string.
        /// </summary>
        [Test]
        public void TheThreeCaptions_UseTheOraclesOwnTablesAndKeys()
        {
            Assert.AreEqual("*pip_accept", PipStatList.AcceptCaption(null));
            Assert.AreEqual("*pip_choose", PipStatList.ChooseCaption(null));
            Assert.AreEqual("*gui_cancel", PipStatList.CancelCaption(null),
                "`cancel` is a gui key, not a pip one (:447) — the two tables are not interchangeable.");
        }

        // ── The icon clip's two id spaces (vskill, symbol 383) ────────────────

        /// <summary>
        /// The icon index is a lookup on the clip's own frame labels, so the number can never drift
        /// from the art. -1 means "this clip has no such frame" — <b>not</b> 0, because every vskill
        /// frame is a real picture and pointing at frame 1 would draw the telekinesis icon for a typo.
        /// </summary>
        [Test]
        public void TheSkillIcons_AreFoundByFrameLabel_AndMissAsMinusOne()
        {
            Assert.AreEqual(0, PipBuckCompositionDefinition.SkillIconIndexFor("tele"));
            Assert.AreEqual(1, PipBuckCompositionDefinition.SkillIconIndexFor("melee"));
            Assert.AreEqual(15, PipBuckCompositionDefinition.SkillIconIndexFor("knowl"));
            Assert.AreEqual(-1, PipBuckCompositionDefinition.SkillIconIndexFor("not_a_skill"));
            Assert.AreEqual(-1, PipBuckCompositionDefinition.SkillIconIndexFor(null));
        }

        /// <summary>The perk half of the same clip, which starts at frame 17 (<c>perkIcons[0]</c>).</summary>
        [Test]
        public void ThePerkIcons_AreFoundByFrameLabel_AndMissAsMinusOne()
        {
            Assert.AreEqual(0, PipBuckCompositionDefinition.PerkIconIndexFor("action"));
            Assert.AreEqual(34, PipBuckCompositionDefinition.PerkIconIndexFor("oak"));
            Assert.AreEqual(PipBuckCompositionDefinition.PerkLabels.Length - 1,
                PipBuckCompositionDefinition.PerkIconIndexFor("spirit"));
            Assert.AreEqual(-1, PipBuckCompositionDefinition.PerkIconIndexFor("not_a_perk"));
            Assert.AreEqual(-1, PipBuckCompositionDefinition.PerkIconIndexFor(string.Empty));
        }
    }

    /// <summary>
    /// Pins the doctor's <b>radiation</b> treatment — <c>PipPageMed.itemClick</c>'s
    /// <c>heal(n, 2)</c> arm (<c>PipPageMed.as:298-308</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>The bug this pins.</b> <see cref="PlayerPipMedSource.TryApply"/> removed the radiation
    /// and then fell through to the organ tail at the bottom of the method — so one rad treatment
    /// charged the price of a <i>limb</i>, healed that limb, and never charged for the radiation at all.
    /// The player got a free anti-rad dose plus a free organ repair, and the doctor's own takings were
    /// credited with the organ's price. Nothing else in the fixture set covers
    /// <see cref="PlayerPipMedSource.TryApply"/>, which is how a fall-through that reaches three
    /// different branches survived.</para>
    /// </remarks>
    [TestFixture]
    public sealed class PipMedRadTreatmentTests
    {
        private PlayerRadiationState _radiation;

        [SetUp]
        public void SetUp()
        {
            _radiation = new PlayerRadiationState();
            _radiation.Restore(40f);
        }

        /// <summary>
        /// A source with no player and no purse — deliberately. Every case below turns on the arm's
        /// <b>control flow</b>, so a <c>CharacterStats</c> or a <c>GameInventory</c> would only add a
        /// dependency; the organ half of the old bug is pinned by
        /// <see cref="PipProgressionWiringLintTests.TheRadArm_ChargesAndReturns_WithoutReachingTheOrganWrite"/>,
        /// which can assert it directly.
        /// </summary>
        private PlayerPipMedSource Source() =>
            new PlayerPipMedSource(() => null, () => null, () => null)
            {
                RadiationProvider = () => _radiation,
            };

        /// <summary>
        /// The arm applies and <b>says so</b>. This is the fall-through, caught on the return value: the
        /// old body removed the radiation and then ran off the end of the method into the organ tail,
        /// where <c>stats == null</c> made it return <b>false</b> — a treatment that worked, reported as
        /// a failure, and charged the organ price if a player had been bound.
        /// </summary>
        [Test]
        public void ARadTreatment_AppliesAndReportsSuccess()
        {
            var plan = new PipMedPlan(PipMedTarget.Rad, 0f, 15f, 1, false, false);

            bool applied = Source().TryApply(plan);

            Assert.IsTrue(applied,
                "A rad treatment with a bound radiation state must report success. A `false` here means " +
                "the arm fell through into the organ tail and found no organs to heal.");
            Assert.AreEqual(25f, _radiation.Rad, 1e-4f, "15 of 40 must be removed.");
        }

        /// <summary>
        /// <b>Charge before heal</b>, stated as an observation: a treatment whose charge is refused must
        /// leave the exposure exactly where it was. No inventory is bound here, which is precisely why
        /// the charge fails.
        /// </summary>
        [Test]
        public void ARadTreatment_WhoseChargeIsRefused_RemovesNothing()
        {
            var plan = new PipMedPlan(PipMedTarget.Rad, 4f, 2f, 0, false, true);

            bool applied = Source().TryApply(plan);

            Assert.IsFalse(applied, "There is no purse to pay from, so the treatment cannot be applied.");
            Assert.AreEqual(40f, _radiation.Rad, 1e-4f,
                "The exposure must be untouched: the port charges first so a refused treatment never " +
                "leaves a free heal behind.");
        }

        /// <summary>
        /// With no radiation state bound nothing is charged, and the call says so — a rig that cannot
        /// measure exposure must not take the player's money for a treatment it cannot apply.
        /// </summary>
        [Test]
        public void ARadTreatment_WithNoRadiationState_IsRefusedWithoutCharging()
        {
            PlayerPipMedSource source = new PlayerPipMedSource(() => null, () => null, () => null);

            var plan = new PipMedPlan(PipMedTarget.Rad, 4f, 2f, 0, false, true);

            Assert.IsFalse(source.TryApply(plan), "No state to heal means no treatment.");
        }

        /// <summary>The wound arm is still refused, and still costs nothing — it is the same shape.</summary>
        [Test]
        public void AWoundOrPoisonTreatment_IsRefusedWithoutCharging()
        {
            PlayerPipMedSource source = Source();

            Assert.IsFalse(source.TryApply(new PipMedPlan(PipMedTarget.Cut, 4f, 2f, 4, false, true)));
            Assert.IsFalse(source.TryApply(new PipMedPlan(PipMedTarget.Poison, 4f, 2f, 4, false, true)));
        }
    }

    /// <summary>
    /// The wires, read out of the shipping source. Every one of them is a line whose absence is
    /// <b>silent</b>: a null <c>RowActivated</c> makes a click do nothing and log a sentence, an
    /// unwired accept leaves the picker unreachable, and a rad arm without its <c>return</c> costs the
    /// player a limb's price.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> All of this needs a <c>RectTransform</c>, a
    /// <c>Button</c> and an <c>EventSystem</c>; the offline harness cannot build them, and an
    /// unexecuted fixture is not a guard. <see cref="SourceLint"/> strips comments and string literals
    /// first, so a wire cannot be "kept" by a comment that names it.</para>
    /// </summary>
    [TestFixture]
    public sealed class PipProgressionWiringLintTests
    {
        private const string BootstrapperPath = "UI/PipBuck/PipBuckBootstrapper.cs";
        private const string StatViewPath = "UI/PipBuck/Pages/PipPageStatView.cs";
        private const string StatSourcePath = "UI/PipBuck/PlayerPipStatSource.cs";
        private const string MedSourcePath = "UI/PipBuck/PipMedSource.cs";

        // ── The page-1 registration ───────────────────────────────────────────

        /// <summary>
        /// The bootstrapper must hand the character sheet a real <c>RowActivated</c>. It used to pass
        /// <c>null</c> with a comment explaining that the port had no RPG command — which was true when
        /// it was written and stopped being true when the Health page's medicine ladder was ported.
        /// </summary>
        [Test]
        public void TheCharacterSheet_IsGivenARowHandler()
        {
            string source = SourceLint.ReadStripped(BootstrapperPath);

            Assert.That(source, Does.Contain("RowActivated = ActivateStatRow"),
                "Page 1's RowActivated is unwired again. A Health row's medicine click would fall " +
                "through to `the port has no RPG command for it` and do nothing.");
        }

        /// <summary>
        /// Both commits must reach the device: the Oracle's accept ends with
        /// <c>pip.setRPanel(); World.w.saveGame();</c> (<c>PipPageStat.as:999-1001</c>, <c>:1019-1021</c>),
        /// and without the handlers the status monitor keeps showing the old skill tier and nothing is
        /// written to the save.
        /// </summary>
        [Test]
        public void BothProgressionCommits_ReachTheDevice()
        {
            string source = SourceLint.ReadStripped(BootstrapperPath);

            Assert.That(source, Does.Contain("PerkCommitted ="),
                "A committed perk would not refresh the panel or save.");
            Assert.That(source, Does.Contain("SkillsCommitted ="),
                "A committed skill allocation would not refresh the panel or save.");

            int monitor = source.IndexOf("_monitor?.Refresh()", System.StringComparison.Ordinal);
            Assert.That(monitor, Is.GreaterThanOrEqualTo(0),
                "`pip.setRPanel()` has no consumer: the monitor field must be refreshed by the commit " +
                "handler, or the right-hand panel keeps the pre-commit numbers.");
        }

        /// <summary>The device's sound bank, so <c>pip.snd(1|2|3)</c> is actually audible.</summary>
        [Test]
        public void ThePagesSounds_ReachTheDevice()
        {
            string source = SourceLint.ReadStripped(BootstrapperPath);

            Assert.That(source, Does.Contain("SoundRequested ="),
                "The page raises `pip.snd(n)` and nothing plays it.");
        }

        // ── The accept button and the picker's entry ──────────────────────────

        /// <summary>
        /// <c>transOk</c> is the Oracle's single accept handler, and its three arms are the whole
        /// progression flow: commit a skill allocation, enter the picker, commit a perk. Losing the
        /// middle arm is what made the picker unreachable in the first place — <c>OpenPerkPicker</c>
        /// had no caller in the entire port.
        /// </summary>
        [Test]
        public void TransOk_HasAllThreeArms()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(StatViewPath), "public bool TransOk()");

            Assert.That(body, Does.Contain("CommitSkillSpend()"), "The Skills arm must commit the allocation.");
            Assert.That(body, Does.Contain("OpenPerkPicker()"),
                "The Perks arm must open the picker. Without it there is no way to spend a perk point " +
                "from the UI at all (PipPageStat.as:1007-1012).");
            Assert.That(body, Does.Contain("CommitSelectedPerk()"), "The picker arm must spend the point.");
        }

        /// <summary>
        /// The button must exist and be routed to <c>transOk</c>, or the three arms above are
        /// unreachable code. Pinned on the build method rather than on the field so a refactor that
        /// builds the button somewhere else still passes.
        /// </summary>
        [Test]
        public void TheAcceptButton_IsBuiltAndRoutedToTransOk()
        {
            string source = SourceLint.ReadStripped(StatViewPath);
            string body = SourceLint.MethodBody(source, "private void BuildButtons()");

            Assert.That(body, Does.Contain("butOk"), "The frame's confirm button must be built.");
            Assert.That(body, Does.Contain("butDef"), "The picker's cancel button must be built.");
            Assert.That(body, Does.Contain("TransOk"), "butOk must be routed to the Oracle's transOk.");
            Assert.That(body, Does.Contain("GotoDef"), "butDef must be routed to the Oracle's gotoDef.");
        }

        /// <summary>
        /// The Perks page only offers the picker while a point is unspent, and the picker always shows
        /// both buttons (<c>PipPageStat.as:346-350</c>, <c>:446-448</c>).
        /// </summary>
        [Test]
        public void TheButtons_AreShownByTheOraclesRules()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(StatViewPath), "private void RefreshButtons()");

            int perksArm = body.IndexOf("PerksSubPage", System.StringComparison.Ordinal);
            int pickArm = body.IndexOf("PerkPickSubPage", System.StringComparison.Ordinal);
            Assert.That(perksArm, Is.GreaterThanOrEqualTo(0), "The Perks arm is gone.");
            Assert.That(pickArm, Is.GreaterThan(perksArm), "The picker arm must follow the Perks arm.");

            string perks = body.Substring(perksArm, pickArm - perksArm);
            Assert.That(perks, Does.Contain("PerkPoints"),
                "The Perks page reveals the button only while a perk point is unspent — an always-visible " +
                "`choose` button on a page with nothing to spend is a dead control.");
        }

        // ── The Perks tab and picker icons / description / layout ─────────────

        /// <summary>
        /// The Steam <c>PipPageStat.statInfo</c> condition (page2 == 2 || 3 || 6) is shared through
        /// <see cref="PipStatList.UsesVskillIcon"/>. If the view stops consulting it, the Perks tab
        /// loses its right-pane icon again — the user-reported bug this task fixes.
        /// </summary>
        [Test]
        public void ThePerkIconPath_UsesTheSteamStatInfoCondition()
        {
            string iconBody = SourceLint.MethodBody(SourceLint.ReadStripped(StatViewPath),
                "private Sprite IconFor(string id)");

            Assert.That(iconBody, Does.Contain("UsesVskillIcon"),
                "IconFor must gate on the Steam page2 == 2 || 3 || 6 condition.");
            Assert.That(iconBody, Does.Contain("perkIcons"),
                "IconFor must resolve the perk icon array for Perks and the picker.");
        }

        /// <summary>
        /// The right pane must toggle the vskill image and pass the sub-page's dlvl into the shared
        /// formatter: the picker previews the next rank (dlvl 1), the Perks tab the held rank (0).
        /// </summary>
        [Test]
        public void TheInfoPane_TogglesTheSkillArt_AndForwardsDlvl()
        {
            string source = SourceLint.ReadStripped(StatViewPath);

            string build = SourceLint.MethodBody(source, "private void BuildInfoPane()");
            Assert.That(build, Does.Contain("_infoSkill"),
                "The info pane must build the vskill Image child (visPipInv.skill).");

            string refresh = SourceLint.MethodBody(source, "private void RefreshInfoPane(PipStatRow? row)");
            Assert.That(refresh, Does.Contain("_infoSkill"),
                "Hovering a row must show/hide the vskill illustration.");
            Assert.That(refresh, Does.Contain("MoveInfoText"),
                "Showing the icon must move the description down (PipPage.as:1102).");
            Assert.That(refresh, Does.Contain("DescriptionDlvlFor"),
                "RefreshInfoPane must pass the picker's dlvl = 1 into the description (PipPageStat.as:728-735).");

            string describe = SourceLint.MethodBody(source, "private string Describe(string tip, string id, int dlvl = 0)");
            Assert.That(describe, Does.Contain("formatter.Describe(tip, id, dlvl)"),
                "Describe must forward dlvl to PipEffectDescriptionFormatter.");

            string move = SourceLint.MethodBody(source, "private void MoveInfoText(float flashY)");
            Assert.That(move, Does.Contain("InfoTextBottom"),
                "PipPage.as:1238 — the info field's height must run to the page's bottom edge.");
        }

        /// <summary>
        /// The picker's dimming covers the whole row clip, not just its text fields, and the Perks
        /// rows show the Steam perk icon. Both live in <c>RefreshRow</c>.
        /// </summary>
        [Test]
        public void ThePerksRows_ShowIcons_AndDimViaACanvasGroup()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(StatViewPath),
                "private void RefreshRow(int row, PipStatRow entry)");

            Assert.That(body, Does.Contain("PerksSubPage"),
                "The Perks tab must resolve perk row icons like the picker.");
            Assert.That(body, Does.Contain("_rowGroups"),
                "Row alpha must cover the whole row clip (CanvasGroup), not just the text cells.");
            Assert.That(body, Does.Contain("entry.Alpha"),
                "The row dimming must still read the model's alpha.");
        }

        /// <summary>
        /// <c>butDef</c> sits at the attested <c>PipInfoFrame.CancelButtonX</c> (448.7), not
        /// 34 px to its right.
        /// </summary>
        [Test]
        public void TheCancelButton_UsesTheAttestedX()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(StatViewPath), "private void BuildButtons()");

            Assert.That(body, Does.Contain("CancelButtonX"),
                "butDef must be placed at PipInfoFrame.CancelButtonX (448.7).");
            Assert.That(body, Does.Not.Contain("- 10f"),
                "The old guessed 482.7 offset must not come back.");
        }

        // ── The skill allocation's order of operations ────────────────────────

        /// <summary>
        /// A skill row's click must be handled by the page <b>before</b> the command hook. The
        /// allocation is page state (<c>selSkill</c>, <c>:744-759</c>), and a click that reached
        /// <c>RowActivated</c> first would ask the device to spend a point that the page has not
        /// allocated yet.
        /// </summary>
        [Test]
        public void ASkillClick_IsHandledByThePage_BeforeAnyCommandHook()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(StatViewPath), "internal void OnRowClicked(int rowIndex, bool secondary)");

            int allocate = body.IndexOf("ToggleSkill", System.StringComparison.Ordinal);
            int hook = body.IndexOf("RowActivated", System.StringComparison.Ordinal);

            Assert.That(allocate, Is.GreaterThanOrEqualTo(0),
                "The Skills page's click no longer allocates a point — the page is read-only again.");
            Assert.That(hook, Is.GreaterThan(allocate),
                "`RowActivated` must come after the allocation, or the device is asked to spend a point " +
                "the page has not placed.");
        }

        /// <summary>
        /// The batch is refused whole or not at all: the Oracle sums the deltas and compares the total
        /// with the balance <b>before</b> it writes any of them (<c>PipPageStat.as:989-999</c>).
        /// </summary>
        [Test]
        public void TheSkillBatch_IsCheckedAgainstTheBalance_BeforeAnythingIsWritten()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(StatSourcePath),
                "public bool TrySpendSkillPoints(IReadOnlyList<PipSkillSpend> spends)");

            int check = body.IndexOf("stats.SkillPoints", System.StringComparison.Ordinal);
            int write = body.IndexOf("stats.AddSkill", System.StringComparison.Ordinal);

            Assert.That(check, Is.GreaterThanOrEqualTo(0), "The balance check is gone from the batch.");
            Assert.That(write, Is.GreaterThan(check),
                "The write must follow the check. Writing first would let a batch commit half of itself " +
                "and then refuse — the player's points spent on whichever skill came first in the table.");
        }

        // ── The radiation arm ────────────────────────────────────────────────

        /// <summary>
        /// The rad arm must <b>end</b>. This is the bug, stated as an order: the arm has to charge and
        /// return, and it must not contain the organ write that used to follow it. Both halves are
        /// asserted, because a `return` added after the organ call would leave the limb repaired.
        /// </summary>
        [Test]
        public void TheRadArm_ChargesAndReturns_WithoutReachingTheOrganWrite()
        {
            string block = SourceLint.MethodBody(
                SourceLint.ReadStripped(MedSourcePath), "if (plan.Target == PipMedTarget.Rad)");

            Assert.That(block, Does.Contain("TryCharge"),
                "A rad treatment that is never charged is free exposure removal.");
            Assert.That(block, Does.Contain("RemoveRad"), "The arm must still remove the exposure.");
            Assert.That(block, Does.Contain("return true"),
                "Without the `return`, the arm falls through into the organ tail — the bug this pins.");
            Assert.That(block, Does.Not.Contain("HealOrgan"),
                "The organ write must not be reachable from the rad arm.");
        }
    }
}
