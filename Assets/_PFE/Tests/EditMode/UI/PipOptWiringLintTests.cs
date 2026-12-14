using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the <b>wiring</b> of page 5 (PipPageOpt), of the persistent settings, and of the cross-land
    /// boot build: which call is made, from which method, and in which order.
    ///
    /// <para><b>Why lints rather than behaviour.</b> Everything on this path is a
    /// <c>MonoBehaviour</c> reached through a live scene — <c>PipPageMainMenuView</c> needs a
    /// <c>RectTransform</c>, <c>SaveManager</c> needs a built <c>LandMap</c>, and <c>GameManager.Start</c>
    /// needs a full VContainer graph — and <c>JsonUtility</c>, <c>Debug.Log</c> and
    /// <c>Application.persistentDataPath</c> are ECalls that throw outside the editor. None of that can
    /// run headlessly. What <i>can</i> be executed offline is split out and covered elsewhere:
    /// <c>GameSettingsCodecTests</c> owns the file format and its clamping, <c>PipOptPageLogicTests</c>
    /// owns the slot/confirm rules, <c>BootLoadLandRulesTests</c> owns the two land decisions. What is
    /// left — and what these lints exist for — is the seam: a call that was never made, made from the
    /// wrong method, or made in the wrong order.</para>
    ///
    /// <para><b>Order is the contract, not presence.</b> Every defect this area actually had was an
    /// ordering one. A settings load after <c>SimClock</c> is constructed leaves the clock on the
    /// asset's default for the whole session. A <c>ConsumePendingLoad</c> inside the boot build leaves
    /// the later restore with nothing to read. A cross-land request written after the scene load has no
    /// reader. A presence assertion passes in all four cases, so the assertions below compare
    /// offsets.</para>
    /// </summary>
    [TestFixture]
    public sealed class PipOptWiringLintTests
    {
        private const string GameManagerPath = "Core/GameManager.cs";
        private const string BootDataPath = "Core/GameBootData.cs";
        private const string InstallerPath = "Core/Installers/EngineWiringInstaller.cs";
        private const string SettingsRuntimePath = "UI/Common/SettingsRuntime.cs";
        private const string GameSettingsPath = "Core/GameSettings.cs";
        private const string MenuPath = "UI/MainMenu/MainMenuSceneBootstrapper.cs";
        private const string OptPagePath = "UI/PipBuck/Pages/PipPageMainMenuView.cs";
        private const string PipBootstrapperPath = "UI/PipBuck/PipBuckBootstrapper.cs";
        private const string PipManagerPath = "UI/PipBuck/PipBuckManager.cs";
        private const string DeserializerPath = "Systems/Map/Serialization/WorldDeserializer.cs";
        private const string SceneTransitionPath = "Core/SceneTransition.cs";
        private const string MapBridgePath = "Systems/Map/MapBridge.cs";

        private static int IndexOf(string source, string needle)
        {
            int at = source.IndexOf(needle, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, $"expected to find `{needle}`, and did not");
            return at;
        }

        private static string StartBody()
        {
            return SourceLint.MethodBody(SourceLint.ReadStripped(GameManagerPath), "public async void Start()");
        }

        private static string BuildSavedLandBody()
        {
            return SourceLint.MethodBody(
                SourceLint.ReadStripped(GameManagerPath),
                "private async UniTask<bool> TryBuildPendingSaveLandAsync()");
        }

        // ── Cross-land boot: which land is built ──────────────────────────────

        /// <summary>
        /// The saved land must be built <b>instead of</b> the default world, not alongside it. Before
        /// this, every boot built the same default world and the load restored another land's room
        /// coordinates into it — a land whose grid bounds came from the save and whose id, backdrop and
        /// difficulty came from the default. <c>SaveManager.WarnOnCrossLandLoad</c> named the mismatch
        /// and nothing acted on it.
        /// </summary>
        [Test]
        public void GameManager_TriesTheSavedLandBeforeFallingBackToTheDefaultWorld()
        {
            string body = StartBody();

            Assert.Less(
                IndexOf(body, "TryBuildPendingSaveLandAsync("),
                IndexOf(body, "BuildWorldAsync()"),
                "the default world was built before the save's land was considered, so a cross-land " +
                "load restores into a land that is not the one it was saved in");
        }

        /// <summary>
        /// The fallback must be conditional on the saved-land build having <i>failed</i>. An
        /// unconditional <c>BuildWorldAsync()</c> after a successful saved-land build overwrites the
        /// land the save belongs to, which is the same defect wearing a different shape.
        /// </summary>
        [Test]
        public void GameManager_BuildsTheDefaultWorldOnlyWhenTheSavedLandBuildFailed()
        {
            string body = StartBody();

            int attempt = IndexOf(body, "TryBuildPendingSaveLandAsync(");
            int guard = body.IndexOf("if (!builtSavedLand)", attempt, StringComparison.Ordinal);

            Assert.IsTrue(guard > attempt,
                "BuildWorldAsync is not guarded on the saved-land build failing, so the default world " +
                "replaces the land the save was made in");
        }

        /// <summary>
        /// Boot reads the save's <b>header</b> and asks the pure rule what to build. Reading the full
        /// save here would run the migration chain twice and touch <c>JsonUtility</c> before the world
        /// exists; deciding inline (rather than through <see cref="PFE.Systems.Map.Serialization.BootLoadLandRules"/>)
        /// is what made the rule untestable in the first place.
        /// </summary>
        [Test]
        public void BuildSavedLand_ResolvesThePlanThroughThePureRule()
        {
            string body = BuildSavedLandBody();

            Assert.Less(
                IndexOf(body, "WorldDeserializer.GetSaveMetadata("),
                IndexOf(body, "BootLoadLandRules.Resolve("),
                "the plan was resolved before the header was read, so it cannot have come from the save");
            Assert.That(body, Does.Contain("BootLandPlan"),
                "the boot build does not use BootLandPlan, so its four facts travel as loose arguments " +
                "and a land gets rebuilt at stage 0");
        }

        /// <summary>
        /// Boot must <b>peek</b>, not consume: <c>GameManager.Start</c> consumes the pending load
        /// further down, after <c>SetLandMap</c>, and a consume here would leave that restore with an
        /// empty hand — the world would be built for the save and then never restored.
        /// </summary>
        [Test]
        public void BuildSavedLand_PeeksAtThePendingLoadInsteadOfConsumingIt()
        {
            string body = BuildSavedLandBody();

            Assert.That(body, Does.Contain("PeekPendingLoadSaveId("),
                "the boot build does not read the pending save id at all");
            Assert.That(body, Does.Not.Contain("ConsumePendingLoad("),
                "the boot build consumed the pending load, so the restore after SetLandMap has nothing " +
                "to read and the save is never applied");
        }

        /// <summary>
        /// The three inputs that decide a procedural land's map must all come from the save.
        /// <c>WorldBuilder.BuildLand</c>'s layout stream is <c>WorldRng.ForLand(seed, landId, stage)</c>,
        /// so a rebuild at the wrong stage produces a <i>different map</i>, not the same one — and the
        /// save's room coordinates then name cells that no longer hold the rooms they name. The level
        /// drives run difficulty through <c>BuildEntryPlan</c>.
        /// </summary>
        [Test]
        public void BuildSavedLand_UsesTheSavedStageVisitFlagAndLevel()
        {
            string body = BuildSavedLandBody();

            Assert.That(body, Does.Contain("plan.LandStage"),
                "the land was rebuilt at a stage of its own choosing, which is a different map");
            Assert.That(body, Does.Contain("plan.Visited"),
                "the land was rebuilt as a first visit, which takes the first-visit layout branch and " +
                "regenerates the map under the save's rooms");
            Assert.That(body, Does.Contain("plan.PlayerLevel"),
                "the run difficulty came from somewhere other than the saved level");
            Assert.That(body, Does.Contain("forceRegenerate: false"),
                "a forced regeneration discards the layout the save's room coordinates refer to");
        }

        /// <summary>
        /// <c>SetWorldContext(seed, worldBuiltAtRandom)</c> records whether anything but the seed can
        /// rebuild this map. A land built from <c>WorldRng.ForLand(seed, landId, stage)</c> is
        /// deterministic, so recording it as random would make every later save claim its map needs the
        /// template draw — and the flag is written to disk.
        ///
        /// <para>Pinned as a <b>standalone statement</b>, not as a substring: <c>Does.Contain("x = false;")</c>
        /// also matches <c>if (c) x = false;</c>, i.e. it cannot distinguish "always" from "only when".</para>
        /// </summary>
        [Test]
        public void BuildSavedLand_RecordsTheMapAsDeterministic()
        {
            string body = BuildSavedLandBody();

            Assert.IsTrue(Regex.IsMatch(body, @"(?m)^\s*worldBuiltAtRandom = false;\s*$"),
                "the saved land was recorded as randomly built, so a later save claims its map needs " +
                "the template draw rather than the seed");
        }

        /// <summary>
        /// Every reason the build cannot act must fall through to the default world <i>and say so</i>.
        /// A silent <c>return false</c> leaves the player in a fresh world with no explanation, which
        /// reads as a corrupted save.
        /// </summary>
        [Test]
        public void BuildSavedLand_NamesEveryReasonItFallsBack()
        {
            string body = BuildSavedLandBody();

            Assert.That(body, Does.Contain("Debug.LogWarning("),
                "the fallbacks are silent, so a cross-land load that could not honour the save looks " +
                "like a save that lost its land");
            Assert.That(body, Does.Contain("Debug.LogError("),
                "a build that failed outright is not reported at error level, so a broken land reads " +
                "as a normal fallback");
        }

        /// <summary>
        /// The header must carry the three fields the boot plan reads, and carry them <b>from the
        /// save</b>. Pinned as the whole assignment, not as <c>"landStage ="</c>: that substring also
        /// matches <c>landStage = 0,</c>, which is precisely the defect — a killed-mutant pass showed
        /// the shorter form surviving a hard-coded zero.
        /// </summary>
        [Test]
        public void SaveMetadata_CarriesTheFieldsTheBootPlanReads()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DeserializerPath),
                "public static SaveMetadata GetSaveMetadata(string saveId)");

            Assert.That(body, Does.Contain("landStage = landStage,"),
                "the land's stage is not copied out of the save, so boot rebuilds the land at stage 0 " +
                "and generates a different map under the save's rooms");
            Assert.That(body, Does.Contain("landVisited = landVisited,"),
                "the visited flag is not copied out of the save");
            Assert.That(body, Does.Contain("playerLevel = saveData.player"),
                "the player's level is not read out of the save, so the rebuilt land's difficulty " +
                "comes from a level-1 assumption");
        }

        // ── Debug room override vs a pending load ─────────────────────────────

        /// <summary>
        /// A pending load must outrank the debug room override. The scene ships with
        /// <c>_useRoomOverride: 1</c>, and the override used to win unconditionally: it set
        /// <c>skipWorldBuild</c>, so boot skipped <c>TryBuildPendingSaveLandAsync</c>, built the
        /// override's collection (<c>rooms_rbl</c> / land <c>begin</c>) instead of the saved land
        /// (<c>thunder</c>), and restored the save's room coordinates into a land that does not have
        /// them. The flag is decided once in <c>Construct</c> — where the pending load is still set —
        /// and <c>SetSkipWorldBuild</c> is gated on the flag. The expression is pinned whole, because a
        /// guard that reads <c>_useRoomOverride</c> again is the same defect wearing a different name.
        /// </summary>
        [Test]
        public void MapBridge_PendingLoadSuppressesTheDebugRoomOverride()
        {
            string construct = SourceLint.MethodBody(
                SourceLint.ReadStripped(MapBridgePath), "public void Construct(");

            int decide = IndexOf(construct, "_roomOverrideActive = _useRoomOverride && !GameBootData.HasPendingLoad;");
            int skipGuard = IndexOf(construct, "if (_roomOverrideActive)");
            int skipCall = IndexOf(construct, "SetSkipWorldBuild(true)");

            Assert.Less(decide, skipCall,
                "the override is decided after the skip is already set, so a pending load still skips " +
                "the saved-land build");
            Assert.Less(skipGuard, skipCall,
                "SetSkipWorldBuild(true) is not guarded by the decided flag");
            Assert.That(construct.Substring(skipGuard, skipCall - skipGuard), Does.Not.Contain("_useRoomOverride"),
                "the skip guard reads the raw override flag, so a pending load still boots the override " +
                "land and restores the save's rooms into the wrong land");
        }

        /// <summary>
        /// The coroutine that applies the override must use the <b>Construct-time</b> decision. It runs
        /// after <c>GameManager.Start</c> has consumed the pending load, so asking
        /// <c>GameBootData.HasPendingLoad</c> here would always answer false and bring the override
        /// back on — after the saved land was built — replacing the restored rooms with the debug
        /// collection.
        /// </summary>
        [Test]
        public void MapBridge_WaitForInitialization_AppliesTheOverrideOnlyWhenItWasDecidedActive()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MapBridgePath), "private IEnumerator WaitForInitialization()");

            int guard = IndexOf(body, "if (_roomOverrideActive)");
            int apply = IndexOf(body, "TryApplyRoomOverride(landMap)");

            Assert.Less(guard, apply,
                "the override is applied without the Construct-time guard, so a loaded save is " +
                "overwritten by the debug collection");
            Assert.That(body.Substring(guard, apply - guard), Does.Not.Contain("_useRoomOverride"),
                "the apply guard reads the raw override flag, so the debug collection replaces the land " +
                "a loaded save was restored into");
            Assert.That(body, Does.Not.Contain("GameBootData.HasPendingLoad"),
                "the coroutine re-reads the pending load after it was consumed, so the answer is always " +
                "false there and the override comes back on");
        }

        // ── Settings: one writer, loaded before anything reads it ─────────────

        /// <summary>
        /// <c>PipTextTable.MatureContentFilter</c> must have <b>exactly one</b> writer in shipping
        /// code, and it must be <see cref="PFE.UI.Common.SettingsRuntime.Apply"/>.
        ///
        /// <para><b>Why exactly one, repo-wide.</b> Simulation code (<c>PlayerController</c>,
        /// <c>UnitController</c>, <c>PipMessageBody</c>, <c>PipTextTable</c> itself) reads this static
        /// with no settings reference in hand, so it is a mirror that has to be pushed. Two writers —
        /// the main menu and the in-game page — leave the value depending on which screen was touched
        /// last, and a third (boot) adds a third answer. A per-file lint cannot see that; this one
        /// walks the whole tree.</para>
        /// </summary>
        [Test]
        public void MatureContentFilter_HasExactlyOneWriterInTheWholeTree()
        {
            string root = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE");
            Assert.IsTrue(Directory.Exists(root), "The source tree moved: " + root);

            const string Assignment = "PipTextTable.MatureContentFilter =";

            var writers = new List<string>();
            int scanned = 0;

            foreach (string file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string normalized = file.Replace('\\', '/');
                if (normalized.Contains("/Tests/")) continue;

                scanned++;
                string code = SourceLint.StripCommentsAndStrings(File.ReadAllText(file));
                if (code.Contains(Assignment)) writers.Add(normalized.Substring(root.Length + 1));
            }

            // Positive control on the walk itself: a broken glob would scan nothing and pass the
            // assertion below vacuously. This tree has hundreds of source files.
            Assert.Greater(scanned, 300,
                "the scan visited almost no files, so `exactly one writer` would be satisfied by a " +
                "search that found nothing at all");

            Assert.That(writers, Has.Count.EqualTo(1),
                "the mature-content filter has " + writers.Count + " writers (" +
                string.Join(", ", writers) + "). It must be pushed from exactly one place — " +
                "SettingsRuntime.Apply — or the value depends on which screen ran last.");

            Assert.That(writers[0], Is.EqualTo(SettingsRuntimePath.Replace('\\', '/')),
                "the filter is written somewhere other than SettingsRuntime, which is the one place " +
                "every screen calls");
        }

        /// <summary>
        /// The store must be adopted <b>before</b> <c>SimClock</c> is constructed from the tick rate.
        /// A load after that point leaves the clock on the asset's default for the whole session, and
        /// nothing reports it — the tick rate simply never matches what the player chose.
        /// </summary>
        [Test]
        public void EngineWiring_LoadsSettingsBeforeConstructingTheClock()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(InstallerPath),
                "public static void Install(IContainerBuilder builder, GameLifetimeScope owner)");

            Assert.Less(
                IndexOf(body, "SettingsRuntime.Load("),
                IndexOf(body, "new SimClock("),
                "SimClock was constructed before the saved tick rate was loaded, so the clock runs at " +
                "the asset's default for the entire session");
        }

        /// <summary>
        /// Every options control must <b>push before it persists</b>, and both through the one applier.
        ///
        /// <para><b>Why the order, and not just the presence.</b> Persisting first would let a crash
        /// between the two writes leave a file describing a state the running game never entered;
        /// skipping <c>Apply</c> would leave the content filter stale until the next boot, so the
        /// player changes it, hears/reads no difference, and changes it back. A presence check passes
        /// on either defect.</para>
        /// </summary>
        [Test]
        public void MainMenu_OptionsCommitPushesBeforeItPersists()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MenuPath), "void CommitOptions()");

            Assert.Less(
                IndexOf(body, "SettingsRuntime.Apply("),
                IndexOf(body, "SettingsRuntime.Save("),
                "the file was written before the running game adopted the value it describes, so an " +
                "interrupted write leaves a file for a state the session never entered");
        }

        /// <summary>
        /// The same rule on the in-game page's two handlers. They are separate methods from the menu's
        /// because the page owns a live device and the menu does not, and each is a place the pair can
        /// be reordered independently.
        /// </summary>
        [Test]
        public void OptPage_OptionsHandlersPushBeforeTheyPersist()
        {
            string stripped = SourceLint.ReadStripped(OptPagePath);

            foreach (string signature in new[]
                     {
                         "private void OnVolumeChanged(bool isSfx, float percent)",
                         "private void OnMatureFilterChanged(bool isOn)",
                     })
            {
                string body = SourceLint.MethodBody(stripped, signature);

                Assert.Less(
                    IndexOf(body, "SettingsRuntime.Apply("),
                    IndexOf(body, "SettingsRuntime.Save("),
                    signature + " persists before it pushes, so the change is lost until the next boot");
            }
        }

        /// <summary>
        /// The asset's own setters must clamp, not the UI's. A slider is one caller; the debug console,
        /// a mod and a save file are others, and a rule that lives in the slider is a rule three of
        /// them skip.
        /// </summary>
        [Test]
        public void GameSettings_ClampsInItsSettersNotInTheUi()
        {
            string stripped = SourceLint.ReadStripped(GameSettingsPath);

            // Pinned by the property's own signature, not by the `set` keyword: `set` first occurs
            // inside some unrelated identifier in almost any C# file, and a brace-match from there
            // would slice the wrong body and pass against it.
            string sfx = SourceLint.MethodBody(stripped, "public float SfxVolume");
            Assert.That(sfx, Does.Contain("GameSettingsCodec.ClampVolume("),
                "the volume setter does not clamp, so an out-of-range value from a mod or the console " +
                "reaches the mixer");

            string apply = SourceLint.MethodBody(
                stripped, "public bool ApplySnapshot(GameSettingsSnapshot snapshot)");
            Assert.That(apply, Does.Contain("GameSettingsCodec.Clamp("),
                "the snapshot applier does not clamp, so a hand-edited settings file installs whatever " +
                "it contains");
        }

        /// <summary>
        /// The main menu adopts the file in <c>LoadResources</c>, which runs before the panel is built.
        /// Building first would show the asset's defaults, and the player's first interaction would
        /// then persist those over the file they had.
        /// </summary>
        [Test]
        public void MainMenu_AdoptsTheFileBeforeBuildingTheOptionsPanel()
        {
            string stripped = SourceLint.ReadStripped(MenuPath);

            string load = SourceLint.MethodBody(stripped, "bool LoadResources()");
            Assert.That(load, Does.Contain("SettingsRuntime.Load("),
                "the main menu never adopts the persisted settings, so the panel shows the asset's " +
                "defaults and the first edit writes them over the player's file");

            string options = SourceLint.MethodBody(stripped, "CanvasGroup BuildOptionsPanel(RectTransform parent)");
            Assert.That(options, Does.Contain("_matureFilterToggle"),
                "the Options panel has no content-filter control");
            Assert.That(options, Does.Contain("_sfxSlider"),
                "the Options panel has no SFX volume control");
            Assert.That(options, Does.Contain("_musicSlider"),
                "the Options panel has no music volume control");

            string commit = SourceLint.MethodBody(stripped, "void CommitOptions()");
            Assert.That(commit, Does.Contain("SettingsRuntime.Apply("),
                "an options edit does not push the filter, so it takes effect only after a restart");
            Assert.That(commit, Does.Contain("SettingsRuntime.Save("),
                "an options edit is not persisted, so it is lost on restart");
        }

        // ── Page 5: the Opt page, not a stub ──────────────────────────────────

        /// <summary>
        /// Page 5 must be the real <c>PipPageOpt</c>. It used to be a <c>PipStubPage</c>, and the
        /// placeholder carried the confirmed Return to Main Menu action so the one thing that worked
        /// would keep working. This pins that the real view is registered and that the return action
        /// survived the replacement.
        /// </summary>
        [Test]
        public void PageFive_IsTheOptPageWithItsReturnActionStillWired()
        {
            string stripped = SourceLint.ReadStripped(PipBootstrapperPath);

            Assert.That(stripped, Does.Contain("new PipPageMainMenuView"),
                "page 5 is not the Opt page any more");
            Assert.That(stripped, Does.Not.Contain("RegisterStub(5"),
                "page 5 is still registered as a stub, so the Opt page is never shown");

            string registration = SourceLint.MethodBody(stripped, "private void RegisterPages()");
            Assert.That(registration, Does.Contain("ReturnRequested = () => _manager.RequestMainMenu()"),
                "the return-to-main-menu action was lost in the page-5 replacement");
            Assert.That(registration, Does.Contain("CrossLandLoadRequested = OnCrossLandLoadRequested"),
                "a cross-land slot cannot reach the reload path, so it reports a failure the player " +
                "cannot act on");
            Assert.That(registration, Does.Contain("Settings = ResolveGameSettings()"),
                "the page has no settings object, so its Options sub-tab drives nothing");
        }

        /// <summary>
        /// The load must choose its route <b>before</b> it touches the map, and the cross-land branch
        /// must leave before the in-place restore. Restoring first and reloading afterwards writes the
        /// other land's room coordinates into this land's grid — the exact failure the route exists to
        /// prevent — and then discards the work.
        /// </summary>
        [Test]
        public void StartLoad_ChoosesTheRouteBeforeTouchingTheMap()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(OptPagePath), "private void StartLoad(int slot)");

            Assert.Less(
                IndexOf(body, "BootLoadLandRules.Route("),
                IndexOf(body, "manager.LoadGame("),
                "the in-place restore was issued before the route was decided");
            Assert.Less(
                IndexOf(body, "CrossLandLoadRequested.Invoke("),
                IndexOf(body, "manager.LoadGame("),
                "the cross-land branch falls through into the in-place restore, which writes the other " +
                "land's room coordinates into this land's grid");
        }

        /// <summary>
        /// A slot's id is the page↔disk contract: <c>slot_N</c>. The save must be written under the
        /// slot the player selected, through <c>SlotSaveId</c>, and the list must be re-read before the
        /// success message — otherwise the row the player just wrote still reads "Empty slot" while the
        /// status strip says it saved.
        /// </summary>
        [Test]
        public void OnConfirm_SavesThroughTheSlotIdAndRefreshesTheList()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(OptPagePath), "private void OnConfirm()");

            Assert.That(body, Does.Contain("SaveGame(SlotSaveId(slot))"),
                "the save was written under an id that is not the slot the player picked, so the row " +
                "and the file disagree");
            Assert.Less(
                IndexOf(body, "RefreshSlotsFromDisk()"),
                IndexOf(body, "ReportSaved("),
                "the success message was shown before the list was re-read, so the row still reads " +
                "Empty while the strip says Saved");
            Assert.That(body, Does.Contain("ReportFailure("),
                "a failed save is not reported, so the player believes the slot was written");
        }

        /// <summary>
        /// The slot list is rebuilt from the files on disk, keyed by the same <c>slot_N</c> ids, so the
        /// page shows what <c>SaveManager</c> actually holds rather than a cached copy that a
        /// background autosave can invalidate.
        ///
        /// <para><b>Keyed by <c>SlotSaveId(slot)</c>, not by the save's position in the list.</b> The
        /// list is walked slot-first and each row asks for its own id, so a save that is missing, or
        /// that belongs to no slot (an autosave, a quicksave), leaves its row empty instead of shifting
        /// every later save up one — which would put slot 3's file under slot 2's label.</para>
        /// </summary>
        [Test]
        public void RefreshSlots_ReadsTheFilesOnDisk()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(OptPagePath), "private void RefreshSlotsFromDisk()");

            Assert.That(body, Does.Contain("GetAllSaves()"),
                "the slot list does not read the saves, so it can only show a stale copy");
            Assert.That(body, Does.Contain("SlotSaveId(slot)"),
                "the rows are not keyed by slot id, so a save lands in whichever row the list order " +
                "happens to put it in");
            Assert.That(body, Does.Contain("PipSaveSlot.Empty(slot)"),
                "a slot with no file behind it is skipped rather than rendered empty, so the rows " +
                "below it shift up");
        }

        /// <summary>
        /// A scene load destroys the page that asked for it, so the request must be parked in
        /// <c>GameBootData</c> <b>before</b> the reload, and cleared when the reload is refused —
        /// otherwise the next unrelated boot opens that save.
        /// </summary>
        [Test]
        public void CrossLandLoad_ParksTheRequestBeforeReloadingAndClearsItOnRefusal()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipBootstrapperPath),
                "private void OnCrossLandLoadRequested(string saveId, string landId)");

            Assert.Less(
                IndexOf(body, "GameBootData.SetPendingLoad("),
                IndexOf(body, "RequestGameReload()"),
                "the request was parked after the reload, so the new scene boots with no idea which " +
                "save to open");
            Assert.That(body, Does.Contain("ClearPendingLoad()"),
                "a refused reload leaves the pending load standing, so the next unrelated boot opens " +
                "this save");
        }

        /// <summary>
        /// The reload's scene half must go through <c>SceneTransition</c>, and that one place must name
        /// the <b>game</b> scene from the shared constant. Loading the menu scene would drop the player
        /// back to the title with their save still pending; a literal duplicated at a call site is how
        /// the two directions of the hand-off drift apart — and there are now three call sites
        /// (page 5's return, its cross-land load, and the game-over overlay), so the seam has to be one.
        /// </summary>
        [Test]
        public void CrossLandLoad_ReloadsTheGameSceneThroughTheSharedConstant()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipBootstrapperPath), "private void OnGameReloadRequested()");

            Assert.That(body, Does.Contain("SceneTransition.ReloadGameSceneWithPendingLoad("),
                "the reload does not go through SceneTransition, so it is a third copy of the two " +
                "calls the game-over overlay also needs");

            string transition = SourceLint.MethodBody(
                SourceLint.ReadStripped(SceneTransitionPath),
                "public static void ReloadGameSceneWithPendingLoad(string saveId, string landId)");

            Assert.That(transition, Does.Contain("LoadSceneAsync("),
                "the reload never loads a scene, so a cross-land load does nothing");
            Assert.That(transition, Does.Contain("GameBootData.GameSceneName"),
                "the reload does not use the shared scene-name constant, so the two directions of the " +
                "hand-off can drift to different scene names");
            Assert.Less(
                IndexOf(transition, "GameBootData.SetPendingLoad("),
                IndexOf(transition, "LoadSceneAsync("),
                "the save was parked after the scene load, so the new scene boots with no idea which " +
                "slot to open");
        }

        /// <summary>
        /// The device must close before the scene changes, and must refuse while a key is being
        /// captured. A device left open across a scene load keeps its pause gate held, and the world it
        /// releases is not the one that boots.
        /// </summary>
        [Test]
        public void RequestGameReload_ClosesTheDeviceFirstAndRefusesWhileCapturing()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(PipManagerPath), "public bool RequestGameReload()");

            Assert.Less(
                IndexOf(body, "OnOff(-1)"),
                IndexOf(body, "GameReloadRequested?.Invoke()"),
                "the device was not closed before the reload, so its pause gate stays held across the " +
                "scene change");
            Assert.That(body, Does.Contain("IsInputCaptureActive()"),
                "a reload can fire while the device is capturing a key binding, which destroys the " +
                "capture mid-edit");
        }

        /// <summary>
        /// Both directions of the hand-off must share one literal. <c>GameBootData</c> owns the two
        /// scene names; a page that hard-codes its own copy is how "load from the menu" and "return to
        /// the menu" end up pointing at different scenes after a rename.
        /// </summary>
        [Test]
        public void GameBootData_OwnsBothSceneNames()
        {
            string body = SourceLint.ReadStripped(BootDataPath);

            Assert.That(body, Does.Contain("GameSceneName"),
                "the game scene name has no shared constant");
            Assert.That(body, Does.Contain("MainMenuSceneName"),
                "the main menu scene name has no shared constant");
        }
    }
}
