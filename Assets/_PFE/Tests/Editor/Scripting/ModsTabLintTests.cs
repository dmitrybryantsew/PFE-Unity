using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Scripting
{
    /// <summary>
    /// Pins the F2 <b>Mods</b> tab: that it is reachable, that it is generic over mods, and that its
    /// editable fields do not write on every keystroke.
    ///
    /// <para><b>Why the tab exists at all.</b> A mod's settings were editable only from the main menu,
    /// which means quitting to the menu to change a land-size value, then reloading the land — the
    /// exact loop the debug overlay exists to remove. The same <c>ModLoader</c> API is now reached from
    /// inside the game.</para>
    ///
    /// <para><b>The one defect this tab can have that nothing else would catch.</b>
    /// <see cref="ModLoader.SetModSetting"/> persists the config on every call, and IMGUI hands back the
    /// whole string on every keystroke. Committing straight from the field is therefore one disk write
    /// per character, and worse, it <i>clamps a half-typed number</i>: an Int with
    /// <c>MinValue = 8</c> turns a first keystroke of "1" into "8", and "12" then becomes impossible to
    /// type. Nothing throws, nothing logs, the field simply refuses certain values — so this is a lint,
    /// because the invariant is "where the write sits", and that is readable.</para>
    ///
    /// <para><b>Why the reachability cases are here too.</b> A tab that exists in <c>TabNames</c> but
    /// is exempted nowhere in the no-player guard is a tab that shows "PlayerController not found"
    /// forever — and the Mods tab is <i>most</i> useful with no player, since it configures what the
    /// next land will be built from. Those two lists are hand-maintained and sit 800 lines apart, which
    /// is precisely how a tab gets added and forgotten.</para>
    /// </summary>
    [TestFixture]
    public sealed class ModsTabLintTests
    {
        private const string OverlayPath = "Core/Scripting/PlayerDebugEditorOverlay.cs";

        // ── Reachability: the three hand-maintained links ──────────────────────

        /// <summary>
        /// The tab's caption must sit at the index its own constant names.
        ///
        /// <para><b>Why this is not the trivial "the name is in the array" test.</b> The dispatch is a
        /// <c>switch</c> on an <c>int</c>; the strip is a <c>string[]</c>. Nothing in the language ties
        /// them together, so inserting a tab in the middle of <c>TabNames</c> silently re-points every
        /// constant after it. That is how the Land Map tab once landed past the right edge, and it is
        /// how a tab ends up labelled one thing and drawing another. Comparing the constant against the
        /// caption's <i>actual position</i> is the only check that fails for that edit.</para>
        /// </summary>
        [Test]
        public void TheCaption_SitsAtTheIndexItsConstantNames()
        {
            // Two readers, deliberately: the captions ARE literals, so they need the keep-strings
            // reader; the constant is code, so either works and the stripped one is used for its
            // own positive control (the `///` assertion inside ReadStripped).
            string overlay = SourceLint.ReadStripped(OverlayPath);

            string captions = Captions(OverlayKeepingStrings());
            int captionIndex = IndexOfCaption(captions, "Mods");
            int constant = ModsTabIndex(overlay);

            Assert.That(captionIndex, Is.GreaterThanOrEqualTo(0),
                "No tab caption mentions Mods. The tab was renamed or removed; this fixture and the " +
                "dispatch must follow it rather than quietly lose coverage.");

            Assert.That(captionIndex, Is.EqualTo(constant),
                "The Mods caption sits at index " + captionIndex + " but ModsTab is " + constant + ". " +
                "A tab was inserted or moved in TabNames without updating the constant, so clicking " +
                "that caption draws a different tab's body — and the tab that was displaced loses its " +
                "only way in.");

            // In range, so the constant names a tab that exists. A constant past the end of the strip
            // selects a case nothing can ever activate.
            Assert.That(constant, Is.LessThan(CountOfCaptions(captions)),
                "ModsTab is " + constant + " but TabNames holds " + CountOfCaptions(captions) +
                " caption(s), i.e. valid indices stop at " + (CountOfCaptions(captions) - 1) + ".");
        }

        [Test]
        public void TheDispatch_DrawsThisTabForThatConstant()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);

            int at = overlay.IndexOf("case ModsTab:", System.StringComparison.Ordinal);
            Assert.That(at, Is.GreaterThanOrEqualTo(0),
                "The switch has no `case ModsTab:`. The tab is in the strip and the guard but its " +
                "body is never drawn, so the panel is blank.");

            // The case's own body, bounded by its `break;`. Not "up to the next case label": ModsTab is
            // the last case in the switch, so that bound would run to the end of the file and pick up
            // the *declaration* of DrawModsTab — making the assertion below pass for a case that calls
            // nothing at all. Not "the file contains DrawModsTab()" either, which passes for a call in
            // any other method.
            int stop = overlay.IndexOf("break;", at, System.StringComparison.Ordinal);
            Assert.That(stop, Is.GreaterThan(at),
                "`case ModsTab:` has no `break;` after it, so its body cannot be delimited — either the " +
                "case fell through into a neighbour or the switch was restructured. Update this fixture " +
                "to the new shape rather than loosening the bound.");
            string body = overlay.Substring(at, stop - at);

            Assert.That(body, Does.Contain("DrawModsTab()"),
                "`case ModsTab:` does not call DrawModsTab(). The caption selects this case and gets " +
                "whatever the neighbouring case draws.");
        }

        /// <summary>
        /// The tab must be exempted from the no-player guard, and that exemption must be in the guard.
        /// </summary>
        /// <remarks>
        /// The exemption is the whole point: the guard exists because most tabs dereference a
        /// <c>PlayerController</c>, and this one does not — it reads a build-time configuration. Paired
        /// with a neighbour from the same list (<c>NetTab</c>), so the fixture is provably looking at
        /// the guard list rather than at some other comparison that happens to mention the constant.
        /// </remarks>
        [Test]
        public void TheGuard_ExemptsThisTab()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);

            Assert.That(overlay, Does.Contain("_activeTab != NetTab"),
                "The no-player guard no longer mentions NetTab, so this fixture is not looking at the " +
                "guard list and the assertion below would prove nothing.");

            Assert.That(overlay, Does.Contain("_activeTab != ModsTab"),
                "The no-player guard does not exempt ModsTab, so the tab shows \"PlayerController not " +
                "found\" in any scene without a player — which is the scene where configuring a mod's " +
                "land generation is most useful.");
        }

        [Test]
        public void TheTab_ResolvesTheLoaderItself()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string draw = SourceLint.MethodBody(overlay, "private void DrawModsTab()");

            Assert.That(draw, Does.Contain("EnsureModServices()"),
                "DrawModsTab no longer pulls the ModLoader from the lifetime scope. The container " +
                "finishes building after this overlay's AfterSceneLoad bootstrap creates it when a " +
                "gameplay scene is played directly, so the push in SetModServices is missed entirely " +
                "and the tab renders its \"No ModLoader\" card with mods loaded and configured.");
        }

        // ── No coupling: the tab must not know about any particular mod ────────

        /// <summary>
        /// The tab derives its list from the <c>ModLoader</c> seam and names no mod.
        /// </summary>
        /// <remarks>
        /// <para>The user's constraint when this was built: <i>"game should not depend on mod anyhow
        /// though so no heavy coupling."</i> The overlay is shipped code; RandomRooms is one plugin
        /// among several, and can be disabled. A hardcoded id here would draw an empty panel for every
        /// user who turned that mod off, and would make the second mod with settings a code change.</para>
        ///
        /// <para><b>This is the one test that reads with string literals intact.</b> Everything else
        /// here uses <see cref="SourceLint.ReadStripped"/>, which blanks literals so that a comment
        /// naming a call cannot satisfy a check for that call. That is exactly wrong for this check:
        /// the coupling it forbids would most likely arrive <i>as a literal</i> — <c>"randomrooms"</c>
        /// compared against a manifest id, or used as a default selection — and a stripped reader makes
        /// that edit invisible. Proven by mutation: inserting <c>string coupled = "RandomRooms";</c>
        /// into the tab left the whole fixture green. <see
        /// cref="SourceLint.StripCommentsKeepStrings"/> keeps the literals and still drops the
        /// comments, which is what this needs — the overlay's own remarks discuss RandomRooms by name
        /// and those must not count as coupling.</para>
        /// </remarks>
        [Test]
        public void TheTab_IsGenericOverMods_AndNamesNone()
        {
            string overlay = OverlayKeepingStrings();
            string draw = SourceLint.MethodBody(overlay, "private void DrawModsTab()");

            Assert.That(draw, Does.Contain("AllDiscoveredMods"),
                "The tab no longer enumerates the discovered mods, so its list is not derived from " +
                "what is installed.");
            Assert.That(draw, Does.Contain("HasModSettings"),
                "The tab no longer filters by HasModSettings. Mods without a schema would appear as " +
                "empty pages rather than being absent.");
            Assert.That(draw, Does.Contain("GetSettingsSchema"),
                "The tab no longer asks the loader for a schema, so the controls cannot be typed from " +
                "the descriptors.");

            string[] section =
            {
                draw,
                SourceLint.MethodBody(overlay, "private void DrawModSettingCard(string modId, ModSettingDescriptor descriptor)"),
                SourceLint.MethodBody(overlay, "private void DrawModSettingChoice(string modId, ModSettingDescriptor descriptor, string stored)"),
                SourceLint.MethodBody(overlay, "private void CommitModSettingDraft(string modId, ModSettingDescriptor descriptor, string draftKey, bool numeric)")
            };

            for (int i = 0; i < section.Length; i++)
            {
                Assert.That(section[i], Does.Not.Contain("RandomRooms").IgnoreCase,
                    "The Mods tab names RandomRooms. That is the coupling the seam exists to prevent: " +
                    "the overlay must render whatever schemas are installed, not one mod's settings " +
                    "screen. Keep the mod id out of shipped code.");
            }
        }

        // ── The draft mechanism: no write per keystroke ────────────────────────

        /// <summary>
        /// The text field must not write, and must still reach the commit — the absent control paired
        /// with a positive one.
        /// </summary>
        /// <remarks>
        /// "No <c>SetModSetting</c> in the field" alone is satisfiable by a field that never saves
        /// anything at all, which is a worse bug than the one being prevented and equally silent. So the
        /// second assertion requires the commit path to still be reachable from here, and the third
        /// confirms this really is the field method (a rename that leaves the body empty would otherwise
        /// pass both).
        /// </remarks>
        [Test]
        public void TheTextField_DoesNotWritePerKeystroke_ButStillCommits()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string field = SourceLint.MethodBody(overlay, "private void DrawModSettingTextField(");

            Assert.That(field, Does.Contain("GUILayout.TextField"),
                "This is not the text-field method any more, so the assertions below prove nothing.");

            Assert.That(field, Does.Not.Contain("SetModSetting"),
                "DrawModSettingTextField writes the setting directly. That is a disk write per " +
                "keystroke, and it clamps a half-typed number: an Int with MinValue = 8 turns a first " +
                "keystroke of \"1\" into \"8\", after which \"12\" cannot be typed. Commit through " +
                "CommitModSettingDraft, on Enter or on focus loss.");

            Assert.That(field, Does.Contain("CommitModSettingDraft"),
                "The field no longer reaches the commit, so nothing typed into it is ever saved. The " +
                "assertion above would then be green on a field that cannot be edited at all.");

            Assert.That(field, Does.Contain("_modSettingDrafts"),
                "The field no longer holds a draft. The on-screen text and the stored value are then " +
                "the same variable, which is the per-keystroke commit by another name.");
        }

        [Test]
        public void TheCommit_ParsesAndClampsBeforeWriting()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string commit = SourceLint.MethodBody(
                overlay, "private void CommitModSettingDraft(string modId, ModSettingDescriptor descriptor, string draftKey, bool numeric)");

            Assert.That(commit, Does.Contain("TryParse"),
                "The commit writes the raw text without parsing it. A typo then reaches the config " +
                "file and the mod's own reader sees an unparsable value.");
            Assert.That(commit, Does.Contain("SetModSetting"),
                "The commit is the one place that must write. If the write moved out of it, the " +
                "per-keystroke guard above is guarding a method that does nothing.");

            // Both branches clamp, checked separately. Asserting only that "Clamp" appears somewhere
            // in the method is satisfied by whichever branch still has one — so deleting the Int
            // clamp or the Float clamp alone would leave this green, and one of the two setting types
            // would silently accept out-of-range values. The split is the Float parse, which is the
            // first statement after the Int branch.
            int split = commit.IndexOf("if (!float.TryParse", System.StringComparison.Ordinal);
            Assert.That(split, Is.GreaterThan(0),
                "The commit no longer has an Int branch followed by a Float branch, so this fixture " +
                "cannot tell which half is which. Update it to the new structure rather than dropping " +
                "the per-branch clamp check.");

            Assert.That(commit.Substring(0, split), Does.Contain("Clamp"),
                "The Int branch no longer clamps to the descriptor's Min/Max, so an Int setting can " +
                "be written outside the range the mod declared.");
            Assert.That(commit.Substring(split), Does.Contain("Clamp"),
                "The Float branch no longer clamps to the descriptor's Min/Max, so a Float setting " +
                "can be written outside the range the mod declared.");
        }

        [Test]
        public void ARevert_DoesNotWrite()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string revert = SourceLint.MethodBody(
                overlay, "private void RevertModSettingDraft(string modId, ModSettingDescriptor descriptor, string draftKey)");

            Assert.That(revert, Does.Contain("GetModSetting"),
                "The revert no longer reads the stored value, so it puts back something other than " +
                "what is saved.");

            Assert.That(revert, Does.Not.Contain("SetModSetting"),
                "The revert writes. It exists for the case where the typed text could not be parsed; " +
                "writing from there either saves a garbage value or saves a value the user did not " +
                "type. Reverting must only put the stored value back on screen.");
        }

        /// <summary>
        /// A Choice commits on click — and must still commit, since there is no draft to fall back on.
        /// </summary>
        [Test]
        public void TheChoice_CommitsOnClick()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string choice = SourceLint.MethodBody(
                overlay, "private void DrawModSettingChoice(string modId, ModSettingDescriptor descriptor, string stored)");

            Assert.That(choice, Does.Contain("Button"),
                "This is not the Choice control any more, so the assertion below proves nothing.");
            Assert.That(choice, Does.Contain("SetModSetting"),
                "The Choice control does not write on click. Unlike a text field there is no partially " +
                "typed state to protect — the button is the whole value — so removing this write " +
                "leaves a control that cycles on screen and saves nothing.");
        }

        /// <summary>
        /// Descriptions must go through the wrapping style.
        /// </summary>
        /// <remarks>
        /// A mod's description is a sentence or three, and every other label in this overlay is
        /// single-line. Without <c>wordWrap</c> each description is clipped at the card's right edge
        /// with nothing on screen to indicate there was more — which is why the style exists.
        /// </remarks>
        [Test]
        public void TheDescriptions_Wrap()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);

            string card = SourceLint.MethodBody(
                overlay, "private void DrawModSettingCard(string modId, ModSettingDescriptor descriptor)");

            Assert.That(card, Does.Contain("_wrappedStyle"),
                "The setting card no longer draws its description with the wrapping style, so a " +
                "description longer than the card is clipped silently.");
            Assert.That(overlay, Does.Contain("wordWrap = true"),
                "The wrapped style is no longer constructed with wordWrap, so _wrappedStyle is a " +
                "plain label and the assertion above is satisfied by a style that wraps nothing.");
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        /// <summary>
        /// The overlay with comments blanked but <b>string literals intact</b> — for the checks whose
        /// data <i>is</i> the literals (a caption, a hardcoded mod id).
        /// </summary>
        /// <remarks>
        /// Read through <see cref="SourceLint.StripCommentsKeepStrings"/> rather than
        /// <see cref="SourceLint.ReadStripped"/>. The two differ only in what they do with literals, and
        /// using the wrong one is a silent nothing in both directions — see the note on
        /// <see cref="TheTab_IsGenericOverMods_AndNamesNone"/>, where the stripped reader let a
        /// hardcoded mod id through.
        /// </remarks>
        private static string OverlayKeepingStrings()
            => SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(OverlayFullPath()));

        private static string OverlayFullPath()
            => System.IO.Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                "_PFE",
                OverlayPath.Replace('/', System.IO.Path.DirectorySeparatorChar));

        /// <summary>
        /// The <c>TabNames</c> initialiser, with its string literals intact — the captions are the data
        /// this fixture reads, so they must survive the strip.
        /// </summary>
        private static string Captions(string overlayKeepingStrings)
            => SourceLint.MethodBody(
                overlayKeepingStrings, "private static readonly string[] TabNames = new string[]");

        private static MatchCollection CaptionLiterals(string initialiser)
            => Regex.Matches(initialiser, "\"([^\"]*)\"");

        private static int CountOfCaptions(string initialiser) => CaptionLiterals(initialiser).Count;

        private static int IndexOfCaption(string initialiser, string fragment)
        {
            MatchCollection matches = CaptionLiterals(initialiser);
            for (int i = 0; i < matches.Count; i++)
            {
                if (matches[i].Groups[1].Value.IndexOf(fragment, System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>The integer the <c>ModsTab</c> constant is declared with.</summary>
        private static int ModsTabIndex(string overlay)
        {
            Match match = Regex.Match(overlay, @"private\s+const\s+int\s+ModsTab\s*=\s*(\d+)\s*;");
            Assert.IsTrue(match.Success,
                "No `private const int ModsTab = <n>;` in the overlay. A tab constant that is not a " +
                "compile-time literal cannot be compared against the strip, so this fixture must be " +
                "updated rather than left to fail as a missing-pattern error.");
            return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
