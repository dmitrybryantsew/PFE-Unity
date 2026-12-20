using System;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Core.Endgame;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the wiring of the death → game-over → endgame path by reading the shipping code.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> Every joint here needs a <c>GameObject</c>, a
    /// <c>Canvas</c> and a scene load: <c>PlayerController.OnDeath</c> is an override on a
    /// <c>MonoBehaviour</c>, <c>GameOverOverlay</c> builds its own canvas in <c>Awake</c>, and
    /// <c>SceneTransition</c> calls <c>SceneLoader</c>. Outside the editor all of that throws
    /// <c>SecurityException</c> before a single assertion runs — so the rules that <i>can</i> run offline
    /// are in <c>GameOverFlowLogicTests</c> and <c>ScriptEndingCommandTests</c>, and the joints are pinned
    /// here.</para>
    ///
    /// <para><b>Each assertion below names a defect that is invisible in a compile.</b> A death that
    /// announces itself before the authority gate crashes a client; a load button that reloads the scene
    /// while the world is still suspended boots a scene nobody resumes; a hardcore death whose text is
    /// asked of the wrong table prints <c>*gui_hardDie</c> on the last screen of the game.</para>
    /// </summary>
    [TestFixture]
    public class GameOverWiringLintTests
    {
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";
        private const string OverlayPath = "UI/Endgame/GameOverOverlay.cs";
        private const string TransitionPath = "Core/SceneTransition.cs";
        private const string RunnerPath = "Systems/Map/Scripting/ScriptRunner.cs";
        private const string UiInstallerPath = "Core/Installers/UiAndHudInstaller.cs";
        private const string PipBuckBootstrapperPath = "UI/PipBuck/PipBuckBootstrapper.cs";

        // ── PlayerController: the death producer ──────────────────────────────

        [Test]
        public void PlayerController_OnDeath_AnnouncesTheDeathAfterTheAuthorityGate()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);
            string body = SourceLint.MethodBody(source, "protected override void OnDeath()");

            // The body was split for the co-op bleedout: `OnDeath` keeps the authority gate and the
            // decision, and the oracle's own sequence (base.OnDeath → GameOverFlow) lives in
            // `ResolveDeath`, which is what a missed bleedout re-enters through `RaiseDeath`.
            int guard = body.IndexOf("HostWriteGuard.Check(SimAuthority.Authoritative)", StringComparison.Ordinal);
            int resolve = body.IndexOf("ResolveDeath();", StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "OnDeath must keep HostWriteGuard.Check first — a client that originates this write throws.");
            Assert.That(resolve, Is.GreaterThan(guard),
                "The authority gate must come BEFORE the death is resolved: a mirror body that reached " +
                "the hub would show a game over to the client whose peer died.");

            string death = SourceLint.MethodBody(source, "private void ResolveDeath()");
            int baseCall = death.IndexOf("base.OnDeath()", StringComparison.Ordinal);
            int request = death.IndexOf("GameOverFlow.RequestDeath(", StringComparison.Ordinal);

            Assert.That(baseCall, Is.GreaterThanOrEqualTo(0), "ResolveDeath must chain to base.OnDeath().");
            Assert.That(request, Is.GreaterThanOrEqualTo(0),
                "ResolveDeath must announce the death through GameOverFlow, or nothing shows a game over.");
            Assert.That(baseCall, Is.LessThan(request),
                "base.OnDeath() drops loot and raises Died; the flow must see a completed death.");
        }

        [Test]
        public void PlayerController_OnDeath_ReportsWhenNoScreenIsListening()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);
            string body = SourceLint.MethodBody(source, "private void ResolveDeath()");

            int request = body.IndexOf("bool delivered = GameOverFlow.RequestDeath(", StringComparison.Ordinal);
            int branch = body.IndexOf("if (!delivered)", StringComparison.Ordinal);
            int warning = body.IndexOf("Debug.LogWarning(", StringComparison.Ordinal);

            Assert.That(request, Is.GreaterThanOrEqualTo(0), "The return value must be kept, not discarded.");
            Assert.That(branch, Is.GreaterThan(request));
            Assert.That(warning, Is.GreaterThan(branch),
                "A headless run has no overlay; \"the player died and nothing happened\" must be logged " +
                "rather than look like \"the player never died\".");
        }

        [Test]
        public void PlayerController_HasNoSecondDeathPath()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);

            Assert.That(source, Does.Not.Contain("private void Die()"),
                "The old private Die() had no callers and two TODOs; a second death path that nothing " +
                "reaches is a second place to forget the authority gate.");
            Assert.That(source, Does.Not.Contain("TODO: Show game over screen"));
            Assert.That(source, Does.Not.Contain("TODO: Reload last save"));
        }

        [Test]
        public void PlayerController_DoesNotWriteTheControlLockDirectly()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);

            // Both halves of the split death path: neither may grab the lock, and the announcement is
            // still made — from `ResolveDeath`, which is where the sequence moved.
            foreach (string signature in new[] { "protected override void OnDeath()", "private void ResolveDeath()" })
            {
                string body = SourceLint.MethodBody(source, signature);

                Assert.That(Regex.IsMatch(body, @"(?m)^\s*ScriptControlEnabled = false;\s*$"), Is.False,
                    "PlayerScriptControlLock re-asserts its remembered value every frame it disagrees, so " +
                    "a direct write in " + signature + " is undone on the next Update. The lock must be " +
                    "published through IScriptPresentationHost by the sink.");
            }

            Assert.That(SourceLint.MethodBody(source, "private void ResolveDeath()"),
                Does.Contain("GameOverFlow.RequestDeath("),
                "...which is why the lock is the sink's job and the death path's job is only to announce.");
        }

        [Test]
        public void PlayerController_BuildDeathContext_WiresHardcoreAlicornCauseAndCheckpoint()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);
            string body = SourceLint.MethodBody(source, "private DeathContext BuildDeathContext()");

            Assert.That(body, Does.Contain("hardcore: _isHardcoreRun"),
                "BuildDeathContext must pass the run's hardcore ('We live once') state.");
            Assert.That(body, Does.Contain("alicorn: _isAlicornForm"),
                "BuildDeathContext must pass the alicorn-form state (the sole gameplay path to gameover/end_bad).");
            Assert.That(body, Does.Contain("_pendingOrganEvacuation ? DeathCause.Disintegrated : DeathCause.Health"),
                "Organ/blood deaths must escalate to DeathCause.Disintegrated (sost = 3 → evacuate to Base Camp).");
            Assert.That(body, Does.Contain("CurrentCheckpoint != null"),
                "BuildDeathContext must query CampaignManager.CurrentCheckpoint rather than hardcoding false.");
            Assert.That(body, Does.Contain("EndgameRules.RepGoodThreshold"),
                "The reputation ceiling must come from the rules file, not be re-typed as 70 here.");
        }

        [Test]
        public void PlayerController_Resurrect_GrantsDeadPerkAndResetsLatches()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);
            string body = SourceLint.MethodBody(source, "public void Resurrect()");

            Assert.That(body, Does.Contain("HostWriteGuard.Check(SimAuthority.Authoritative)"));
            Assert.That(body, Does.Contain("ResetDeathLatch()"),
                "Clearing _deathRaised is required so a second death after MAS rescue is not suppressed.");
            Assert.That(body, Does.Contain("_characterDeathHandled = false"));
            Assert.That(body, Does.Contain("_pendingOrganEvacuation = false"));
            Assert.That(body, Does.Contain("Radiation.OnResurrect("));
            Assert.That(body, Does.Contain("ClearStatus()"));
            Assert.That(body, Does.Contain("_characterStats.AddPerk(EndgameRules.ResurrectionPerkId)"),
                "UnitPlayer.resurect() grants the 'dead' ('ERS User') perk (UnitPlayer.as:3474).");
        }

        // ── ScriptRunner: the two ending commands ─────────────────────────────

        [Test]
        public void ScriptRunner_RoutesEachEndingCommandToItsOwnArm()
        {
            // Strings must survive here: the assertions are ABOUT the case labels. `ReadStripped` blanks
            // string literals, which would leave `case :` and make every match below impossible.
            string raw = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Systems", "Map", "Scripting", "ScriptRunner.cs"));
            string source = SourceLint.StripCommentsKeepStrings(raw);

            Assert.That(source, Does.Not.Contain("///"), "The comment stripper did not strip.");

            int gameover = source.IndexOf("case \"gameover\":", StringComparison.Ordinal);
            int endgame = source.IndexOf("case \"endgame\":", StringComparison.Ordinal);
            int wait = source.IndexOf("case \"wait\":", StringComparison.Ordinal);

            Assert.That(gameover, Is.GreaterThanOrEqualTo(0), "`gameover` has no dispatch arm.");
            Assert.That(endgame, Is.GreaterThan(gameover), "`endgame` must follow `gameover`.");
            Assert.That(wait, Is.GreaterThan(endgame), "Both ending arms must precede the blocking arm.");

            string gameoverArm = source.Substring(gameover, endgame - gameover);
            string endgameArm = source.Substring(endgame, wait - endgame);

            Assert.That(gameoverArm, Does.Contain("GameOverFlow.RequestGameOver()"),
                "`gameover` is World.endgame(1) (Script.as:541-544).");
            Assert.That(gameoverArm, Does.Not.Contain("RequestEndgame()"),
                "`gameover` must not run the reputation-selected ending.");
            Assert.That(endgameArm, Does.Contain("GameOverFlow.RequestEndgame()"),
                "`endgame` is World.endgame() with param1 defaulting to 0 (Script.as:536-540).");
            Assert.That(endgameArm, Does.Not.Contain("RequestGameOver()"));
        }

        // ── The overlay: the sink and its two exits ───────────────────────────

        [Test]
        public void Overlay_RegistersItselfAsTheOnlySink()
        {
            string source = SourceLint.ReadStripped(OverlayPath);

            string onEnable = SourceLint.MethodBody(source, "private void OnEnable()");
            string onDisable = SourceLint.MethodBody(source, "private void OnDisable()");
            string onDestroy = SourceLint.MethodBody(source, "private void OnDestroy()");

            Assert.That(onEnable, Does.Contain("GameOverFlow.Current = this"),
                "Registration belongs in OnEnable, not Awake: a disabled overlay must not be handed a " +
                "death it will not draw.");
            Assert.That(onDisable, Does.Contain("GameOverFlow.Current = null"));
            Assert.That(onDestroy, Does.Contain("GameOverFlow.Current = null"));
            Assert.That(onDestroy, Does.Contain("ReleaseGate()"),
                "A destroyed overlay must drop its pause-gate hold, or the next scene boots suspended.");
        }

        [Test]
        public void Overlay_ReleasesTheGateBeforeEitherTransition()
        {
            string source = SourceLint.ReadStripped(OverlayPath);

            string load = SourceLint.MethodBody(source, "private void LoadLastSave()");
            int loadRelease = load.IndexOf("ReleaseGate()", StringComparison.Ordinal);
            int reload = load.IndexOf("SceneTransition.ReloadGameSceneWithPendingLoad(", StringComparison.Ordinal);

            Assert.That(loadRelease, Is.GreaterThanOrEqualTo(0), "LoadLastSave must release the gate.");
            Assert.That(reload, Is.GreaterThan(loadRelease),
                "Released BEFORE the transition: a scene load that begins with the world suspended " +
                "boots a scene nobody has resumed, and the new player stands still forever.");
            Assert.That(load, Does.Contain("CanLoadLastSave("),
                "The button must re-check rather than trust that it was enabled.");

            string menu = SourceLint.MethodBody(source, "private void ReturnToMainMenu()");
            int menuRelease = menu.IndexOf("ReleaseGate()", StringComparison.Ordinal);
            int toMenu = menu.IndexOf("SceneTransition.ReturnToMainMenu()", StringComparison.Ordinal);

            Assert.That(menuRelease, Is.GreaterThanOrEqualTo(0));
            Assert.That(toMenu, Is.GreaterThan(menuRelease));
        }

        [Test]
        public void Overlay_TakesThePauseGateOnlyForTheScreenThatNeedsIt()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string open = SourceLint.MethodBody(source, "private void Open()");

            Assert.That(open, Does.Contain("if (_logic.PauseRequested) AcquireGate();"),
                "The acquisition must be CONDITIONAL. `showScene`'s catPause (World.as:1569) is not a " +
                "world pause — its only reader is the S.A.T.S. key — so the endgame screen must leave " +
                "the world running, or the authored `endgame` block stalls at its `wait`.");
            Assert.That(open, Does.Contain("ResolveLoadTarget()"));
            Assert.That(open, Does.Contain("RefreshText()"));
            Assert.That(open, Does.Contain("SetVisible(true)"));
        }

        [Test]
        public void Overlay_CanBeDismissedByALandChange()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string dismiss = SourceLint.MethodBody(source, "public void Dismiss()");

            Assert.That(dismiss, Does.Contain("ReleaseGate()"),
                "A dismissed overlay that kept the gate would leave the world frozen with nothing on " +
                "screen to explain it.");
            Assert.That(dismiss, Does.Contain("UnshowScene()"));
            Assert.That(dismiss, Does.Contain("_logic.Reset()"));

            // The authored `endgame` block ends with `gotoland rbl n=2`, so the land change is the
            // normal way this screen goes away — and the only thing that would otherwise leave it up.
            string bridge = SourceLint.ReadStripped("Systems/Map/MapBridge.cs");
            string transition = SourceLint.MethodBody(bridge, "private IEnumerator RunLandTransition(");

            Assert.That(transition, Does.Contain("GameOverOverlay>()?.Dismiss()"),
                "MapBridge must dismiss the ending screen on a land change, beside ImpMessView.Dismiss.");
        }

        [Test]
        public void Overlay_Dismiss_PreservesActiveRespawnSequence()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string dismiss = SourceLint.MethodBody(source, "public void Dismiss()");

            int terminalGuard = dismiss.IndexOf("if (_logic.IsTerminal)", StringComparison.Ordinal);
            int reset = dismiss.IndexOf("_logic.Reset()", StringComparison.Ordinal);

            Assert.That(terminalGuard, Is.GreaterThanOrEqualTo(0),
                "Dismiss must check _logic.IsTerminal before resetting: a sost == 3 base-camp evacuation " +
                "fires a land transition at t_die == 150 and must not abort Resurrect (100) / ControlRestored (1).");
            Assert.That(reset, Is.GreaterThan(terminalGuard));
        }

        [Test]
        public void Overlay_MakeButton_AssignsCaptionToLabel()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string body = SourceLint.MethodBody(source, "private static Button MakeButton(");

            Assert.That(body, Does.Contain("label.text = caption;"),
                "MakeButton must assign the caption parameter to label.text, or both game-over buttons render blank.");
        }

        [Test]
        public void Overlay_ReadsEachTextFromItsOwnTable()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string refresh = SourceLint.MethodBody(source, "private void RefreshText()");

            Assert.That(refresh, Does.Contain("EndgameRules.HeadingFallbackFor("),
                "The heading must come from EndgameRules.HeadingFallbackFor (pip/dead for hardcore, GAME OVER / THE END otherwise — never the MAS evacuation toast).");
            Assert.That(refresh, Does.Contain("_logic.Text"),
                "The ending paragraph's table travels with its key, so the two cannot be transposed.");
            Assert.That(refresh, Does.Contain("TextInTable("),
                "TextInTable returns null on a miss; Gui() synthesises a marker that gets printed.");
            Assert.That(refresh, Does.Not.Contain("Gui("));
        }

        [Test]
        public void Overlay_SubstitutesThePlayerNameIntoTheEndingText()
        {
            string source = SourceLint.ReadStripped(OverlayPath);
            string refresh = SourceLint.MethodBody(source, "private void RefreshText()");

            Assert.That(refresh, Does.Contain("EndgameRules.SubstituteName("),
                "`end_good` alone uses @lp eleven times; without this the last screen of the game " +
                "prints the raw token.");
        }

        // ── SceneTransition: the one way out ──────────────────────────────────

        [Test]
        public void SceneTransition_ParksTheLoadBeforeItReloads()
        {
            string source = SourceLint.ReadStripped(TransitionPath);
            string body = SourceLint.MethodBody(source, "public static void ReloadGameSceneWithPendingLoad(");

            int park = body.IndexOf("GameBootData.SetPendingLoad(", StringComparison.Ordinal);
            int clearNet = body.IndexOf("PfeNetLaunchData.ClearPending()", StringComparison.Ordinal);
            int clearDraft = body.IndexOf("GameBootData.ClearPendingNewGame()", StringComparison.Ordinal);
            int load = body.IndexOf("SceneLoader.LoadSceneAsync(", StringComparison.Ordinal);

            Assert.That(park, Is.GreaterThanOrEqualTo(0), "The save must be parked for boot to open.");
            Assert.That(load, Is.GreaterThan(park),
                "A write AFTER LoadSceneAsync lands in a scene whose boot has already read it.");
            Assert.That(clearNet, Is.GreaterThanOrEqualTo(0));
            Assert.That(clearNet, Is.LessThan(load),
                "A load must not inherit a LAN request, or it turns into a host/client boot.");
            Assert.That(clearDraft, Is.GreaterThanOrEqualTo(0));
            Assert.That(clearDraft, Is.LessThan(load),
                "A load must not inherit a new-game draft's name and body.");
            Assert.That(body, Does.Contain("string.IsNullOrEmpty(saveId)"),
                "An empty id must be refused before anything is parked.");
        }

        [Test]
        public void PipBuckBootstrapper_UsesTheSharedSeam()
        {
            string source = SourceLint.ReadStripped(PipBuckBootstrapperPath);

            Assert.That(source, Does.Contain("SceneTransition.ReturnToMainMenu()"),
                "Page 5's Return to Main Menu must go through the shared seam.");
            Assert.That(source, Does.Contain("SceneTransition.ReloadGameSceneWithPendingLoad("),
                "Page 5's cross-land load must go through the shared seam.");
            Assert.That(source, Does.Not.Contain("SceneLoader.LoadSceneAsync(GameBootData.GameSceneName"),
                "A private copy of the two-call sequence is a copy of its two ordering rules as well.");
        }

        [Test]
        public void UiInstaller_ForcesTheOverlayIntoExistence()
        {
            string source = SourceLint.ReadStripped(UiInstallerPath);

            Assert.That(source, Does.Contain("RegisterComponentOnNewGameObject<PFE.UI.Endgame.GameOverOverlay>"));
            Assert.That(source, Does.Contain("container.Resolve<PFE.UI.Endgame.GameOverOverlay>()"),
                "Nothing injects the overlay — PlayerController and ScriptRunner reach it through a " +
                "static hub — so without an explicit resolve VContainer never constructs it and every " +
                "death is silent.");
        }

        // ── The data the rules point at ───────────────────────────────────────

        [Test]
        public void EndingTexts_ExistInTheTableTheRulesName()
        {
            string path = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources",
                "Localisation", "text_en.xml");
            Assert.IsTrue(File.Exists(path), "The text table moved: " + path);
            string xml = File.ReadAllText(path);

            foreach (string key in new[]
                     {
                         EndgameRules.GoodEndingKey,
                         EndgameRules.NormalEndingKey,
                         EndgameRules.BadEndingKey,
                     })
            {
                Assert.That(xml, Does.Contain("<gui id=\"" + key + "\""),
                    $"`{key}` must be a <gui> entry — EndgameRules.EndingRef says it is.");
            }

            foreach (string key in new[]
                     {
                         EndgameRules.GameOverMessageKey,
                         EndgameRules.HardcoreDeathKey,
                         EndgameRules.HardcoreDisintegrationKey,
                     })
            {
                Assert.That(xml, Does.Contain("<txt id=\"" + key + "\""),
                    $"`{key}` must be a <txt> entry — EndgameRules.EvacuationRef/HardcoreRef say it is.");
            }

            Assert.That(xml, Does.Contain("<pip id=\"" + EndgameRules.HardcoreTitleKey + "\""),
                "`dead` ('Character perished') must be a <pip> entry — EndgameRules.HardcoreTitleRef says it is.");
            Assert.That(xml, Does.Contain("<eff id=\"" + EndgameRules.ResurrectionPerkId + "\""),
                "`dead` ('ERS User') must be an <eff> entry for the resurrection perk.");
        }

        [Test]
        public void ScriptedAndEndingMusic_ReachTheMusicService()
        {
            string hostSource = SourceLint.ReadStripped("Systems/Map/Scripting/ScriptPresentationHost.cs");
            string playMusic = SourceLint.MethodBody(hostSource, "public void PlayMusic(");

            Assert.That(playMusic, Does.Contain("_music.PlayTrack(trackId, loops)"),
                "music/music_rep must drive the music service instead of reporting an unconsumed verb.");
            Assert.That(playMusic, Does.Not.Contain("ReportUnconsumed"));

            string overlaySource = SourceLint.ReadStripped(OverlayPath);
            Assert.That(overlaySource, Does.Contain("_presentation.PlayMusic(cue, cueLoops)"),
                "the ending/game-over cue must reach the presentation host.");
            Assert.That(overlaySource, Does.Contain("HardcoreDeathMusic ? 1 : 0"),
                "harddie is playMusic(\"harddie\", 1) — one play; the ending track loops.");
        }

        [Test]
        public void RepGoodThreshold_MatchesTheHudTier()
        {
            Assert.That(EndgameRules.RepGoodThreshold, Is.EqualTo(PipStatList.ReputationGood),
                "The ending gate and the HUD's top tier are the same oracle field (Pers.repGood). A " +
                "divergence would either deny the good ending to a player the HUD calls \"max\" or grant " +
                "it to one it does not.");
        }
    }
}
