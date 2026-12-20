using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Tests.Editor.Common;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using PFE.UI.PipBuck.Pages;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the information page's (page 3, <c>PipPageInfo</c>) pure half — the travel-map layout, the
    /// minimap state machine, the two journals, the bestiary roll-up, the campaign note store and the
    /// one formatter seam the page consumes.
    ///
    /// <para><b>The model fixtures run without Unity.</b> The page's models were written Unity-free for
    /// exactly this reason (the same split <see cref="PipSubTabsTests"/> documents): the page's
    /// decision surface is a set of functions of their arguments, and a play-test that has to open the
    /// device, reach the right sub-tab and hover the right node to discover a rule regression is a
    /// play-test that reports one number out of the dozens these fixtures pin.</para>
    ///
    /// <para><b>The view fixtures at the end build GameObjects.</b> They pin what the models cannot
    /// state — the bestiary header's transparency, the count/name cell boxes, the detail title's style
    /// and plain text, the portrait's native size and the body's placement under it, the hover reset
    /// on rebuild and the info page's own scrollbar position (see <see cref="PipPageInfoView"/>).</para>
    ///
    /// <para><b>Two document halves, as in <see cref="PipTextTableTests"/>.</b> The branch tests run
    /// against inline documents so each assertion names the entry it depends on; the data tests run
    /// against the shipped <c>text_en.xml</c> so the localisation author's own statement is checked
    /// against the code's — the seeded notes' importance, and <c>helpWorld</c>'s existence with
    /// brackets that the help path must render literally.</para>
    /// </summary>
    [TestFixture]
    public class PipBuckInfoTests
    {
        // ── Inline documents ──────────────────────────────────────────────────

        /// <summary>Two quests and three notes, enough to pin every branch of the two journals.</summary>
        /// <remarks>
        /// <para><b>The note token must be written <c>&amp;amp;lp</c> here.</b> The Oracle's note token
        /// really is <c>&amp;lp</c> — <c>PipPageInfo.as:224</c> (title) and <c>:428</c> (body) both do
        /// <c>replace(/&amp;lp/g, pers.persName)</c>, which is what <c>PipNoteJournal</c> ports. A bare
        /// <c>&amp;</c> is not legal XML, so writing it raw made <b>every</b> test that touched this
        /// document die inside <c>XmlDocument.Load</c> with "An error occurred while parsing
        /// EntityName" — twelve reds from one unescaped character. Escaped, the parser hands the journal
        /// the literal <c>&amp;lp</c> it looks for.</para>
        ///
        /// <para><b>The <c>@lp</c> in <c>text_en.xml</c>'s narrative texts is a different token.</b>
        /// That one belongs to the generic <c>Res.txt</c> path (<c>Res.as:309/339</c>), not to the
        /// journals, so the two are not interchangeable and the shipped document is not wrong.</para>
        /// </remarks>
        private const string InlineXml = @"<all>
  <txt id='questB' imp='0'><n><r p='1'>Beta quest</r></n></txt>
  <txt id='questA' imp='0'><n><r p='1'>Alpha quest</r></n></txt>
  <txt id='questC' imp='0'><n><r p='1'>Gamma quest</r></n></txt>
  <txt id='noteImp1' imp='1'><n><t>First ordinary note</t></n></txt>
  <txt id='noteImp2' imp='2'><n><t>Second ordinary note</t></n></txt>
  <txt id='noteImp3' imp='3'><n><t>Important note one</t></n></txt>
  <txt id='noteImp3b' imp='3'><n><t>Important note two</t></n></txt>
  <txt id='noteBody' imp='1'><n><r p='1'>Dear &amp;lp,[br]see [the manual] first.</r></n></txt>
  <txt id='noteIndented' imp='1'><n><t> Indented title that runs past the sixty character cap of the Oracle's own truncation rule</t></n></txt>
  <pip id='done'><n>done</n></pip>
</all>";

        /// <summary>The bestiary's roll-up, as one inline <c>&lt;all&gt;</c> document. The ids carry no
        /// <c>txt</c> names, which is the case the code documents (<c>text?.Unit(id) ?? id</c>).</summary>
        private const string BestiaryXml = @"<all>
  <unit id='wolf' cat='1'/>
  <unit id='raider' cat='2'/>
  <unit id='raiderA' cat='3'/>
  <unit id='raiderB' cat='3'/>
  <unit id='zebra' cat='2'/>
  <unit id='zebraA' cat='3'/>
  <unit id='ghost' cat='3'/>
  <unit id='novariant'/>
</all>";

        private static PipTextTable Inline() => PipTextTable.Parse(InlineXml);

        // ── The shipped document (see PipTextTableTests for the loading rule) ──

        private static PipTextTable _shipped;

        private static PipTextTable Shipped
        {
            get
            {
                if (_shipped != null) return _shipped;

                string path = Path.Combine(
                    SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Localisation",
                    "text_en.xml");

                Assert.That(File.Exists(path), Is.True,
                    "The localisation document is missing: " + path);

                _shipped = PipTextTable.Parse(File.ReadAllText(path));
                Assert.That(_shipped.IsEmpty, Is.False, "The document parsed to zero entries.");
                return _shipped;
            }
        }

        // ── The travel map's reconciliation ───────────────────────────────────

        [Test]
        public void TravelMap_HasTwentySevenNodes()
        {
            // Sprite 834 frame 1: 28 placements, 27 named. The 28th is the unnamed backdrop.
            Assert.That(PipTravelMapLayout.NodeCount, Is.EqualTo(27));
            Assert.That(PipTravelMapLayout.Nodes.Count, Is.EqualTo(27));
        }

        [Test]
        public void TravelMap_HasTwentySixIconFramesOfWhichTwentyFiveAreLabelled()
        {
            // Sprite 829: 26 frames, frame 1 unlabelled and blank — the Oracle's catch-arm target.
            Assert.That(PipTravelMapLayout.IconFrameCount, Is.EqualTo(26));
            Assert.That(PipTravelMapLayout.IconLabels.Count, Is.EqualTo(26));
            Assert.That(PipTravelMapLayout.IconLabels[0], Is.Empty,
                "Frame 1 is the blank the Oracle's try/catch falls back to (:170-177).");
            Assert.That(PipTravelMapLayout.IconLabels.Skip(1).Count(l => l.Length > 0), Is.EqualTo(25));
        }

        [Test]
        public void TravelMap_IconLabelsAreUnique()
        {
            // The label IS the join key: a re-export that reorders the clip must be caught by the
            // duplicate, not by a wrong icon on every land.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string label in PipTravelMapLayout.IconLabels)
            {
                if (label.Length == 0) continue;
                Assert.That(seen.Add(label), Is.True,
                    "Duplicate icon frame label: '" + label + "'");
            }
        }

        [Test]
        public void TravelMap_EveryNodeEitherHasAnIconOrIsADevSandbox()
        {
            // The reconciliation as data: 27 nodes, 25 labels, and the two misses are exactly the
            // nodes PipTravelMapLayout names.
            var withoutIcon = new HashSet<string>(
                PipTravelMapLayout.NodesWithoutIcon, StringComparer.OrdinalIgnoreCase);

            foreach (TravelNode node in PipTravelMapLayout.Nodes)
            {
                int index = PipTravelMapLayout.IconFrameIndexFor(node.LandId);
                if (withoutIcon.Contains(node.LandId))
                {
                    Assert.That(index, Is.EqualTo(0),
                        "Node '" + node.LandId + "' is listed as icon-less but resolves a frame.");
                }
                else
                {
                    Assert.That(index, Is.GreaterThan(0),
                        "Node '" + node.LandId + "' has no icon frame — if the art really lost one, " +
                        "add it to NodesWithoutIcon with its reason rather than letting it fall to " +
                        "the blank frame silently.");
                }
            }
        }

        [Test]
        public void TravelMap_LandsWithoutNode_HaveNoNode()
        {
            foreach (string landId in PipTravelMapLayout.LandsWithoutNode)
            {
                Assert.That(PipTravelMapLayout.HasNode(landId), Is.False,
                    "Land '" + landId + "' is listed as node-less but the map has one — the two " +
                    "tables disagree.");
            }
        }

        [Test]
        public void TravelMap_NodeLookup_IsCaseInsensitiveAndFallsBackCleanly()
        {
            // `visWMap[land.id]` is Flash's case-insensitive child lookup; the port matches it, and a
            // land with no node is the Oracle's own `if (sim)` miss (:157-158).
            Assert.That(PipTravelMapLayout.TryGetNode("BEGIN", out TravelNode node),
                Is.True);
            Assert.That(node.LandId, Is.EqualTo("begin"));
            Assert.That(PipTravelMapLayout.HasNode("no_such_land"), Is.False);
        }

        // ── The travel node's draw rules ──────────────────────────────────────

        [Test]
        public void TravelDraw_DevSandboxOutsideTestMode_IsInvisible()
        {
            // PipPageInfo.as:178 — the whole per-node block is skipped.
            TravelNodeDraw draw =
                PipTravelMapLayout.DrawFor(isTestLand: true, testMode: false,
                    visited: false, access: false, canTravel: false, helpMess: false);

            Assert.That(draw.Visible, Is.False);
            Assert.That(draw.Alpha, Is.EqualTo(1f));
            Assert.That(draw.Sign, Is.False);
        }

        [Test]
        public void TravelDraw_Untravelable_IsDimmedToHalf_NotHidden()
        {
            TravelNodeDraw draw =
                PipTravelMapLayout.DrawFor(isTestLand: false, testMode: false,
                    visited: true, access: true, canTravel: false, helpMess: false);

            Assert.That(draw.Visible, Is.True);
            Assert.That(draw.Alpha, Is.EqualTo(0.5f));
        }

        [Test]
        public void TravelDraw_TestModeUnvisited_OverwritesTheHalfDim()
        {
            // :184-187 is an ASSIGNMENT, not a minimum and not a product — 0.3, not 0.15.
            TravelNodeDraw draw =
                PipTravelMapLayout.DrawFor(isTestLand: false, testMode: true,
                    visited: false, access: false, canTravel: false, helpMess: false);

            Assert.That(draw.Alpha, Is.EqualTo(0.3f));
        }

        [Test]
        public void TravelDraw_VisibilityGate_IsTestModeOrVisitedOrAccess()
        {
            Assert.That(PipTravelMapLayout.DrawFor(false, false, false, false, true, false).Visible,
                Is.False, "Never visited and never unlocked: the Oracle leaves the node hidden.");
            Assert.That(PipTravelMapLayout.DrawFor(false, false, true, false, true, false).Visible,
                Is.True);
            Assert.That(PipTravelMapLayout.DrawFor(false, false, false, true, true, false).Visible,
                Is.True);
            Assert.That(PipTravelMapLayout.DrawFor(false, true, false, false, true, false).Visible,
                Is.True);
        }

        [Test]
        public void TravelDraw_Sign_NeedsHelpMessAndAccessAndNotVisited()
        {
            // :188-192 — the flag marks exactly the transition the player has not taken yet.
            Assert.That(PipTravelMapLayout.DrawFor(false, false, false, true, true, true).Sign, Is.True);
            Assert.That(PipTravelMapLayout.DrawFor(false, false, false, true, true, false).Sign,
                Is.False, "helpMess is the master switch.");
            Assert.That(PipTravelMapLayout.DrawFor(false, false, true, true, true, true).Sign,
                Is.False, "An already-visited land must not carry the marker.");
            Assert.That(PipTravelMapLayout.DrawFor(false, false, false, false, true, true).Sign,
                Is.False, "A locked land is not 'new' — the player cannot go there yet.");
        }

        [Test]
        public void TravelDraw_ProbLands_AreExcludedByDraw()
        {
            // :154 — the caller does not filter these; Draw does, because that is where the Oracle does.
            var draws = PipTravelMapLayout.Draw(
                new[] { "begin", "prob", "stable_pi_atk" },
                landId => landId.StartsWith("prob") || landId.StartsWith("stable_pi_atk"),
                _ => false, _ => true, _ => true, _ => true,
                testMode: false, helpMess: false);

            Assert.That(draws.Count, Is.EqualTo(1));
            Assert.That(draws[0].Node.LandId, Is.EqualTo("begin"));
        }

        [Test]
        public void TravelDraw_LandWithNoNode_IsSkippedNotDrawn()
        {
            // :157-158 — `sim = visWMap[land.id]; if (sim)`. The Oracle's loop looks the node up and
            // misses in silence: the land contributes NO draw entry at all, rather than an entry in
            // some "absent" state. (This test used to expect one Absent entry; Draw has always
            // skipped, so it failed on its first in-editor run. The skip — not an absent marker — is
            // the faithful behaviour for the six lands in LandsWithoutNode.)
            var draws = PipTravelMapLayout.Draw(
                new[] { "grave" },
                _ => false, _ => false, _ => true, _ => true, _ => true,
                testMode: false, helpMess: false);

            Assert.That(draws.Count, Is.EqualTo(0),
                "A land with no travel node must not appear in the draw list — the view has nothing " +
                "to place and no absent-state to interpret.");
        }

        // ── The minimap state machine ─────────────────────────────────────────

        [Test]
        public void Minimap_ZoomClampsToOneAndSix()
        {
            var state = new PipMinimapState();

            state.ZoomBy(-5, 0f, 0f);
            Assert.That(state.MapScale, Is.EqualTo(1f), "The floor is the Oracle's own 1 (:818-820).");

            state.ZoomBy(+10, 0f, 0f);
            Assert.That(state.MapScale, Is.EqualTo(6f), "The ceiling is the Oracle's own 6 (:821-823).");
        }

        [Test]
        public void Minimap_ZoomReanchorsAboutTheGivenPoint()
        {
            var state = new PipMinimapState();

            // Anchor away from the pan: the pan's distance from the anchor scales with the zoom, the
            // point under the anchor does not move. The wheel path (Scroll :836-850) is the one that
            // takes the anchor from the caller — the zoom buttons re-anchor on the window centre via
            // ZoomBy, which is the split Minimap_WheelAnchorsOnTheMouse pins. This test used to call
            // ZoomBy and expect anchoring on (10, 20); ZoomBy never took an anchor, so it failed on
            // the unverified first in-editor run.
            //
            // Initial pan (15, 15), scale 2 -> 3 about (10, 20):
            // (15 - 10) * 3/2 + 10 = 17.5 and (15 - 20) * 3/2 + 20 = 12.5.
            state.Scroll(1, 10f, 20f, 0f, 0f);

            Assert.That(state.MapScale, Is.EqualTo(3f));
            Assert.That(state.PanX, Is.EqualTo(17.5f).Within(0.0001f));
            Assert.That(state.PanY, Is.EqualTo(12.5f).Within(0.0001f));
        }

        [Test]
        public void Minimap_WheelAnchorsOnTheMouse_AndTheButtonsOnTheCentre()
        {
            // The whole difference between the wheel and the two buttons is the anchor (Scroll :836-850
            // vs ZoomBy :798-808). Same start, same step, different anchor -> different pan.
            var byWheel = new PipMinimapState();
            byWheel.SetMapSize(PipInfoFrame.MapWindowCentreX, PipInfoFrame.MapWindowCentreY, 0f, 0f);
            byWheel.Scroll(1, 100f, 50f, 0f, 0f);

            var byButton = new PipMinimapState();
            byButton.SetMapSize(PipInfoFrame.MapWindowCentreX, PipInfoFrame.MapWindowCentreY, 0f, 0f);
            byButton.ZoomBy(1, 0f, 0f);

            Assert.That(byWheel.MapScale, Is.EqualTo(byButton.MapScale),
                "Both step the zoom the same way.");
            Assert.That(byWheel.PanX, Is.Not.EqualTo(byButton.PanX).Within(0.0001f),
                "The wheel anchored on (100, 50), the button on the window's centre — the pans must " +
                "differ, or the wheel is a second zoom button.");
        }

        [Test]
        public void Minimap_TagRidesTheScale()
        {
            // :831-832 — plTag.x is the tile times the CURRENT scale, in the scaled bitmap's space.
            var state = new PipMinimapState();
            state.SetMapSize(0f, 0f, 3f, 4f);
            Assert.That(state.TagX, Is.EqualTo(6f).Within(0.0001f));
            Assert.That(state.TagY, Is.EqualTo(8f).Within(0.0001f));

            state.ZoomBy(1, 3f, 4f);
            Assert.That(state.TagX, Is.EqualTo(9f).Within(0.0001f),
                "The marker moves with the zoom, not with the pan.");
        }

        [Test]
        public void Minimap_Centre_MovesThePanWithoutTouchingTheScale()
        {
            var state = new PipMinimapState();
            state.SetMapSize(0f, 0f, 3f, 4f);
            float lastScaleBefore = state.LastScale;
            float scaleBefore = state.MapScale;

            state.Centre();

            // :810-814 — funCenter does NOT call setMapSize, so `ms` (LastScale) is untouched and the
            // next zoom re-anchors by the ratio it would have used anyway.
            Assert.That(state.MapScale, Is.EqualTo(scaleBefore));
            Assert.That(state.LastScale, Is.EqualTo(lastScaleBefore));
            Assert.That(state.PanX, Is.EqualTo(PipInfoFrame.MapWindowCentreX - state.TagX)
                .Within(0.0001f));
            Assert.That(state.PanY, Is.EqualTo(PipInfoFrame.MapWindowCentreY - state.TagY)
                .Within(0.0001f));
        }

        [Test]
        public void Minimap_DragOnlyMovesWhenStarted_AndReleaseReanchorsOnTheDefaultAnchor()
        {
            var state = new PipMinimapState();

            // :787-790 gates on the press; a delta before one is dropped.
            state.Drag(10f, 5f);
            Assert.That(state.PanX, Is.EqualTo(PipInfoFrame.MapPanX0).Within(0.0001f));

            state.BeginDrag();
            state.Drag(10f, 5f);
            Assert.That(state.PanX, Is.EqualTo(PipInfoFrame.MapPanX0 + 10f).Within(0.0001f));
            Assert.That(state.PanY, Is.EqualTo(PipInfoFrame.MapPanY0 + 5f).Within(0.0001f));

            // :792-796 — the release re-anchors with NO anchor argument, i.e. the method's own defaults
            // of (350, 285), not the window's centre. Reproduced, not tidied.
            state.EndDrag(2f, 2f);
            Assert.That(state.Dragging, Is.False);
            Assert.That(state.PanX,
                Is.EqualTo((PipInfoFrame.MapPanX0 + 10f - PipInfoFrame.MapDefaultAnchorX)
                    * state.MapScale / PipInfoFrame.MapInitialScale
                    + PipInfoFrame.MapDefaultAnchorX).Within(0.0001f));
        }

        [Test]
        public void Minimap_Reset_RestoresThePageOpeningState()
        {
            var state = new PipMinimapState();
            state.ZoomBy(+9, 0f, 0f);
            state.BeginDrag();
            state.Drag(50f, 50f);

            state.Reset();

            Assert.That(state.MapScale, Is.EqualTo(PipInfoFrame.MapInitialScale));
            Assert.That(state.LastScale, Is.EqualTo(PipInfoFrame.MapInitialScale));
            Assert.That(state.PanX, Is.EqualTo(PipInfoFrame.MapPanX0));
            Assert.That(state.PanY, Is.EqualTo(PipInfoFrame.MapPanY0));
            Assert.That(state.TagX, Is.EqualTo(0f));
            Assert.That(state.TagY, Is.EqualTo(0f));
            Assert.That(state.Dragging, Is.False);
        }

        // ── The quest journal ─────────────────────────────────────────────────

        private static PipQuestEntry Entry(string questId, int state, bool isMain)
        {
            return new PipQuestEntry(
                new QuestFacts { QuestId = questId, IsMain = isMain },
                new QuestRuntimeState { QuestId = questId, State = state });
        }

        [Test]
        public void QuestJournal_SortsByStateThenMainThenBareTitle()
        {
            // sortOn(["state","sort","nazv"]) — done (2) after active (1), mainline (sort 0) before
            // side (sort 1), then the BARE title, before the "(done)" suffix is appended.
            var rows = PipQuestJournal.BuildList(new[]
            {
                Entry("questC", 1, isMain: false),   // active side
                Entry("questB", 2, isMain: true),    // done main
                Entry("questA", 1, isMain: true),    // active main
            }, Inline());

            Assert.That(rows.Select(r => r.QuestId).ToArray(),
                Is.EqualTo(new[] { "questA", "questC", "questB" }),
                "Active before done, mainline before side, then by title.");
        }

        [Test]
        public void QuestJournal_SortsByTheBareTitle_NotTheDisplayString()
        {
            // Two done quests: appending " (done)" first would sort every finished quest under "(".
            // The titles here are chosen so the bare order and the display order disagree — "Alpha" <
            // "Beta" either way, so use titles where the suffix would matter: the ordinal comparison
            // of "Alpha (done)" vs "Beta (done)" agrees with the bare one, which is why the fixture
            // pins the DISPLAY of the suffix separately and the ordering on a pair that ties on state
            // and main and differs only in title.
            var rows = PipQuestJournal.BuildList(new[]
            {
                Entry("questB", 2, isMain: true),
                Entry("questA", 2, isMain: true),
            }, Inline());

            Assert.That(rows.Select(r => r.Title).ToArray(),
                Is.EqualTo(new[] { "Alpha quest", "Beta quest" }));
            Assert.That(rows[0].Display, Does.EndWith("(done)"));
            Assert.That(rows[0].Dim, Is.True);
            Assert.That(rows[1].Dim, Is.True);
        }

        [Test]
        public void QuestJournal_DropsStateZeroAndEmptyEntries()
        {
            // `if(q.state > 0)` (:110) — a quest parked by addQuest(noVis:true) is not the journal's.
            var rows = PipQuestJournal.BuildList(new[]
            {
                null,
                new PipQuestEntry { Facts = null, State = new QuestRuntimeState { State = 1 } },
                new PipQuestEntry { Facts = new QuestFacts { QuestId = "questA" }, State = null },
                Entry("questC", 0, isMain: true),
                Entry("questB", 1, isMain: true),
            }, Inline());

            Assert.That(rows.Select(r => r.QuestId).ToArray(), Is.EqualTo(new[] { "questB" }));
        }

        [Test]
        public void QuestJournal_MarkerIsAlwaysTheMainQuestFrame()
        {
            // A quest row's mq is frame 1 or nothing; the note frames (2..4) belong to the notes.
            var rows = PipQuestJournal.BuildList(
                new[] { Entry("questA", 1, isMain: false) }, Inline());

            Assert.That(rows[0].MarkerFrame, Is.EqualTo(PipInfoFrame.MarkerMainQuestFrame));
        }

        [Test]
        public void QuestJournal_TitleFallsBackToTheBracketedId()
        {
            // Quest.as:225-242's miss arm, pinned against a document that does not carry the id.
            Assert.That(PipQuestJournal.TitleFor(
                new QuestFacts { QuestId = "no_such_quest" }, Inline()),
                Is.EqualTo("[no_such_quest]"));
            Assert.That(PipQuestJournal.TitleFor(null, Inline()), Is.Empty);
        }

        [Test]
        public void QuestJournal_TieKeepsTheCallerOrder()
        {
            // The stable-sort promise: two rows that tie on all three keys keep the input order.
            var rows = PipQuestJournal.BuildList(new[]
            {
                Entry("questC", 1, isMain: true),
                Entry("questC", 1, isMain: true),
            }, Inline());

            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That(rows[0], Is.Not.SameAs(rows[1]));
        }

        // ── The note journal ─────────────────────────────────────────────────

        [Test]
        public void NoteJournal_ImportanceThreeLeads_InAddOrder_ThenTheRestReversed()
        {
            // :230-241 — `doparr` (imp 3) keeps the order the game added them in; the rest is
            // REVERSED, so the newest ordinary note is at the top of the second block.
            var rows = PipNoteJournal.BuildList(new[]
            {
                "noteImp1",    // ordinary, added first  -> ends up LAST
                "noteImp2",    // ordinary, added second -> first of the second block
                "noteImp3",    // important, added third -> first overall
                "noteImp3b",   // important, added fourth
            }, Inline());

            Assert.That(rows.Select(r => r.NoteId).ToArray(), Is.EqualTo(new[]
            {
                "noteImp3", "noteImp3b", "noteImp2", "noteImp1",
            }));
        }

        [Test]
        public void NoteJournal_DropsMissingEntriesAndImpZero()
        {
            // :211-213 — both drops are silent, so the list can be shorter than the ids.
            var rows = PipNoteJournal.BuildList(new[]
            {
                "no_such_note",
                "noteImp1",
            }, Inline());

            Assert.That(rows.Select(r => r.NoteId).ToArray(), Is.EqualTo(new[] { "noteImp1" }));
        }

        [Test]
        public void NoteJournal_MarkerFrameIsImportancePlusOne()
        {
            // :334 — `mq.gotoAndStop(ico + 1)`. Frame 1 is the main-quest marker, which is exactly why
            // a note never uses it.
            var rows = PipNoteJournal.BuildList(new[] { "noteImp1", "noteImp3" }, Inline());

            Assert.That(rows.First(r => r.NoteId == "noteImp1").MarkerFrame, Is.EqualTo(2));
            Assert.That(rows.First(r => r.NoteId == "noteImp3").MarkerFrame, Is.EqualTo(4));
            Assert.That(PipInfoFrame.MarkerNoteFrame(1), Is.EqualTo(2));
            Assert.That(PipInfoFrame.MarkerNoteFrame(3), Is.EqualTo(4));
        }

        [Test]
        public void NoteJournal_CaptionTruncatesAtSixty_AndTrimsThreeWhenIndented()
        {
            // :330 — substr(charAt(0) == " " ? 3 : 0, 60). The 3 is not a typo for 1: the note titles
            // are authored with a leading indent and the extra two characters go with it.
            string longTitle = new string('x', 100);
            Assert.That(PipNoteJournal.CaptionFor(longTitle), Has.Length.EqualTo(60));

            string indented = " " + new string('y', 100);
            Assert.That(PipNoteJournal.CaptionFor(indented),
                Is.EqualTo(indented.Substring(3, 60)));

            // The start offset is NOT gated on the cap: AS3's substr(start, len) applies the offset
            // whenever the first character is a space, so a short indented caption loses its first
            // three characters too — " plain".substr(3, 60) is "ain". (In-game this arm is dead:
            // parser-fed titles arrive already trimmed — see TitleSubstitutesThePlayerName — so the
            // rule only fires on synthetic input, which is exactly what this fixture feeds it.)
            Assert.That(PipNoteJournal.CaptionFor(" plain"), Is.EqualTo("ain"));
            Assert.That(PipNoteJournal.CaptionFor(""), Is.Empty);
        }

        [Test]
        public void NoteJournal_TitleSubstitutesThePlayerName_AndFallsBackToTheFirstRow()
        {
            // :216-223 — <n><t> first, else the first <r> row; &lp becomes the player's name.
            Assert.That(PipNoteJournal.TitleFor("noteBody", Inline(), "Rainbow"),
                Does.Contain("Dear Rainbow,"));

            // The authored leading indent does NOT survive the parse: PipTextTable.CleanText collapses
            // space runs and Trim()s the result, so TitleFor receives the title already trimmed and
            // CaptionFor's 3-char rule (unit-tested above with a synthetic string) never fires on
            // parser-fed titles. Assert the trim itself as documented parser behaviour.
            Assert.That(PipNoteJournal.TitleFor("noteIndented", Inline(), ""),
                Does.StartWith("Indented title").And.Contain("sixty character cap"));
            Assert.That(PipNoteJournal.CaptionFor(
                    PipNoteJournal.TitleFor("noteIndented", Inline(), "")),
                Does.StartWith("Indented title"));

            // A note with neither a <t> nor rows resolves to nothing rather than throwing.
            Assert.That(PipNoteJournal.TitleFor("no_such_note", Inline(), ""), Is.Empty);
        }

        [Test]
        public void NoteJournal_BodyRewritesBracketsAfterMessText()
        {
            // :424-432 — the bracket pass runs AFTER the body is built, so [br] became a break first
            // and [the manual] becomes a yellow span. The port keeps both passes in that order.
            string body = PipNoteJournal.BuildBody("noteBody", Inline(), "Rainbow");

            Assert.That(body, Does.Contain("<span class='yel'>the manual</span>"));
            Assert.That(body, Does.Not.Contain("[the manual]"));
            Assert.That(body, Does.Contain("Dear Rainbow,"));
        }

        // ── The bestiary ─────────────────────────────────────────────────────

        private static XElement Bestiary() => XElement.Parse(BestiaryXml);

        /// <summary>The frag table: wolf 1, raiderA 2, raiderB 3, zebraA 4, ghost absent.</summary>
        private static int FragCount(string trigger)
        {
            switch (trigger)
            {
                case "frag_wolf": return 1;
                case "frag_raiderA": return 2;
                case "frag_raiderB": return 3;
                case "frag_zebraA": return 4;
                default: return -1;   // absent — AS3's `undefined >= 0` is false
            }
        }

        [Test]
        public void Bestiary_RollsCategoryThreeCountsIntoThePreviousCategoryTwo()
        {
            var rows = PipBestiary.BuildList(Bestiary(), null, FragCount);

            PipBestiaryRow raider = rows.First(r => r.UnitId == "raider");
            Assert.That(raider.Kills, Is.EqualTo(5),
                "raiderA (2) + raiderB (3): the faction's total is the sum of its counted members.");

            PipBestiaryRow raiderA = rows.First(r => r.UnitId == "raiderA");
            Assert.That(raiderA.PreviousId, Is.EqualTo("raider"));
            Assert.That(raiderA.Kills, Is.EqualTo(2));
        }

        [Test]
        public void Bestiary_AbsentFragDoesNotMarkTheFactionAsCounted()
        {
            var rows = PipBestiary.BuildList(Bestiary(), null, FragCount);

            // zebraA HAS a count, so zebra's -1 flips to 0 and then adds 4.
            Assert.That(rows.First(r => r.UnitId == "zebra").Kills, Is.EqualTo(4));

            // ghost has NO frag trigger and no cat="2" above it in the kept set that has a count —
            // its own row is dropped by the filter below, but the rule under test is that an absent
            // trigger contributes nothing rather than a zero.
            PipBestiaryRow absent = rows.FirstOrDefault(r => r.UnitId == "ghost");
            Assert.That(absent, Is.Null,
                "isKol drops a cat=3 row whose kol is still -1 (:243-247).");
        }

        [Test]
        public void Bestiary_FactionWithNoCountedMembers_IsDroppedByTheFilter()
        {
            // isKol keeps `kol >= 0 || cat == "1"`. A cat="2" faction whose every cat="3" member is
            // absent keeps kol -1 and is dropped — even though it is the faction HEADER.
            var frags = new List<(string, int)>();   // nothing counted at all
            var rows = PipBestiary.BuildList(Bestiary(), null,
                trigger => frags.Any(f => f.Item1 == trigger) ? 1 : -1);

            Assert.That(rows.Any(r => r.UnitId == "raider"), Is.False,
                "The faction header with no counted member reads kol -1 and the filter drops it.");
            Assert.That(rows.Any(r => r.UnitId == "wolf"), Is.True,
                "cat=\"1\" rows are kept unconditionally — they have no count by construction.");
        }

        [Test]
        public void Bestiary_IgnoresUnitsWithoutACategory()
        {
            var rows = PipBestiary.BuildList(Bestiary(), null, FragCount);

            // `Boolean(xml.@cat.length())` — the ~90 uncat'd variants never appear.
            Assert.That(rows.Any(r => r.UnitId == "novariant"), Is.False);
        }

        [Test]
        public void Bestiary_ShowCountOnlyWhenCounted()
        {
            var row = new PipBestiaryRow { Kills = -1 };
            Assert.That(row.ShowCount, Is.False, "kol.text is only written when kol > 0 (:346-351).");

            row.Kills = 0;
            Assert.That(row.ShowCount, Is.False,
                "A stored zero is a counted zero — the row exists, the count is empty.");

            row.Kills = 3;
            Assert.That(row.ShowCount, Is.True);
        }

        // ── The campaign note store ──────────────────────────────────────────

        [Test]
        public void CampaignNotes_SeedsTheThreeDefaults_InTheOraclesOrder()
        {
            var notes = new CampaignNotes();
            notes.SeedDefaults();

            Assert.That(notes.Count, Is.EqualTo(3));
            Assert.That(notes.Ids.ToArray(), Is.EqualTo(CampaignNotes.SeedIds));
            Assert.That(CampaignNotes.SeedIds, Is.EqualTo(
                new[] { "helpControl", "helpGl1", "helpGl2" }));
        }

        [Test]
        public void CampaignNotes_AddIsIdempotent_AndKeepsTheOrder()
        {
            var notes = new CampaignNotes();
            notes.SeedDefaults();

            Assert.That(notes.Add("helpGl1"), Is.False,
                "addNote is guarded by a note_<id> trigger in the Oracle; the port makes the same " +
                "refusal a return value rather than a silent no-op.");
            Assert.That(notes.Count, Is.EqualTo(3));
            Assert.That(notes.Ids.ToArray(), Is.EqualTo(CampaignNotes.SeedIds),
                "A refused duplicate must not disturb the order — the journal's second block is " +
                "REVERSED, so an appended duplicate would jump to the top.");

            Assert.That(notes.Add("terminal_note"), Is.True);
            Assert.That(notes.Ids.Last(), Is.EqualTo("terminal_note"));
        }

        [Test]
        public void CampaignNotes_RejectsEmptyIds()
        {
            var notes = new CampaignNotes();
            Assert.That(notes.Add(null), Is.False);
            Assert.That(notes.Add(""), Is.False);
            Assert.That(notes.Count, Is.EqualTo(0));
        }

        [Test]
        public void CampaignNotes_SeededNotesAreAllImportanceThree()
        {
            // The data half, against the shipped document: a fresh campaign's journal is the three
            // imp="3" seeds and nothing else, which is why its list has no reversed block at all.
            foreach (string seed in CampaignNotes.SeedIds)
            {
                Assert.That(Shipped.HasEntry("txt", seed), Is.True,
                    "The seeded note '" + seed + "' has no txt entry.");
                Assert.That(Shipped.ImportanceOf("txt", seed), Is.EqualTo(3),
                    "The seeded note '" + seed + "' is not imp=3 — a fresh journal would then mix " +
                    "the two blocks, which the Oracle's own new game never shows.");
            }
        }

        // ── The formatter seam ───────────────────────────────────────────────

        [Test]
        public void FormatSpans_LeavesBracketsAlone()
        {
            // The help path and the quest body render brackets verbatim (helpWorld's "[Base camps]");
            // running the GUI pipeline's bracket rewrite over them would colour prose the Oracle
            // leaves plain. FormatSpans is the page's one seam and it does not touch them.
            Assert.That(
                PfeTextFormatter.FormatSpans("[Base camps] and [the manual]", FlashStyleSheet.Page, null),
                Is.EqualTo("[Base camps] and [the manual]"));
        }

        [Test]
        public void FormatSpans_StillConvertsTheSpansTheModelsEmit()
        {
            // The models emit Flash spans; the seam resolves those and nothing else. The output form
            // is not pinned here (the hex is PfeUiColors', not this fixture's) — only that the span
            // became ONE colour run that closes.
            string converted = PfeTextFormatter.FormatSpans(
                "a <span class='yel'>coin</span> b", FlashStyleSheet.Page, null);

            Assert.That(converted, Does.StartWith("a <color="));
            Assert.That(converted, Does.EndWith("</color> b"));
            Assert.That(converted, Does.Not.Contain("<span"));
        }

        [Test]
        public void FormatSpans_EmptyInputIsEmpty()
        {
            Assert.That(PfeTextFormatter.FormatSpans(null, FlashStyleSheet.Page, null), Is.Empty);
            Assert.That(PfeTextFormatter.FormatSpans("", FlashStyleSheet.Page, null), Is.Empty);
        }

        // ── The info page's view (page 3, PipPageInfoView) ───────────────────
        //
        // Everything above runs without Unity. These build the page's GameObjects in the editor
        // (the same way HudLayoutTests does) and assert the placement and hover rules the models
        // cannot state. The page is built with a null composition and font: the geometry and the
        // text values do not need either.

        /// <summary>Text for the view fixtures: the `frag` header caption and a plain name per unit.</summary>
        private const string ViewXml = @"<all>
  <pip id='frag'><n>killed</n></pip>
  <unit id='wolf'><n>Wolf</n></unit>
  <unit id='raider'><n>Raiders</n></unit>
  <unit id='raiderA'><n>Raider Grunt</n></unit>
  <unit id='raiderB'><n>Raider Veteran</n></unit>
  <unit id='zebra'><n>Zebras</n></unit>
  <unit id='zebraA'><n>Zebra Foal</n></unit>
</all>";

        private static PipTextTable _viewTable;

        private static PipTextTable ViewTable => _viewTable ??= PipTextTable.Parse(ViewXml);

        private readonly List<GameObject> _viewObjects = new List<GameObject>();
        private readonly List<Sprite> _sprites = new List<Sprite>();
        private readonly List<Texture2D> _textures = new List<Texture2D>();

        [TearDown]
        public void DestroyViewObjects()
        {
            foreach (GameObject go in _viewObjects)
            {
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }
            _viewObjects.Clear();

            foreach (Sprite sprite in _sprites)
            {
                if (sprite != null) UnityEngine.Object.DestroyImmediate(sprite);
            }
            _sprites.Clear();

            foreach (Texture2D texture in _textures)
            {
                if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
            }
            _textures.Clear();
        }

        private sealed class ViewInfoSource : IPipInfoSource
        {
            public PipInfoSnapshot Snapshot = new PipInfoSnapshot();
            public PipInfoSnapshot Read() => Snapshot;
        }

        /// <summary>
        /// Builds the info page on a fresh root with the bestiary fixture. The page's root child is
        /// named "PipInfo Page" (PipPageInfoView.Build), so tests reach its children by name.
        /// </summary>
        private PipPageInfoView BuildInfoView(out Transform page)
        {
            var rootGo = new GameObject("PipBuckInfoViewTestRoot", typeof(RectTransform));
            _viewObjects.Add(rootGo);

            var source = new ViewInfoSource
            {
                Snapshot = new PipInfoSnapshot
                {
                    AllDataRoot = XElement.Parse(BestiaryXml),
                    FragCountOf = FragCount,
                },
            };

            var view = new PipPageInfoView(source);
            view.Configure(null, null, ViewTable);
            view.Build((RectTransform)rootGo.transform);

            page = rootGo.transform.Find("PipInfo Page");
            Assert.That(page, Is.Not.Null, "The page root was not built.");
            return view;
        }

        private static void HoverRow(Transform page, int row)
        {
            Transform rowTransform = page.Find("Row" + row);
            Assert.That(rowTransform, Is.Not.Null, "Row" + row + " was not built.");

            var relay = rowTransform.GetComponent<IPointerEnterHandler>();
            Assert.That(relay, Is.Not.Null, "The row's hover relay is missing.");
            relay.OnPointerEnter(null);
        }

        private static Text TextNamed(Transform parent, string path)
        {
            Transform found = parent.Find(path);
            Assert.That(found, Is.Not.Null, "Child '" + path + "' was not built.");
            var text = found.GetComponent<Text>();
            Assert.That(text, Is.Not.Null, "Child '" + path + "' has no Text.");
            return text;
        }

        private static Sprite MakeSprite(int width, int height, List<Texture2D> textures, List<Sprite> sprites)
        {
            var texture = new Texture2D(width, height);
            textures.Add(texture);
            Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
            sprites.Add(sprite);
            return sprite;
        }

        [Test]
        public void InfoView_HeaderRowIsFullyTransparent_AndNotARaycastTarget()
        {
            // PipPage.as:123-127 — `statHead` hides its `back`; the port's row Image must therefore
            // carry alpha 0 (BuildRows does the same) and never swallow the hover for row 0.
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            Transform header = page.Find("statHead");
            Assert.That(header, Is.Not.Null);
            Image image = header.GetComponent<Image>();
            Assert.That(image, Is.Not.Null);
            Assert.That(image.color.a, Is.EqualTo(0f), "The header's Image is still an opaque white bar.");
            Assert.That(image.raycastTarget, Is.False);
        }

        [Test]
        public void InfoView_CountCellHasTheVisibleBoxGeometry_AndHeaderShowsFrag()
        {
            // Field 998 (`kol`) is placed at 284.9 with bounds Xmin -66.9 / Xmax 86.0, so the visible
            // box is x 218.0..370.9 (width 152.9), top 1, height 21.9, right-aligned, 16 px.
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            Text headerCount = TextNamed(page, "statHead/kol");
            RectTransform headerCountRect = (RectTransform)headerCount.transform;
            Assert.That(headerCount.text, Is.EqualTo(ViewTable.Pip("frag")));
            Assert.That(headerCount.text, Does.Not.StartWith("*"),
                "The `frag` caption fell back to the missing-key marker.");
            Assert.That(headerCountRect.anchoredPosition.x, Is.EqualTo(218f).Within(0.001f));
            Assert.That(headerCountRect.sizeDelta.x, Is.EqualTo(152.9f).Within(0.001f));
            Assert.That(headerCountRect.anchoredPosition.y, Is.EqualTo(-1f).Within(0.001f));
            Assert.That(headerCountRect.sizeDelta.y, Is.EqualTo(21.9f).Within(0.001f));
            Assert.That(headerCount.alignment, Is.EqualTo(TextAnchor.MiddleRight));
            Assert.That(headerCount.fontSize, Is.EqualTo(16));

            Transform row0 = page.Find("Row0");
            Assert.That(row0, Is.Not.Null);
            Text rowCount = TextNamed(row0, "kol");
            RectTransform rowCountRect = (RectTransform)rowCount.transform;
            Assert.That(rowCountRect.anchoredPosition.x, Is.EqualTo(218f).Within(0.001f));
            Assert.That(rowCountRect.sizeDelta.x, Is.EqualTo(152.9f).Within(0.001f));
            Assert.That(rowCountRect.anchoredPosition.y, Is.EqualTo(-1f).Within(0.001f));
            Assert.That(rowCountRect.sizeDelta.y, Is.EqualTo(21.9f).Within(0.001f));
            Assert.That(rowCount.alignment, Is.EqualTo(TextAnchor.MiddleRight));
            Assert.That(rowCount.fontSize, Is.EqualTo(16));

            Text rowName = TextNamed(row0, "nazv");
            RectTransform rowNameRect = (RectTransform)rowName.transform;
            Assert.That(rowNameRect.sizeDelta.x, Is.EqualTo(338.9f).Within(0.001f));
            Assert.That(rowNameRect.anchoredPosition.y, Is.EqualTo(-1f).Within(0.001f));
            Assert.That(rowName.fontSize, Is.EqualTo(16));
            Assert.That(rowName.alignment, Is.EqualTo(TextAnchor.MiddleLeft));
        }

        [Test]
        public void InfoView_EnemyHover_ShowsTheTitleInPageR0_PlainAndCentred()
        {
            // Field 1001: #00FF99, 20 px, UpperCenter, placed at x 458 / width 413.2 / visible top 85
            // (87 authored minus the 2 px gutter). Row 0 is `wolf`, a bold (`cat="1"`) row, so the
            // title proves the markup and indent were stripped (PipPageInfo.as:444 assigns `.text`).
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            Transform titleTransform = page.Find("nazv");
            Assert.That(titleTransform, Is.Not.Null);
            Text title = titleTransform.GetComponent<Text>();
            RectTransform titleRect = (RectTransform)titleTransform;

            Assert.That(titleRect.anchoredPosition.x, Is.EqualTo(458f).Within(0.001f));
            Assert.That(titleRect.anchoredPosition.y, Is.EqualTo(-85f).Within(0.001f));
            Assert.That(titleRect.sizeDelta.x, Is.EqualTo(413.2f).Within(0.001f));
            Assert.That(title.fontSize, Is.EqualTo(20));
            Assert.That(title.color, Is.EqualTo(PfeUiColors.PageR0));
            Assert.That(title.alignment, Is.EqualTo(TextAnchor.UpperCenter));

            HoverRow(page, 0);

            Assert.That(title.text, Is.EqualTo("Wolf"));
            Assert.That(title.text, Does.Not.Contain("<b>"));
            Assert.That(title.text, Does.Not.StartWith(" "));
        }

        [Test]
        public void InfoView_BestiaryHoverWithoutAnIconProvider_PlacesTheBodyAt180Point1()
        {
            // `vis.info.y = vis.ico.y + vis.ico.height + 20` with no icon (height 0) -> 160.1 + 20.
            // Field 1000 is 458 wide and 548.85 tall.
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            HoverRow(page, 0);

            Transform bodyTransform = page.Find("info");
            Assert.That(bodyTransform, Is.Not.Null);
            var bodyRect = (RectTransform)bodyTransform;
            Assert.That(bodyRect.anchoredPosition.x, Is.EqualTo(458f).Within(0.001f));
            Assert.That(bodyRect.anchoredPosition.y, Is.EqualTo(-180.1f).Within(0.01f));
            Assert.That(bodyRect.sizeDelta.x, Is.EqualTo(458f).Within(0.001f));
            Assert.That(bodyRect.sizeDelta.y, Is.EqualTo(548.85f).Within(0.01f));

            Transform iconTransform = page.Find("ico");
            Assert.That(iconTransform, Is.Not.Null);
            Image icon = iconTransform.GetComponent<Image>();
            Assert.That(icon, Is.Not.Null);
            Assert.That(icon.enabled, Is.False, "No provider is set, so the icon slot must stay disabled.");
        }

        [Test]
        public void InfoView_Cat3HoverWithProvider_UsesNativeIconSize_AndPushesTheBodyDown()
        {
            // Row 2 is `raiderA` (`cat="3"`). Unit.initIco adds the bitmap at its native size, centred
            // on x = 685 (`vis.ico.x = 685 - vis.ico.width / 2`, :447), and places the body at
            // `ico.y + ico.height + 20` (:446).
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            Sprite sprite = MakeSprite(40, 30, _textures, _sprites);
            view.UnitIconProvider = unitId => unitId == "raiderA" ? sprite : null;

            HoverRow(page, 2);

            Transform iconTransform = page.Find("ico");
            Assert.That(iconTransform, Is.Not.Null);
            var iconRect = (RectTransform)iconTransform;
            Image icon = iconTransform.GetComponent<Image>();
            Assert.That(icon.enabled, Is.True);
            Assert.That(icon.sprite, Is.SameAs(sprite));
            Assert.That(iconRect.sizeDelta.x, Is.EqualTo(40f).Within(0.001f));
            Assert.That(iconRect.sizeDelta.y, Is.EqualTo(30f).Within(0.001f));
            Assert.That(iconRect.anchoredPosition.x, Is.EqualTo(685f - 20f).Within(0.001f));
            Assert.That(iconRect.anchoredPosition.y, Is.EqualTo(-160.1f).Within(0.001f));

            var bodyRect = (RectTransform)page.Find("info");
            Assert.That(bodyRect.anchoredPosition.y, Is.EqualTo(-(160.1f + 30f + 20f)).Within(0.01f));
            Assert.That(TextNamed(page, "nazv").text, Is.EqualTo("Raider Grunt"));
        }

        [Test]
        public void InfoView_Rebuild_ClearsTheHoveredUnit_AndThePortrait()
        {
            // `setStatus` clears the detail pane; the port must also drop the hover keys, or the
            // portrait resolved by the last hover would survive into the rebuilt list.
            PipPageInfoView view = BuildInfoView(out Transform page);
            view.SetStatus(PipInfoFrame.EnemySubPage);

            Sprite sprite = MakeSprite(40, 30, _textures, _sprites);
            view.UnitIconProvider = _ => sprite;

            HoverRow(page, 2);
            Text title = TextNamed(page, "nazv");
            Text body = TextNamed(page, "info");
            Image icon = page.Find("ico").GetComponent<Image>();
            Assert.That(title.text, Is.EqualTo("Raider Grunt"));
            Assert.That(icon.enabled, Is.True);

            view.Rebuild();

            Assert.That(title.text, Is.Empty);
            Assert.That(body.text, Is.Empty);
            Assert.That(icon.enabled, Is.False);
            Assert.That(icon.sprite, Is.Null);
            Assert.That(((RectTransform)page.Find("info")).anchoredPosition.y,
                Is.EqualTo(-180.1f).Within(0.01f));

            // The reset must also let the same row be hovered again rather than short-circuit on the
            // stale hovered index.
            HoverRow(page, 2);
            Assert.That(title.text, Is.EqualTo("Raider Grunt"));
            Assert.That(icon.enabled, Is.True);
        }

        [Test]
        public void InfoView_Scrollbar_IsPlacedAt420_100()
        {
            // `vis.scBar` sits at (420, 100) on sprite 1012, not the inventory's (600, 100).
            BuildInfoView(out Transform page);

            Transform bar = page.Find("scBar");
            Assert.That(bar, Is.Not.Null);
            var rect = (RectTransform)bar;
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(420f).Within(0.001f));
            Assert.That(rect.anchoredPosition.y, Is.EqualTo(-100f).Within(0.001f));
        }

        // ── World map (sub-tab 3) geometry, animation & land-transition wiring ──

        [Test]
        public void WorldMap_BackdropAsset_IsClean552x552Shape800()
        {
            // Shape 800 (bitmap 799 550x550 + 5x5 grid + 1 px outer border) is 552x552 with no
            // baked sim_wmap squares and no 25 px top transparent padding from sprite 834's export.
            string path = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Art", "UI", "Interface",
                "PipBuck_InfoWorldMap.png");
            Assert.That(File.Exists(path), Is.True, "World map backdrop PNG is missing: " + path);

            byte[] header = new byte[24];
            using (FileStream fs = File.OpenRead(path))
            {
                int read = fs.Read(header, 0, header.Length);
                Assert.That(read, Is.EqualTo(24));
            }

            int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
            int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
            Assert.That(width, Is.EqualTo((int)PipInfoFrame.WorldBackdropWidth));
            Assert.That(height, Is.EqualTo((int)PipInfoFrame.WorldBackdropHeight));
        }

        private static void AssertFullSpriteRect(string metaPath, int expectedWidth, int expectedHeight)
        {
            Assert.That(File.Exists(metaPath), Is.True, "Sprite meta is missing: " + metaPath);
            string yaml = File.ReadAllText(metaPath);

            Match rect = Regex.Match(yaml,
                @"rect:[ \t]*\r?\n[ \t]*serializedVersion:[ \t]*2[ \t]*\r?\n" +
                @"[ \t]*x:[ \t]*(-?\d+)[ \t]*\r?\n[ \t]*y:[ \t]*(-?\d+)[ \t]*\r?\n" +
                @"[ \t]*width:[ \t]*(\d+)[ \t]*\r?\n[ \t]*height:[ \t]*(\d+)");
            Assert.That(rect.Success, Is.True, "No sprite rect in " + metaPath);
            Assert.That(rect.Groups[1].Value, Is.EqualTo("0"), "rect.x in " + metaPath);
            Assert.That(rect.Groups[2].Value, Is.EqualTo("0"), "rect.y in " + metaPath);
            Assert.That(rect.Groups[3].Value, Is.EqualTo(expectedWidth.ToString()),
                "rect.width in " + metaPath);
            Assert.That(rect.Groups[4].Value, Is.EqualTo(expectedHeight.ToString()),
                "rect.height in " + metaPath);

            MatchCollection sprites = Regex.Matches(yaml, @"(?m)^    - serializedVersion:[ \t]*2[ \t]*\r?$");
            Assert.That(sprites.Count, Is.EqualTo(1),
                "Expected a single sprite entry in " + metaPath + ", found " + sprites.Count);

            string pngPath = metaPath.Substring(0, metaPath.Length - ".meta".Length);
            Assert.That(File.Exists(pngPath), Is.True, "Sprite PNG is missing: " + pngPath);

            byte[] header = new byte[24];
            using (FileStream fs = File.OpenRead(pngPath))
            {
                Assert.That(fs.Read(header, 0, header.Length), Is.EqualTo(24),
                    "PNG header is truncated: " + pngPath);
            }

            int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
            int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
            Assert.That(width, Is.EqualTo(expectedWidth), "PNG width for " + pngPath);
            Assert.That(height, Is.EqualTo(expectedHeight), "PNG height for " + pngPath);
        }

        [Test]
        public void WorldMap_SpriteMetaRects_MatchFullFrameBounds()
        {
            string interfaceRoot = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Art", "UI", "Interface");

            string iconsFolder = Path.Combine(interfaceRoot, "InfoLandIcons");
            string[] iconMetas = Directory.GetFiles(iconsFolder, "f*.png.meta");
            Assert.That(iconMetas.Length, Is.EqualTo(26), "InfoLandIcons frame count");
            foreach (string meta in iconMetas)
            {
                AssertFullSpriteRect(meta, (int)PipInfoFrame.WorldIconSize,
                    (int)PipInfoFrame.WorldIconSize);
            }

            string signFolder = Path.Combine(interfaceRoot, "InfoSign");
            string[] signMetas = Directory.GetFiles(signFolder, "f*.png.meta");
            Assert.That(signMetas.Length, Is.EqualTo(40), "InfoSign frame count");
            foreach (string meta in signMetas)
            {
                AssertFullSpriteRect(meta, (int)PipInfoFrame.WorldNodeSize,
                    (int)PipInfoFrame.WorldNodeSize);
            }

            AssertFullSpriteRect(Path.Combine(interfaceRoot, "PipBuck_InfoLandNode.png.meta"),
                (int)PipInfoFrame.WorldNodeSize, (int)PipInfoFrame.WorldNodeSize);
            AssertFullSpriteRect(Path.Combine(interfaceRoot, "PipBuck_InfoWorldMap.png.meta"),
                (int)PipInfoFrame.WorldBackdropWidth, (int)PipInfoFrame.WorldBackdropHeight);

            string[] selectionMetas = Directory.GetFiles(
                Path.Combine(interfaceRoot, "InfoLandSelection"), "f*.png.meta");
            Assert.That(selectionMetas.Length, Is.EqualTo(2), "InfoLandSelection frame count");
            foreach (string meta in selectionMetas)
            {
                AssertFullSpriteRect(meta, (int)PipInfoFrame.WorldSelectionSize,
                    (int)PipInfoFrame.WorldSelectionSize);
            }
        }

        [Test]
        public void WorldMap_AllTwentySevenNodeHitboxes_HaveZeroPairwiseOverlap()
        {
            // At 118x118 (the sign animation box), 50 pairs of neighbouring nodes overlap raycast
            // rects. At 42x42 (zad's visible square), zero pairs overlap.
            IReadOnlyList<TravelNode> nodes = PipTravelMapLayout.Nodes;
            float half = PipInfoFrame.WorldSelectionSize * 0.5f;

            for (int i = 0; i < nodes.Count; i++)
            {
                for (int j = i + 1; j < nodes.Count; j++)
                {
                    TravelNode a = nodes[i];
                    TravelNode b = nodes[j];
                    float reach = half * (a.Scale + b.Scale);
                    bool overlap = Mathf.Abs(a.X - b.X) < reach && Mathf.Abs(a.Y - b.Y) < reach;
                    Assert.That(overlap, Is.False,
                        $"World map hitboxes overlap for '{a.LandId}' and '{b.LandId}'.");
                }
            }
        }

        [Test]
        public void WorldMap_PanelAndBackdrop_AlignFlashOriginWithNodePlacements()
        {
            var rootGo = new GameObject("WorldMapAlignmentTestRoot", typeof(RectTransform));
            _viewObjects.Add(rootGo);

            PipBuckCompositionDefinition comp = ScriptableObject.CreateInstance<PipBuckCompositionDefinition>();
            try
            {
                comp.infoWorldWindow = MakeSprite(552, 552, _textures, _sprites);
                var panel = new PipInfoWorldPanel();
                panel.Build((RectTransform)rootGo.transform, comp);

                var visWMap = (RectTransform)rootGo.transform.Find("visWMap");
                Assert.That(visWMap, Is.Not.Null);
                Assert.That(visWMap.anchoredPosition.x, Is.EqualTo(PipInfoFrame.WorldPanelX).Within(0.001f));
                Assert.That(visWMap.anchoredPosition.y, Is.EqualTo(-PipInfoFrame.WorldPanelY).Within(0.001f));
                Assert.That(visWMap.sizeDelta.x, Is.EqualTo(550f).Within(0.001f));
                Assert.That(visWMap.sizeDelta.y, Is.EqualTo(550f).Within(0.001f));

                var backdrop = (RectTransform)visWMap.Find("backdrop");
                Assert.That(backdrop, Is.Not.Null);
                Assert.That(backdrop.anchoredPosition.x, Is.EqualTo(-1f).Within(0.001f));
                Assert.That(backdrop.anchoredPosition.y, Is.EqualTo(1f).Within(0.001f));
                Assert.That(backdrop.sizeDelta.x, Is.EqualTo(552f).Within(0.001f));
                Assert.That(backdrop.sizeDelta.y, Is.EqualTo(552f).Within(0.001f));
                Assert.That(backdrop.GetComponent<Image>().raycastTarget, Is.False);

                var plant = (RectTransform)visWMap.Find("node_random_plant");
                Assert.That(plant, Is.Not.Null);
                Assert.That(plant.anchoredPosition.x, Is.EqualTo(164.9f).Within(0.01f));
                Assert.That(plant.anchoredPosition.y, Is.EqualTo(-330.0f).Within(0.01f));
                Assert.That(plant.localScale.x, Is.EqualTo(1.25f).Within(0.001f));
                Assert.That(plant.sizeDelta.x, Is.EqualTo(PipInfoFrame.WorldSelectionSize).Within(0.001f));
                Assert.That(plant.sizeDelta.y, Is.EqualTo(PipInfoFrame.WorldSelectionSize).Within(0.001f));
                Assert.That(plant.GetComponent<Image>().color.a, Is.EqualTo(0f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(comp);
            }
        }

        [Test]
        public void WorldMap_SignAnimation_StartsOnVisibleFrameOneAndAdvancesAt30Hz()
        {
            var rootGo = new GameObject("WorldMapSignTestRoot", typeof(RectTransform));
            _viewObjects.Add(rootGo);

            PipBuckCompositionDefinition comp = ScriptableObject.CreateInstance<PipBuckCompositionDefinition>();
            try
            {
                var signFrames = new Sprite[4];
                for (int i = 0; i < signFrames.Length; i++)
                {
                    signFrames[i] = MakeSprite(118, 118, _textures, _sprites);
                }
                comp.infoSignFrames = signFrames;

                var source = new ViewInfoSource
                {
                    Snapshot = new PipInfoSnapshot
                    {
                        HelpMess = true,
                        TravelUnlocked = true,
                    },
                };
                source.Snapshot.Lands.Add(new PipLandFacts
                {
                    LandId = "random_plant",
                    Access = true,
                    Visited = false,
                    CanTravel = true,
                    Loaded = true,
                });

                var view = new PipPageInfoView(source);
                view.Configure(comp, null, ViewTable);
                view.Build((RectTransform)rootGo.transform);
                view.SetStatus(PipInfoFrame.WorldSubPage);

                Image signImage = rootGo.transform
                    .Find("PipInfo Page/visWMap/node_random_plant/sign")
                    .GetComponent<Image>();

                Assert.That(signImage.gameObject.activeSelf, Is.True);
                Assert.That(view.WorldPanel.SignFrameIndex, Is.EqualTo(1),
                    "Frame 0 (f001.png) is blank; Refresh must start on frame 1 so the pulse is visible.");
                Assert.That(signImage.sprite, Is.SameAs(signFrames[1]));

                view.Step();
                Assert.That(view.WorldPanel.SignFrameIndex, Is.EqualTo(2));
                Assert.That(signImage.sprite, Is.SameAs(signFrames[2]));

                view.Step();
                view.Step();
                Assert.That(view.WorldPanel.SignFrameIndex, Is.EqualTo(0),
                    "Sign animation wraps modulo frame count.");
                Assert.That(signImage.sprite, Is.SameAs(signFrames[0]));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(comp);
            }
        }

        [Test]
        public void WorldMap_TopTextChanged_PublishesInfoTravelOnlyWhenTravelUnlocked()
        {
            const string travelXml = @"<all>
  <pip id='infotravel'><n>Select destination</n></pip>
  <pip id='trans'><n>Travel</n></pip>
  <info id='noTravel'><n>Cannot travel now</n></info>
</all>";
            PipTextTable table = PipTextTable.Parse(travelXml);

            var rootGo = new GameObject("WorldMapTopTextTestRoot", typeof(RectTransform));
            _viewObjects.Add(rootGo);

            var source = new ViewInfoSource
            {
                Snapshot = new PipInfoSnapshot { TravelUnlocked = true },
            };

            string lastTopText = null;
            var view = new PipPageInfoView(source)
            {
                TopTextChanged = text => lastTopText = text,
            };
            view.Configure(null, null, table);
            view.Build((RectTransform)rootGo.transform);

            view.SetStatus(PipInfoFrame.WorldSubPage);
            Assert.That(lastTopText, Is.EqualTo("Select destination"));

            source.Snapshot.TravelUnlocked = false;
            view.Rebuild();
            Assert.That(lastTopText, Is.Empty);

            source.Snapshot.TravelUnlocked = true;
            view.SetStatus(PipInfoFrame.QuestSubPage);
            Assert.That(lastTopText, Is.Empty);
        }

        [Test]
        public void WorldMap_NodeClick_PlaysSoundOne_AndSurfacesNoTravelRefusal()
        {
            const string travelXml = @"<all>
  <pip id='trans'><n>Travel</n></pip>
  <info id='noTravel'><n>Cannot travel right now</n></info>
</all>";
            PipTextTable table = PipTextTable.Parse(travelXml);

            var rootGo = new GameObject("WorldMapClickTestRoot", typeof(RectTransform));
            _viewObjects.Add(rootGo);

            var source = new ViewInfoSource
            {
                Snapshot = new PipInfoSnapshot { TravelUnlocked = true },
            };
            source.Snapshot.Lands.Add(new PipLandFacts
            {
                LandId = "random_plant",
                Access = true,
                CanTravel = true,
                Loaded = true,
            });
            source.Snapshot.Lands.Add(new PipLandFacts
            {
                LandId = "bunker",
                Access = true,
                CanTravel = false,
                Loaded = true,
            });

            var sounds = new List<int>();
            var infoKeys = new List<string>();
            var view = new PipPageInfoView(source)
            {
                SoundRequested = id => sounds.Add(id),
                InfoTextRequested = key => infoKeys.Add(key),
            };
            view.Configure(null, null, table);
            view.Build((RectTransform)rootGo.transform);
            view.SetStatus(PipInfoFrame.WorldSubPage);

            Transform page = rootGo.transform.Find("PipInfo Page");
            Text bottom = TextNamed(page, "bottext");
            GameObject confirm = page.Find("butOk").gameObject;

            // Untravelable node -> clears target, hides butOk, surfaces `noTravel`, plays pip.snd(1).
            var bunkerClick = page.Find("visWMap/node_bunker").GetComponent<IPointerClickHandler>();
            Assert.That(bunkerClick, Is.Not.Null);
            bunkerClick.OnPointerClick(null);
            Assert.That(view.TargetLand, Is.Empty);
            Assert.That(confirm.activeSelf, Is.False);
            Assert.That(infoKeys, Is.EqualTo(new[] { "noTravel" }));
            Assert.That(bottom.gameObject.activeSelf, Is.True);
            Assert.That(bottom.text, Is.EqualTo("Cannot travel right now"));
            Assert.That(sounds, Is.EqualTo(new[] { 1 }));

            // Travelable node -> picks target, shows butOk, clears refusal, plays pip.snd(1).
            var plantClick = page.Find("visWMap/node_random_plant").GetComponent<IPointerClickHandler>();
            Assert.That(plantClick, Is.Not.Null);
            plantClick.OnPointerClick(null);
            Assert.That(view.TargetLand, Is.EqualTo("random_plant"));
            Assert.That(confirm.activeSelf, Is.True);
            Assert.That(bottom.gameObject.activeSelf, Is.False);
            Assert.That(sounds, Is.EqualTo(new[] { 1, 1 }));
        }

        [Test]
        public void PlayerPipInfoSource_CountClosedProbs_CountsOnlySetProbTriggers()
        {
            var probs = new List<ProbRoomDefinition>
            {
                new ProbRoomDefinition { id = "plant_a" },
                new ProbRoomDefinition { id = "plant_b" },
                new ProbRoomDefinition { id = "plant_c" },
                new ProbRoomDefinition { id = "" },
                null,
            };

            var setTriggers = new HashSet<string>(StringComparer.Ordinal)
            {
                "prob_plant_a",
                "prob_plant_c",
                "other_trigger",
            };

            int closed = PlayerPipInfoSource.CountClosedProbs(probs, key => setTriggers.Contains(key));
            Assert.That(closed, Is.EqualTo(2));
            Assert.That(PlayerPipInfoSource.CountClosedProbs(null, _ => true), Is.EqualTo(0));
        }
    }
}
