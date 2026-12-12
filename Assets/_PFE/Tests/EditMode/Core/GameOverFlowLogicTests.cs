using System.Collections.Generic;
using NUnit.Framework;
using PFE.Core.Endgame;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// Pins the death → game-over → endgame state machine and the two rules the ending screen asks of it.
    ///
    /// <para><b>Why this file exists at all.</b> The oracle's death sequence is
    /// <c>UnitPlayer.die()</c> setting <c>World.t_die = 300</c> and <c>World.ggDieStep()</c> firing one
    /// action per threshold (<c>World.as:1183-1222</c>): fade out at 200, teleport at 150, resurrect at
    /// 100, hand control back at 1. Every one of those is an off-by-one waiting to happen, and none of
    /// them is visible in a compile — a sequence that fades out and never fades back in is a black
    /// screen, and a <c>controlOn</c> that fires one frame early lets the player walk around as a corpse
    /// during their own death. The machine is Unity-free precisely so all of that is testable here.</para>
    ///
    /// <para><b>What the port cannot answer yet is asserted as such, not skipped.</b> There is no
    /// hardcore flag, no alicorn form and no checkpoint in the port, so <c>PlayerController</c> always
    /// reports the ordinary no-checkpoint death. The <i>rules</i> for the other branches are still
    /// ported and pinned below, because the day each flag lands it must not have to re-derive what the
    /// oracle does — and because a rule that is only reachable through an unported flag is exactly the
    /// rule that gets silently wrong.</para>
    /// </summary>
    [TestFixture]
    public class GameOverFlowLogicTests
    {
        private static readonly DeathContext AlicornDeath =
            new DeathContext(false, true, DeathCause.Health, 0, EndgameRules.RepGoodThreshold, true);

        private static readonly DeathContext HardcoreDeath =
            new DeathContext(true, false, DeathCause.Health, 0, EndgameRules.RepGoodThreshold, true);

        private static readonly DeathContext HardcoreDisintegration =
            new DeathContext(true, false, DeathCause.Disintegrated, 0, EndgameRules.RepGoodThreshold, false);

        /// <summary>Runs <paramref name="frames"/> ticks and returns every step that fired.</summary>
        private static List<DeathStep> Advance(GameOverFlowLogic logic, int frames, bool worldPaused = false)
        {
            var steps = new List<DeathStep>();
            for (int i = 0; i < frames; i++)
            {
                DeathStep step = logic.Tick(worldPaused);
                if (step != DeathStep.None) steps.Add(step);
            }

            return steps;
        }

        // ── Begin: which of the three outcomes a death resolves to ────────────

        [Test]
        public void Begin_OrdinaryDeathWithACheckpoint_StartsTheOraclesTimer()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);

            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay));
            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.CheckpointRespawn));
            Assert.That(logic.FramesRemaining, Is.EqualTo(GameOverFlowLogic.DeathFrames),
                "`World.t_die = 300` (UnitPlayer.as:3452).");
            Assert.That(logic.ControlLocked, Is.True, "`die()` calls `controlOff()` before anything else.");
            Assert.That(logic.IsTerminal, Is.False);
            Assert.That(logic.PauseRequested, Is.False,
                "The delay runs inside a live world — the camera is still fading over a real scene.");
        }

        [Test]
        public void Begin_OrdinaryDeathWithNoCheckpoint_StillRespawns()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.OrdinaryWithoutCheckpoint);

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.CheckpointRespawn),
                "Non-hardcore, non-alicorn death NEVER opens gameover/end_bad in AS3: Land.gotoCheckPoint " +
                "with a null currentCP calls gg.setNull() (resetting weapons/filters) and returns, after " +
                "which World.ggDieStep still fades in, runs gg.resurect() + addPerk(\"dead\") at frame 100, " +
                "and restores control at frame 1 (Land.as:1440-1447, World.as:1191-1220).");
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay));
            Assert.That(logic.EvacuatesToBase, Is.False);
        }

        [Test]
        public void Begin_DisintegratedNonHardcore_EvacuatesToBaseAndStillRespawns()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(false, false, DeathCause.Disintegrated, 0, EndgameRules.RepGoodThreshold, false));

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.CheckpointRespawn),
                "`sost == 3` (Pers.die()) evacuates to Base Camp (`rbl`) at t_die == 150, then resurrects at 100.");
            Assert.That(logic.EvacuatesToBase, Is.True);
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay));
        }

        [Test]
        public void Begin_HardcoreDeath_SkipsTheTimerAndIsTerminal()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(HardcoreDeath);

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.HardcoreDeath));
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.GameOver));
            Assert.That(logic.FramesRemaining, Is.EqualTo(0),
                "The oracle never sets `t_die` on the hardcore branch (UnitPlayer.as:3431-3447), so " +
                "nothing fades, nothing resurrects, and controlOn() refuses forever afterwards.");
            Assert.That(logic.IsTerminal, Is.True);
            Assert.That(logic.PauseRequested, Is.True);
            Assert.That(logic.ControlLocked, Is.False, "Control is not 'locked for now' — it is gone.");
        }

        [Test]
        public void Begin_HardcoreIsTestedBeforeAlicorn()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(true, true, DeathCause.Health, 0, 70, true));

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.HardcoreDeath),
                "`die()` checks `pers.hardcore` before it ever sets t_die. Testing alicorn first would " +
                "send a hardcore player into the ending cinematic and then let them load a save they " +
                "were supposed to have lost.");
        }

        [Test]
        public void Begin_AlicornDeath_StillRunsTheDelay()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(AlicornDeath);

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.GameOver));
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay),
                "The alicorn branch is reached FROM the delay at t_die == 150, not at death.");
        }

        // ── Co-op: reroll and party wipe ──────────────────────────────────────

        [Test]
        public void Begin_CoopReroll_RunsTheDelayAndIsNotTerminal()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(true, false, DeathCause.Health, 0, 70, true, coopReroll: true));

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.CoopReroll));
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay),
                "the party is still standing, so the body has to come back — this is a death with a " +
                "respawn, not an ending");
            Assert.That(logic.IsTerminal, Is.False);
            Assert.That(logic.FramesRemaining, Is.EqualTo(GameOverFlowLogic.DeathFrames));
            Assert.That(logic.ControlLocked, Is.True);
        }

        [Test]
        public void Begin_CoopRerollOutranksHardcore()
        {
            var logic = new GameOverFlowLogic();
            // Permadeath co-op: `Hardcore` is true as well, and the personal death must not become the
            // run-ending hardcore screen.
            logic.Begin(new DeathContext(true, false, DeathCause.Health, 0, 70, true, coopReroll: true));

            Assert.That(logic.Outcome, Is.Not.EqualTo(DeathOutcome.HardcoreDeath),
                "a character lost while the party lives is a reroll; a hardcore death ends the run");
        }

        [Test]
        public void Begin_CoopPartyWipe_IsTheGameOverScreen()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(true, false, DeathCause.Health, 0, 70, true, coopPartyWipe: true));

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.GameOver),
                "the run is lost — the same terminal screen a bad ending uses, not a personal reroll");
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.DeathDelay),
                "the fade still runs first, exactly as it does on the alicorn path");
            Assert.That(logic.Ending, Is.EqualTo(EndingKind.Bad));

            // The screen itself is reached at the transition frame, which is where the wipe becomes
            // terminal. Asserting `IsTerminal` at `Begin` would be asserting the wrong frame.
            List<DeathStep> steps = Advance(logic, GameOverFlowLogic.DeathFrames);

            Assert.That(steps, Has.Member(DeathStep.OpenGameOver));
            Assert.That(logic.IsTerminal, Is.True);
        }

        [Test]
        public void Begin_CoopPartyWipeOutranksThePersonalReroll()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(true, false, DeathCause.Health, 0, 70, true,
                coopReroll: true, coopPartyWipe: true));

            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.GameOver),
                "both flags can be true at once; the run ending has to win or one tick produces two " +
                "terminal outcomes");
        }

        [Test]
        public void Tick_CoopRerollTakesTheCheckpointArmAtFrame150()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(new DeathContext(true, false, DeathCause.Health, 0, 70, true, coopReroll: true));

            List<DeathStep> steps = Advance(logic, GameOverFlowLogic.DeathFrames);

            Assert.That(steps, Has.Member(DeathStep.Checkpoint),
                "the rerolled character comes back where the party is, not at a game-over screen");
            Assert.That(steps, Has.No.Member(DeathStep.OpenGameOver));
            Assert.That(steps, Has.Member(DeathStep.ControlRestored));
        }

        // ── Tick: the four thresholds ─────────────────────────────────────────

        [Test]
        public void Tick_FadesOutOnceAtFrame200()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);

            // AS3 decrements FIRST and then tests, so the tick that reads 200 is the hundredth.
            Assert.That(Advance(logic, 99), Is.Empty, "Nothing fires before t_die reaches 200.");
            Assert.That(logic.FramesRemaining, Is.EqualTo(201));

            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.FadeOut));
            Assert.That(logic.FramesRemaining, Is.EqualTo(GameOverFlowLogic.FadeOutFrame));
            Assert.That(logic.FadeRate, Is.EqualTo(2.2f),
                "`cam.dblack = 2.2` (World.as:1189). Pinned as a LITERAL, not against " +
                "GameOverFlowLogic.FadeOutRate — a comparison against the constant agrees with whatever " +
                "the constant becomes, which is how a sign flip survives.");
            Assert.That(Advance(logic, 10), Is.Empty, "The fade is a rate, not a repeated event.");
        }

        [Test]
        public void Tick_RestoresTheCheckpointAtFrame150_AndFadesIn()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);
            Advance(logic, 149);

            Assert.That(logic.FramesRemaining, Is.EqualTo(151));
            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.Checkpoint));
            Assert.That(logic.FramesRemaining, Is.EqualTo(GameOverFlowLogic.TransitionFrame));
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Respawn));
            Assert.That(logic.FadeRate, Is.EqualTo(-4f),
                "`cam.dblack = -4` (World.as:1209) — NEGATIVE fades in. The fade-in starts on the SAME " +
                "frame as the teleport, which is why one step carries both.");
            Assert.That(logic.ControlLocked, Is.True);
        }

        [Test]
        public void Tick_ResurrectsAtFrame100_AndRestoresControlAtFrame1()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);
            Advance(logic, 199);   // t_die 300 -> 101

            Assert.That(logic.FramesRemaining, Is.EqualTo(101));
            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.Resurrect));
            Assert.That(logic.FramesRemaining, Is.EqualTo(GameOverFlowLogic.ResurrectFrame));

            Assert.That(Advance(logic, 98), Is.Empty, "t_die 99 .. 2 fires nothing.");
            Assert.That(logic.FramesRemaining, Is.EqualTo(2));

            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.ControlRestored));
            Assert.That(logic.FramesRemaining, Is.EqualTo(0));
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Alive),
                "t_die == 1 is the last frame of the sequence, so the phase returns to Alive with it.");
            Assert.That(logic.ControlLocked, Is.False);
            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.None), "The sequence does not tick on afterwards.");
        }

        [Test]
        public void Tick_AlicornDeath_OpensTheGameOverAtFrame150_AndStopsTheTimer()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(AlicornDeath);
            Advance(logic, 149);

            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.OpenGameOver),
                "`this.game.runScript(\"gameover\")` (World.as:1193-1196).");
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.GameOver));
            Assert.That(logic.FramesRemaining, Is.EqualTo(0),
                "`this.t_die = 0;` — the script takes over, so nothing after this frame belongs to the " +
                "death sequence.");
            Assert.That(logic.FadeRate, Is.EqualTo(0f),
                "The screen does NOT fade back in on this branch: the ending takes it.");
            Assert.That(logic.IsTerminal, Is.True);
            Assert.That(Advance(logic, 300), Is.Empty, "A terminal phase never advances the timer again.");
        }

        [Test]
        public void Tick_WhileTheWorldIsPaused_DoesNotAdvanceTheTimer()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);
            Advance(logic, 99);

            Assert.That(Advance(logic, 500, worldPaused: true), Is.Empty);
            Assert.That(logic.FramesRemaining, Is.EqualTo(201),
                "ggDieStep sits inside `if (allStat == 1 && !onPause)` (World.as:1257, :1270-1273): " +
                "opening an interface during the death delay FREEZES the sequence.");

            Assert.That(logic.Tick(), Is.EqualTo(DeathStep.FadeOut),
                "...and closing it resumes exactly where it stopped.");
        }

        [Test]
        public void Tick_WhenAlive_DoesNothing()
        {
            var logic = new GameOverFlowLogic();

            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Alive));
            Assert.That(Advance(logic, 50), Is.Empty);
            Assert.That(logic.FramesRemaining, Is.EqualTo(0));
        }

        // ── The two predicates a view reads ───────────────────────────────────

        [Test]
        public void ThresholdConstantsAreTheOraclesNumbers()
        {
            // `UnitPlayer.die()` and `World.ggDieStep()` are one chain of magic numbers, and each is a
            // distinct visible beat. Pinned here as literals so a one-token edit to any of them fails,
            // independently of the behaviour tests above (which assert the flow USES the constants).
            Assert.That(GameOverFlowLogic.DeathFrames, Is.EqualTo(300), "`World.t_die = 300` (UnitPlayer.as:3452).");
            Assert.That(GameOverFlowLogic.FadeOutFrame, Is.EqualTo(200), "`t_die == 200` (World.as:1187).");
            Assert.That(GameOverFlowLogic.FadeOutRate, Is.EqualTo(2.2f), "`cam.dblack = 2.2` (World.as:1189).");
            Assert.That(GameOverFlowLogic.TransitionFrame, Is.EqualTo(150), "`t_die == 150` (World.as:1191).");
            Assert.That(GameOverFlowLogic.FadeInRate, Is.EqualTo(-4f),
                "`cam.dblack = -4` (World.as:1209) — the sign is the direction: negative fades IN.");
            Assert.That(GameOverFlowLogic.ResurrectFrame, Is.EqualTo(100), "`t_die == 100` (World.as:1213).");
            Assert.That(GameOverFlowLogic.ControlFrame, Is.EqualTo(1), "`t_die == 1` (World.as:1217).");
        }

        [Test]
        public void ControlLocked_CoversOnlyTheDelayAndTheRespawn()
        {
            var logic = new GameOverFlowLogic();

            Assert.That(logic.ControlLocked, Is.False, "Alive.");

            logic.Begin(DeathContext.Ordinary);
            Assert.That(logic.ControlLocked, Is.True, "DeathDelay.");

            Advance(logic, 150);
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Respawn));
            Assert.That(logic.ControlLocked, Is.True, "Respawn.");

            Advance(logic, 150);
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Alive));
            Assert.That(logic.ControlLocked, Is.False);
        }

        [Test]
        public void PauseRequested_CoversOnlyTheGameOverScreen()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(DeathContext.Ordinary);
            Assert.That(logic.PauseRequested, Is.False, "The delay runs in the world.");

            Advance(logic, 300);
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Alive));

            logic.BeginGameOver();
            Assert.That(logic.PauseRequested, Is.True,
                "The oracle pauses here only because the `gameover` block opens PipBuck page 5; this " +
                "overlay replaces that page, so it must take the pause itself.");

            logic.BeginEndgame(0, 70);
            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Endgame));
            Assert.That(logic.PauseRequested, Is.False,
                "`showScene`'s `catPause` (World.as:1569) is NOT a world pause — its only reader is the " +
                "S.A.T.S. key (World.as:1379), and the world's own pause is allStat, which does not " +
                "include it. Pausing here would stall the authored `endgame` block at its `wait` and the " +
                "player would never see `dialog dial_endgame` or reach `gotoland rbl`.");
        }

        [Test]
        public void Reset_ReturnsToAlive()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(HardcoreDeath);
            Assert.That(logic.IsTerminal, Is.True);

            logic.Reset();

            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Alive));
            Assert.That(logic.Outcome, Is.EqualTo(DeathOutcome.CheckpointRespawn));
            Assert.That(logic.FramesRemaining, Is.EqualTo(0));
            Assert.That(logic.FadeRate, Is.EqualTo(0f));
            Assert.That(logic.Ending, Is.EqualTo(EndingKind.Normal));
        }

        // ── Ending selection: World.endgame(0|1) ──────────────────────────────

        [Test]
        public void BeginEndgame_UsesTheReputationAndSkipsTheDelay()
        {
            var logic = new GameOverFlowLogic();
            logic.BeginEndgame(reputation: 10, repGood: 70);

            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.Endgame));
            Assert.That(logic.Ending, Is.EqualTo(EndingKind.Normal));
            Assert.That(logic.FramesRemaining, Is.EqualTo(0),
                "The authored `endgame` block does its own `dblack 1 t=5` / `black 1` before the " +
                "command, so a second fade would be a second fade (GameData.as:1691-1703).");
            Assert.That(logic.IsTerminal, Is.True);
        }

        [Test]
        public void BeginEndgame_AtTheThreshold_IsTheGoodEnding()
        {
            var logic = new GameOverFlowLogic();
            logic.BeginEndgame(reputation: 70, repGood: 70);

            Assert.That(logic.Ending, Is.EqualTo(EndingKind.Good),
                "`pers.rep >= pers.repGood` is inclusive (World.as:1617): a player sitting exactly on " +
                "the threshold earns the good ending.");
        }

        [Test]
        public void BeginGameOver_IsAlwaysTheBadEnding()
        {
            var logic = new GameOverFlowLogic();
            logic.BeginGameOver();

            Assert.That(logic.Phase, Is.EqualTo(DeathPhase.GameOver));
            Assert.That(logic.Ending, Is.EqualTo(EndingKind.Bad));
            Assert.That(logic.Text.Key, Is.EqualTo(EndgameRules.BadEndingKey));
        }

        [Test]
        public void KindFor_IsInclusiveAtTheThreshold()
        {
            Assert.That(EndgameRules.KindFor(70, 70), Is.EqualTo(EndingKind.Good));
            Assert.That(EndgameRules.KindFor(71, 70), Is.EqualTo(EndingKind.Good));
            Assert.That(EndgameRules.KindFor(69, 70), Is.EqualTo(EndingKind.Normal));
        }

        [Test]
        public void MusicFor_OnlyTheGoodEndingHasOne()
        {
            Assert.That(EndgameRules.MusicFor(EndingKind.Good),
                Is.EqualTo(EndgameRules.GoodEndingMusic));
            Assert.That(EndgameRules.MusicFor(EndingKind.Normal), Is.Null,
                "`Snd.playMusic(\"music_fall_2\")` is inside the good branch alone (World.as:1620). A " +
                "port that played it for all three would give the bleak endings the triumphant score.");
            Assert.That(EndgameRules.MusicFor(EndingKind.Bad), Is.Null);
        }

        [Test]
        public void SceneFor_BadIsTheGameOverTimeline_OthersAreTheEndgame()
        {
            Assert.That(EndgameRules.SceneFor(EndingKind.Bad),
                Is.EqualTo(EndgameRules.GameOverSceneId));
            Assert.That(EndgameRules.SceneFor(EndingKind.Normal),
                Is.EqualTo(EndgameRules.EndgameSceneId));
            Assert.That(EndgameRules.SceneFor(EndingKind.Good),
                Is.EqualTo(EndgameRules.EndgameSceneId));
        }

        [Test]
        public void TextKeyFor_MapsEachKind()
        {
            Assert.That(EndgameRules.TextKeyFor(EndingKind.Good), Is.EqualTo("end_good"));
            Assert.That(EndgameRules.TextKeyFor(EndingKind.Normal), Is.EqualTo("end_norm"));
            Assert.That(EndgameRules.TextKeyFor(EndingKind.Bad), Is.EqualTo("end_bad"));
        }

        // ── Where the text lives: the table is half the address ───────────────

        [Test]
        public void EvacuationRef_IsTheTxtGameoverLine()
        {
            EndingTextRef evac = EndgameRules.EvacuationRef();

            Assert.That(evac.Table, Is.EqualTo(EndgameRules.TxtTable),
                "`gameover` is a `<txt>` entry (text_en.xml:7299), the MAS evacuation toast shown by Pers.die().");
            Assert.That(evac.Key, Is.EqualTo("gameover"));
        }

        [Test]
        public void HeadingFallbackFor_UsesPipDeadForHardcoreAndNeverUsesEvacuationToast()
        {
            string hardcoreFallback = EndgameRules.HeadingFallbackFor(
                DeathPhase.GameOver, DeathOutcome.HardcoreDeath, out EndingTextRef? hardcoreRef);
            Assert.That(hardcoreRef.HasValue, Is.True);
            Assert.That(hardcoreRef.Value.Table, Is.EqualTo(EndgameRules.PipTable));
            Assert.That(hardcoreRef.Value.Key, Is.EqualTo(EndgameRules.HardcoreTitleKey));
            Assert.That(hardcoreFallback, Is.EqualTo("GAME OVER"));

            string badFallback = EndgameRules.HeadingFallbackFor(
                DeathPhase.GameOver, DeathOutcome.GameOver, out EndingTextRef? badRef);
            Assert.That(badRef.HasValue, Is.False,
                "The alicorn / gameover bad ending must NOT reuse the MAS evacuation toast as its heading.");
            Assert.That(badFallback, Is.EqualTo("GAME OVER"));

            string endFallback = EndgameRules.HeadingFallbackFor(
                DeathPhase.Endgame, DeathOutcome.GameOver, out EndingTextRef? endRef);
            Assert.That(endRef.HasValue, Is.False);
            Assert.That(endFallback, Is.EqualTo("THE END"));
        }

        [Test]
        public void ResurrectRules_MatchOraclesFormulaAndPerkId()
        {
            Assert.That(EndgameRules.ResurrectionPerkId, Is.EqualTo("dead"),
                "UnitPlayer.resurect() grants pers.addPerk(\"dead\") ('ERS User', UnitPlayer.as:3474).");
            Assert.That(EndgameRules.ResurrectHp(100f), Is.EqualTo(50f));
            Assert.That(EndgameRules.ResurrectHp(300f), Is.EqualTo(100f),
                "`Math.min(100, maxhp / 2)` caps resurrection HP at 100 (UnitPlayer.as:3472).");
            Assert.That(EndgameRules.ResurrectHp(0f), Is.EqualTo(1f));
            Assert.That(EndgameRules.EvacuatesToBase(DeathCause.Health), Is.False);
            Assert.That(EndgameRules.EvacuatesToBase(DeathCause.Disintegrated), Is.True);
        }

        [Test]
        public void FormatHardcoreText_AppendsPlayerNameAndNormalizesLineBreaks()
        {
            Assert.That(EndgameRules.FormatHardcoreText("Rest in peace,", "Littlepip"),
                Is.EqualTo("Rest in peace, Littlepip"));
            Assert.That(EndgameRules.FormatHardcoreText("Line 1[br]Line 2", ""),
                Is.EqualTo("Line 1\nLine 2"));
        }

        [Test]
        public void EndingRef_IsAlwaysTheGuiTable()
        {
            foreach (EndingKind kind in new[] { EndingKind.Good, EndingKind.Normal, EndingKind.Bad })
            {
                Assert.That(EndgameRules.EndingRef(kind).Table, Is.EqualTo(EndgameRules.GuiTable));
            }
        }

        [Test]
        public void Text_ForAnEnding_UsesTheGuiTable()
        {
            var logic = new GameOverFlowLogic();
            logic.BeginEndgame(0, 70);

            Assert.That(logic.Text.Table, Is.EqualTo(EndgameRules.GuiTable));
            Assert.That(logic.Text.Key, Is.EqualTo(EndgameRules.NormalEndingKey));
            Assert.That(logic.EndingTextKey, Is.EqualTo(logic.Text.Key));
        }

        [Test]
        public void Text_ForAHardcoreDeath_UsesTheTxtTable()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(HardcoreDeath);

            Assert.That(logic.Text.Table, Is.EqualTo(EndgameRules.TxtTable));
            Assert.That(logic.Text.Key, Is.EqualTo(EndgameRules.HardcoreDeathKey));
        }

        [Test]
        public void Text_ForAHardcoreDisintegration_IsTheIncompatibleWithLifeVariant()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(HardcoreDisintegration);

            Assert.That(logic.Text.Key, Is.EqualTo(EndgameRules.HardcoreDisintegrationKey),
                "`param1 == 10` picks hardDie2 (UnitPlayer.as:3439-3444).");
            Assert.That(logic.Text.Table, Is.EqualTo(EndgameRules.TxtTable));
        }

        [Test]
        public void MusicCue_HardcoreDeathPlaysTheHardieTrack()
        {
            var logic = new GameOverFlowLogic();
            logic.Begin(HardcoreDeath);

            Assert.That(logic.MusicCue, Is.EqualTo(EndgameRules.HardcoreDeathMusic),
                "`Snd.playMusic(\"harddie\", 1)` (UnitPlayer.as:3446).");
        }

        [Test]
        public void MusicCue_IsNullForTheNormalEnding_AndTheGameOver()
        {
            var logic = new GameOverFlowLogic();

            logic.BeginEndgame(0, 70);
            Assert.That(logic.MusicCue, Is.Null);

            logic.BeginEndgame(70, 70);
            Assert.That(logic.MusicCue, Is.EqualTo(EndgameRules.GoodEndingMusic));

            logic.BeginGameOver();
            Assert.That(logic.MusicCue, Is.Null);
        }

        [Test]
        public void SceneId_IsTheTimelineTheEndingWouldPlay()
        {
            var logic = new GameOverFlowLogic();

            logic.BeginGameOver();
            Assert.That(logic.SceneId, Is.EqualTo(EndgameRules.GameOverSceneId));

            logic.BeginEndgame(0, 70);
            Assert.That(logic.SceneId, Is.EqualTo(EndgameRules.EndgameSceneId));
        }

        // ── "Load last save" must never lie ───────────────────────────────────

        [Test]
        public void CanLoadLastSave_RefusesAMissingOrEmptyId()
        {
            Assert.That(EndgameRules.CanLoadLastSave(null), Is.False);
            Assert.That(EndgameRules.CanLoadLastSave(string.Empty), Is.False);
            Assert.That(EndgameRules.CanLoadLastSave("slot_3"), Is.True);
        }

        [Test]
        public void PickNewest_ReturnsTheNewestTimestamp()
        {
            var saves = new List<SaveCandidate>
            {
                new SaveCandidate("slot_1", 1000),
                new SaveCandidate("slot_2", 3000),
                new SaveCandidate("slot_3", 2000),
            };

            Assert.That(NewestSaveRules.PickNewest(saves), Is.EqualTo("slot_2"));
        }

        [Test]
        public void PickNewest_SkipsAnEntryWithNoId()
        {
            var saves = new List<SaveCandidate>
            {
                new SaveCandidate(null, 9000),
                new SaveCandidate(string.Empty, 8000),
                new SaveCandidate("slot_1", 1000),
            };

            Assert.That(NewestSaveRules.PickNewest(saves), Is.EqualTo("slot_1"),
                "Handing an empty id to GameBootData.SetPendingLoad would queue a load of nothing and " +
                "reload the scene into the same dead world.");
        }

        [Test]
        public void PickNewest_WithNoLoadableCandidate_IsNull()
        {
            Assert.That(NewestSaveRules.PickNewest(new List<SaveCandidate>()), Is.Null);
            Assert.That(NewestSaveRules.PickNewest(null), Is.Null);
            Assert.That(NewestSaveRules.PickNewest(new List<SaveCandidate> { new SaveCandidate(null, 1) }),
                Is.Null);
        }

        [Test]
        public void PickNewest_OnATie_KeepsTheFirstSupplied()
        {
            var saves = new List<SaveCandidate>
            {
                new SaveCandidate("slot_1", 5000),
                new SaveCandidate("slot_2", 5000),
            };

            Assert.That(NewestSaveRules.PickNewest(saves), Is.EqualTo("slot_1"),
                "Strictly-greater keeps the FIRST on a tie, so a manager that already sorted " +
                "newest-first wins its own tie and an unsorted list still has a deterministic answer.");
        }

        // ── Res.lpName ────────────────────────────────────────────────────────

        [Test]
        public void SubstituteName_ReplacesEveryOccurrence()
        {
            string text = EndgameRules.SubstituteName("@lp and @lp again", "Littlepip");

            Assert.That(text, Is.EqualTo("Littlepip and Littlepip again"),
                "`param1.replace(/@lp/g, ...)` is global (Res.as:337-340) — and the good ending alone " +
                "uses @lp eleven times, so a first-only substitution would print the token.");
        }

        [Test]
        public void SubstituteName_WithNoName_RemovesTheToken()
        {
            Assert.That(EndgameRules.SubstituteName("and @lp might never admit this", null),
                Is.EqualTo("and  might never admit this"),
                "Unlike ReplicRules.TryResolveText, this rule substitutes an empty name as nothing — " +
                "two rules for two different texts, not two implementations of one.");
        }

        [Test]
        public void SubstituteName_OnEmptyText_IsEmpty()
        {
            Assert.That(EndgameRules.SubstituteName(null, "Littlepip"), Is.EqualTo(string.Empty));
            Assert.That(EndgameRules.SubstituteName(string.Empty, "Littlepip"), Is.EqualTo(string.Empty));
        }

        [Test]
        public void HardcoreDeathTextKey_SplitsOnTheDisintegrationCause()
        {
            Assert.That(EndgameRules.HardcoreDeathTextKey(DeathCause.Health),
                Is.EqualTo("hardDie"));
            Assert.That(EndgameRules.HardcoreDeathTextKey(DeathCause.Disintegrated),
                Is.EqualTo("hardDie2"));
        }

        [Test]
        public void DeathCauseNumbersAreTheOracles()
        {
            Assert.That((int)DeathCause.Health, Is.EqualTo(0));
            Assert.That((int)DeathCause.Disintegrated, Is.EqualTo(10),
                "`die(param1)` branches on `param1 >= 10` for sost = 3, which is a different respawn " +
                "destination, not a flavour difference.");
        }
    }
}
