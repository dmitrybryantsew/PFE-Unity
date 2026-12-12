using System.Collections.Generic;
using NUnit.Framework;
using PFE.Core.Endgame;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;

namespace PFE.Tests.EditMode.Systems.Map.Scripting
{
    /// <summary>
    /// Pins the two script commands that end the game — <c>endgame</c> and <c>gameover</c> — from the
    /// vocabulary down to the hub that the overlay listens on.
    ///
    /// <para><b>What was wrong before this existed.</b> Both commands sat in
    /// <see cref="ScriptVocabulary.ReportedCommands"/>, so an authored <c>&lt;s act="gameover"/&gt;</c>
    /// logged "no ported consumer" and nothing happened. The oracle routes them to
    /// <c>World.w.endgame()</c> and <c>World.w.endgame(1)</c> (<c>Script.as:536-554</c>) — two different
    /// screens off one function — and both are what the death sequence itself runs
    /// (<c>World.ggDieStep</c> at <c>t_die == 150</c>, <c>World.as:1193-1196</c>). So a reported
    /// <c>gameover</c> was not a missing nicety: it was the reason an alicorn death went black and stayed
    /// black.</para>
    ///
    /// <para><b><c>scene</c> deliberately stays reported.</b> <c>World.showScene</c> plays one of five
    /// <c>visualScene</c> timelines that have never been exported from the SWF, so claiming to handle it
    /// would be a lie of a different kind. <c>IEndgameScenePlayer</c> is the seam they plug into; until
    /// then the command says so in the log.</para>
    /// </summary>
    [TestFixture]
    public class ScriptEndingCommandTests
    {
        private sealed class RecordingSink : IGameOverFlowSink
        {
            public int DeathCalls;
            public int GameOverCalls;
            public int EndgameCalls;
            public DeathContext LastDeath;

            public void OnDeath(in DeathContext context)
            {
                DeathCalls++;
                LastDeath = context;
            }

            public void OnGameOverCommand() => GameOverCalls++;

            public void OnEndgameCommand() => EndgameCalls++;
        }

        private static RoomInstance DummyRoom() => new RoomInstance { id = "room_0_0", width = 16, height = 12 };

        private static MapObjectScriptActionData Action(string act) =>
            new MapObjectScriptActionData
            {
                act = act,
                val = string.Empty,
                t = "0",
                n = "-1",
                opt1 = "0",
                opt2 = "0",
                targ = string.Empty,
            };

        private static MapObjectScriptData Script(params string[] acts)
        {
            var actions = new List<MapObjectScriptActionData>(acts.Length);
            foreach (string act in acts) actions.Add(Action(act));
            return new MapObjectScriptData { actions = actions };
        }

        [SetUp]
        public void SetUp() => GameOverFlow.Reset();

        [TearDown]
        public void TearDown() => GameOverFlow.Reset();

        // ── The vocabulary ────────────────────────────────────────────────────

        [Test]
        public void EndgameAndGameover_AreHandled_AndNoLongerReported()
        {
            foreach (string command in new[] { "endgame", "gameover" })
            {
                Assert.That(ScriptVocabulary.IsHandled(command), Is.True, $"`{command}` must be executed.");
                Assert.That(ScriptVocabulary.IsReported(command), Is.False,
                    $"`{command}` must not still be in ReportedCommands — a command in both lists is " +
                    "never executed, because the dispatch switch is checked first.");
                Assert.That(ScriptVocabulary.IsOracleCommand(command), Is.True);
            }
        }

        [Test]
        public void Scene_IsStillReported_AndNotHandled()
        {
            Assert.That(ScriptVocabulary.IsReported("scene"), Is.True);
            Assert.That(ScriptVocabulary.IsHandled("scene"), Is.False,
                "World.showScene needs the five visualScene timelines, none of which is exported yet.");
        }

        [Test]
        public void EveryOracleCommand_IsHandledOrReported()
        {
            var missing = new List<string>();
            foreach (string command in ScriptVocabulary.OracleCommands)
            {
                if (!ScriptVocabulary.IsHandled(command) && !ScriptVocabulary.IsReported(command))
                {
                    missing.Add(command);
                }
            }

            Assert.That(missing, Is.Empty,
                "Every command Script.com branches on must be either executed or reported by name — " +
                "silently dropping one is indistinguishable from executing it and changing nothing.");
        }

        [Test]
        public void NoCommand_IsBothHandledAndReported()
        {
            var both = new List<string>();
            foreach (string command in ScriptVocabulary.OracleCommands)
            {
                if (ScriptVocabulary.IsHandled(command) && ScriptVocabulary.IsReported(command)) both.Add(command);
            }

            Assert.That(both, Is.Empty,
                "A command in both lists is reported and never run — the dispatch switch wins, so the " +
                "HandledCommands entry is a lie.");
        }

        // ── The dispatch ──────────────────────────────────────────────────────

        [Test]
        public void GameOver_Command_RequestsTheGameOverScreen()
        {
            var sink = new RecordingSink();
            GameOverFlow.Current = sink;

            var reported = new List<string>();
            var runner = new ScriptRunner(report: reported.Add);
            runner.Run(DummyRoom(), Script("gameover"));

            Assert.That(sink.GameOverCalls, Is.EqualTo(1));
            Assert.That(sink.EndgameCalls, Is.EqualTo(0), "`gameover` is `endgame(1)`, not `endgame()`.");
            Assert.That(GameOverFlow.LastRequest, Is.EqualTo(GameOverRequest.GameOver));
            Assert.That(reported, Is.Empty, "A handled command must not also report itself as unported.");
        }

        [Test]
        public void Endgame_Command_RequestsTheEndgameScreen()
        {
            var sink = new RecordingSink();
            GameOverFlow.Current = sink;

            var reported = new List<string>();
            var runner = new ScriptRunner(report: reported.Add);
            runner.Run(DummyRoom(), Script("endgame"));

            Assert.That(sink.EndgameCalls, Is.EqualTo(1));
            Assert.That(sink.GameOverCalls, Is.EqualTo(0));
            Assert.That(GameOverFlow.LastRequest, Is.EqualTo(GameOverRequest.Endgame));
            Assert.That(reported, Is.Empty);
        }

        [Test]
        public void Scene_Command_IsReportedByName_AndReachesNoSink()
        {
            var sink = new RecordingSink();
            GameOverFlow.Current = sink;

            var reported = new List<string>();
            var runner = new ScriptRunner(report: reported.Add);
            runner.Run(DummyRoom(), Script("scene"));

            Assert.That(sink.GameOverCalls + sink.EndgameCalls + sink.DeathCalls, Is.EqualTo(0));
            Assert.That(GameOverFlow.LastRequest, Is.EqualTo(GameOverRequest.None));
            Assert.That(reported.Count, Is.EqualTo(1));
            Assert.That(reported[0], Does.Contain("`scene`"));
        }

        // ── The hub itself ────────────────────────────────────────────────────

        [Test]
        public void RequestGameOver_WithNoSink_IsRecordedButNotDelivered()
        {
            Assert.That(GameOverFlow.HasSink, Is.False);

            Assert.That(GameOverFlow.RequestGameOver(), Is.False,
                "A headless run has no overlay; the false is what lets the caller say so exactly once.");
            Assert.That(GameOverFlow.LastRequest, Is.EqualTo(GameOverRequest.GameOver),
                "\"the player died and nothing happened\" must not look like \"the player never died\".");
            Assert.That(GameOverFlow.RequestCount, Is.EqualTo(1));
        }

        [Test]
        public void RequestDeath_CarriesTheContextToTheSink()
        {
            var sink = new RecordingSink();
            GameOverFlow.Current = sink;

            var context = new DeathContext(false, false, DeathCause.Disintegrated, 12, 70, false);
            Assert.That(GameOverFlow.RequestDeath(context), Is.True);

            Assert.That(sink.DeathCalls, Is.EqualTo(1));
            Assert.That(sink.LastDeath.Cause, Is.EqualTo(DeathCause.Disintegrated));
            Assert.That(sink.LastDeath.Reputation, Is.EqualTo(12));
            Assert.That(GameOverFlow.LastDeathContext.Cause, Is.EqualTo(DeathCause.Disintegrated));
        }

        [Test]
        public void Reset_ClearsTheSinkAndTheCounters()
        {
            GameOverFlow.Current = new RecordingSink();
            GameOverFlow.RequestEndgame();

            GameOverFlow.Reset();

            Assert.That(GameOverFlow.HasSink, Is.False,
                "A static that survived a test would hand the next one a sink it never registered.");
            Assert.That(GameOverFlow.LastRequest, Is.EqualTo(GameOverRequest.None));
            Assert.That(GameOverFlow.RequestCount, Is.EqualTo(0));
        }
    }
}
