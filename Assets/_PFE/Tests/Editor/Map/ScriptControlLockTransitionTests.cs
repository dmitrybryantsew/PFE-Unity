using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Verifies that cutscene script locks (<see cref="PlayerScriptControlLock"/>, open dialogue,
    /// blackout/HUD overlay) are never stranded when a room or land changes mid-script.
    ///
    /// <para><b>The bug this pins closed.</b> A room script like <c>rblStory</c> (<c>control off</c> →
    /// blocking <c>dialog</c> → <c>control on</c>) or <c>beginBeg</c> (<c>black 1</c> → <c>gui off</c>
    /// → <c>control off</c> → 12 s of timed beats → <c>control on</c>) locks the scene-level
    /// <c>PlayerScriptControlLock</c>. When a land transition (<c>MapBridge.PerformLandTransition</c>),
    /// console/mod room teleport (<c>DevConsolePlayerCommands.TeleportToRoom</c>), save load
    /// (<c>RoomTransitionManager.ApplyRestoredRoom</c>), or room teardown (<c>ClearVisuals</c>) swaps
    /// the room before the script reaches <c>control on</c>, nothing ever released the lock — leaving
    /// the player permanently unable to move and permanently invulnerable in the new room/land.</para>
    ///
    /// <para>All behavioural tests below use pure C# collaborators with no Unity ECalls, so every test
    /// executes both in Unity EditMode and in the offline test harness.</para>
    /// </summary>
    [TestFixture]
    public sealed class ScriptControlLockTransitionTests
    {
        private sealed class RecordingPresentationHost : IScriptPresentationHost
        {
            public bool ControlEnabled = true;
            public bool GuiVisible = true;
            public float BlackAlpha;
            public float BlackFadeRate;
            public bool DialogueVisible;

            public int SetControlCalls;
            public int HideDialogueCalls;
            public int SetGuiCalls;
            public int SetBlackCalls;

            public void ShowMessage(string messKey, bool down, bool push) { }

            public bool ShowDialogue(string dialogueId, int lineIndex, bool down, bool wait)
            {
                if (string.IsNullOrEmpty(dialogueId) || lineIndex > 0) return false;
                DialogueVisible = true;
                return true;
            }

            public void ShowRawDialogue(string text, int mod, bool push, bool wait)
            {
                if (!string.IsNullOrEmpty(text)) DialogueVisible = true;
            }

            public void HideDialogue()
            {
                DialogueVisible = false;
                HideDialogueCalls++;
            }

            public void SetControlEnabled(bool enabled)
            {
                ControlEnabled = enabled;
                SetControlCalls++;
            }

            public void SetGuiEnabled(bool enabled)
            {
                GuiVisible = enabled;
                SetGuiCalls++;
            }

            public void SetBlack(float alpha)
            {
                BlackAlpha = alpha;
                BlackFadeRate = 0f;
                SetBlackCalls++;
            }

            public void SetBlackFade(float rate)
            {
                BlackFadeRate = rate;
            }

            public void PlayPlayerAnimation(string animation, bool flag) { }
            public void TurnPlayer(bool faceRight) { }
            public void PlayMusic(string trackId, int loops) { }
            public void ClearCameraIntro() { }
            public void OpenPipPage(string page, string subPage) { }

            public void ShowLandLevel(string landId)
            {
                if (!string.IsNullOrEmpty(landId)) DialogueVisible = true;
            }
        }

        private sealed class FakeInputProbe : IScriptInputProbe
        {
            public bool ActionKeyPressed { get; set; }
            public bool AdvancePressed { get; set; }

            public void ClearPresses()
            {
                ActionKeyPressed = false;
                AdvancePressed = false;
            }
        }

        private static RoomInstance DummyRoom(string id = "room_0_0") => new RoomInstance
        {
            id = id,
            width = 16,
            height = 12,
        };

        private static MapObjectScriptActionData Action(string act, string val = "", string t = "0", string n = "-1") =>
            new MapObjectScriptActionData
            {
                act = act,
                val = val,
                t = t,
                n = n,
                opt1 = "0",
                opt2 = "0",
                targ = string.Empty,
            };

        // ── Behavioural tests: ScriptRunner.Abort ────────────────────────────────────────────────

        [Test]
        public void ScriptRunner_Abort_MidTimedCutscene_ReleasesControlLockDialogueAndBlackout()
        {
            var presentation = new RecordingPresentationHost();
            var runner = new ScriptRunner(presentation: presentation, report: _ => { });
            var room = DummyRoom("begin_0_0");

            // Mirrors `beginBeg.asset`: black 1 -> gui off -> control off -> timed pause -> control on.
            var script = new MapObjectScriptData
            {
                actions = new List<MapObjectScriptActionData>
                {
                    Action("black", "1"),
                    Action("gui off"),
                    Action("control off", t: "2"),
                    Action("control on"),
                },
            };

            runner.Run(room, script); // action 0: black 1 (t=0)
            runner.SimTick();         // action 1: gui off (t=0)
            runner.SimTick();         // action 2: control off (t=2s = 60 ticks)

            Assert.That(runner.RunningCount, Is.EqualTo(1));
            Assert.That(runner.HoldsControlLock, Is.True);
            Assert.That(presentation.ControlEnabled, Is.False);
            Assert.That(presentation.BlackAlpha, Is.EqualTo(1f));

            runner.Abort();

            Assert.That(runner.RunningCount, Is.EqualTo(0), "Aborted runner must stop all scripts.");
            Assert.That(runner.HoldsControlLock, Is.False);
            Assert.That(presentation.ControlEnabled, Is.True, "Abort must release the cutscene control lock.");
            Assert.That(presentation.BlackAlpha, Is.EqualTo(0f), "Abort mid-blackout must clear the black screen.");
            Assert.That(presentation.DialogueVisible, Is.False);
        }

        [Test]
        public void ScriptRunner_Abort_MidBlockingDialog_ReleasesControlLockAndHidesDialogue()
        {
            var presentation = new RecordingPresentationHost();
            var input = new FakeInputProbe();
            var runner = new ScriptRunner(presentation: presentation, input: input, report: _ => { });
            var room = DummyRoom("rbl_0_0");

            // Mirrors `rblStory.asset`: control off -> blocking dialog -> control on.
            var script = new MapObjectScriptData
            {
                actions = new List<MapObjectScriptActionData>
                {
                    Action("control off"),
                    Action("dialog", "storyDial1"),
                    Action("control on"),
                },
            };

            runner.Run(room, script); // action 0: control off
            runner.SimTick();         // action 1: dialog storyDial1 (blocks waiting for keypress)
            runner.SimTick();         // still blocked

            Assert.That(runner.RunningCount, Is.EqualTo(1));
            Assert.That(presentation.ControlEnabled, Is.False);
            Assert.That(presentation.DialogueVisible, Is.True);

            runner.Abort();

            Assert.That(runner.RunningCount, Is.EqualTo(0));
            Assert.That(presentation.ControlEnabled, Is.True, "Aborting a blocked dialog must unlock control.");
            Assert.That(presentation.DialogueVisible, Is.False, "Aborting a blocked dialog must hide the window.");
        }

        [Test]
        public void ScriptRunner_Abort_AfterNormalCompletion_IsNoOpAndPreservesGuiOff()
        {
            var presentation = new RecordingPresentationHost();
            var runner = new ScriptRunner(presentation: presentation, report: _ => { });
            var room = DummyRoom("begin_0_0");

            // Mirrors `beginBeg` completing normally: gui off stays off across rooms in `begin` until `beginMtn`.
            var script = new MapObjectScriptData
            {
                actions = new List<MapObjectScriptActionData>
                {
                    Action("gui off"),
                    Action("control off", t: "0.05"),
                    Action("control on"),
                },
            };

            runner.Run(room, script);
            for (int i = 0; i < 10 && runner.RunningCount > 0; i++)
            {
                runner.SimTick();
            }

            Assert.That(runner.RunningCount, Is.EqualTo(0));
            Assert.That(runner.HoldsControlLock, Is.False);
            Assert.That(presentation.ControlEnabled, Is.True);
            Assert.That(presentation.GuiVisible, Is.False);

            int controlBefore = presentation.SetControlCalls;
            int hideBefore = presentation.HideDialogueCalls;
            int guiBefore = presentation.SetGuiCalls;
            int blackBefore = presentation.SetBlackCalls;

            runner.Abort();

            Assert.That(presentation.SetControlCalls, Is.EqualTo(controlBefore));
            Assert.That(presentation.HideDialogueCalls, Is.EqualTo(hideBefore));
            Assert.That(presentation.SetGuiCalls, Is.EqualTo(guiBefore));
            Assert.That(presentation.SetBlackCalls, Is.EqualTo(blackBefore));
            Assert.That(presentation.GuiVisible, Is.False, "Completed runner teardown must preserve intentional gui off.");
        }

        [Test]
        public void ScriptRunner_Abort_AfterSynchronousControlOff_ReleasesLock()
        {
            var presentation = new RecordingPresentationHost();
            var runner = new ScriptRunner(presentation: presentation, report: _ => { });
            var room = DummyRoom();

            var script = new MapObjectScriptData
            {
                actions = new List<MapObjectScriptActionData> { Action("control off") },
            };

            runner.Run(room, script);

            Assert.That(runner.RunningCount, Is.EqualTo(0));
            Assert.That(runner.HoldsControlLock, Is.True);
            Assert.That(presentation.ControlEnabled, Is.False);

            runner.Abort();

            Assert.That(runner.HoldsControlLock, Is.False);
            Assert.That(presentation.ControlEnabled, Is.True);
        }

        // ── Behavioural tests: ScriptSystem & AreaTriggerSystem ──────────────────────────────────

        [Test]
        public void ScriptSystem_AbortAllRunners_LandTransition_ClearsRunnersAndResetsOverlayAndLock()
        {
            var presentation = new RecordingPresentationHost();
            var system = new ScriptSystem(null, presentation, null, null, _ => { });
            system.Initialize();
            try
            {
                var room = DummyRoom("begin_0_0");
                ScriptRunner roomRunner = system.CreateRunner(null);
                ScriptRunner npcRunner = system.CreateRunner(null);
                system.Register(roomRunner);
                system.Register(npcRunner);

                roomRunner.Run(room, new MapObjectScriptData
                {
                    actions = new List<MapObjectScriptActionData>
                    {
                        Action("black", "1"),
                        Action("gui off"),
                        Action("control off", t: "5"),
                        Action("control on"),
                    },
                });
                system.SimTick(0);
                system.SimTick(1);

                Assert.That(system.RegisteredRunnerCount, Is.EqualTo(2));
                Assert.That(presentation.ControlEnabled, Is.False);
                Assert.That(presentation.GuiVisible, Is.False);
                Assert.That(presentation.BlackAlpha, Is.EqualTo(1f));

                system.AbortAllRunners(resetOverlay: true);

                Assert.That(system.RegisteredRunnerCount, Is.EqualTo(0));
                Assert.That(system.RunningScriptCount, Is.EqualTo(0));
                Assert.That(presentation.ControlEnabled, Is.True, "Land transition must release control lock.");
                Assert.That(presentation.GuiVisible, Is.True, "Land transition must restore HUD bars.");
                Assert.That(presentation.BlackAlpha, Is.EqualTo(0f), "Land transition must clear blackout.");
                Assert.That(presentation.DialogueVisible, Is.False);
            }
            finally
            {
                system.Dispose();
            }
        }

        [Test]
        public void ScriptSystem_AbortAllRunners_RoomRestore_ReleasesLockWithoutResettingGuiOff()
        {
            var presentation = new RecordingPresentationHost();
            var system = new ScriptSystem(null, presentation, null, null, _ => { });
            system.Initialize();
            try
            {
                presentation.SetGuiEnabled(false);
                presentation.SetControlEnabled(false);

                system.AbortAllRunners(resetOverlay: false);

                Assert.That(presentation.ControlEnabled, Is.True, "Room restore must always release control lock.");
                Assert.That(presentation.GuiVisible, Is.False, "Same-land room restore must preserve intentional gui off.");
            }
            finally
            {
                system.Dispose();
            }
        }

        [Test]
        public void ScriptSystem_Dispose_AbortsRemainingRunnersAndReleasesControlLock()
        {
            var presentation = new RecordingPresentationHost();
            var system = new ScriptSystem(null, presentation, null, null, _ => { });
            system.Initialize();

            ScriptRunner runner = system.CreateRunner(null);
            system.Register(runner);
            runner.Run(DummyRoom(), new MapObjectScriptData
            {
                actions = new List<MapObjectScriptActionData>
                {
                    Action("control off", t: "3"),
                    Action("control on"),
                },
            });

            Assert.That(presentation.ControlEnabled, Is.False);

            system.Dispose();

            Assert.That(presentation.ControlEnabled, Is.True);
            Assert.That(runner.RunningCount, Is.EqualTo(0));
        }

        [Test]
        public void AreaTriggerSystem_Dispose_AbortsRunningScriptReleasesControlLockAndUnregisters()
        {
            var presentation = new RecordingPresentationHost();
            var system = new ScriptSystem(null, presentation, null, null, _ => { });
            system.Initialize();
            try
            {
                var triggers = new AreaTriggerSystem(
                    promptPublisher: null,
                    markerPublisher: null,
                    landTransitionPublisher: null,
                    luaBridge: null,
                    landHost: null,
                    campaign: null,
                    scriptSystem: system);
                var room = DummyRoom("rbl_0_0");

                triggers.Runner.Run(room, new MapObjectScriptData
                {
                    actions = new List<MapObjectScriptActionData>
                    {
                        Action("control off", t: "5"),
                        Action("control on"),
                    },
                });

                Assert.That(system.RegisteredRunnerCount, Is.EqualTo(1));
                Assert.That(system.RunningScriptCount, Is.EqualTo(1));
                Assert.That(presentation.ControlEnabled, Is.False);

                triggers.Dispose();

                Assert.That(system.RegisteredRunnerCount, Is.EqualTo(0),
                    "Disposing AreaTriggerSystem must unregister its runner from ScriptSystem.");
                Assert.That(system.RunningScriptCount, Is.EqualTo(0));
                Assert.That(presentation.ControlEnabled, Is.True,
                    "Disposing AreaTriggerSystem mid-cutscene must release PlayerScriptControlLock.");
            }
            finally
            {
                system.Dispose();
            }
        }

        // ── Wiring lints: pin the scene-level teardown hooks ─────────────────────────────────────

        [Test]
        public void WiringLint_RoomVisualController_DisposesAreaTriggerSystemOnEveryTeardownPath()
        {
            string source = SourceLint.ReadStripped("Systems/Map/Rendering/RoomVisualController.cs");

            string clearVisuals = SourceLint.MethodBody(source, "public void ClearVisuals()");
            string destroyBg = SourceLint.MethodBody(source, "private void DestroyBackgroundSim(");
            string onDestroy = SourceLint.MethodBody(source, "private void OnDestroy()");

            Assert.That(clearVisuals, Does.Contain("areaTriggerSystem.Dispose()"),
                "RoomVisualController.ClearVisuals must dispose areaTriggerSystem so a left room's " +
                "ScriptRunner is aborted, unregistered from ScriptSystem, and releases its control lock.");
            Assert.That(destroyBg, Does.Contain("sim.AreaTriggers?.Dispose()"),
                "RoomVisualController.DestroyBackgroundSim must dispose parked background room triggers.");
            Assert.That(onDestroy, Does.Contain("areaTriggerSystem.Dispose()"),
                "RoomVisualController.OnDestroy must dispose areaTriggerSystem.");
        }

        [Test]
        public void WiringLint_MapBridge_RunLandTransition_AbortsRunnersBeforeInitializingNewRoom()
        {
            string source = SourceLint.ReadStripped("Systems/Map/MapBridge.cs");
            string body = SourceLint.MethodBody(source, "private IEnumerator RunLandTransition(");

            int clearAt = body.IndexOf("_presentation.ClearRoom()", StringComparison.Ordinal);
            int abortAt = body.IndexOf("AbortAllRunners(resetOverlay: true)", StringComparison.Ordinal);
            int initAt = body.IndexOf("_presentation.InitializeRoom(", StringComparison.Ordinal);

            Assert.That(clearAt, Is.GreaterThanOrEqualTo(0), "MapBridge.RunLandTransition missing ClearRoom.");
            Assert.That(abortAt, Is.GreaterThanOrEqualTo(0),
                "MapBridge.RunLandTransition must abort all runners and reset cutscene presentation on land change.");
            Assert.That(initAt, Is.GreaterThanOrEqualTo(0), "MapBridge.RunLandTransition missing InitializeRoom.");

            Assert.That(clearAt, Is.LessThan(abortAt),
                "AbortAllRunners must run after ClearRoom tears down the old land's visuals.");
            Assert.That(abortAt, Is.LessThan(initAt),
                "AbortAllRunners must run BEFORE InitializeRoom so the destination land's own opening " +
                "cutscene (e.g. `beginBeg`, `rblStory`) is never cancelled.");
        }

        [Test]
        public void WiringLint_RoomTransitionManager_ReleasesControlLockBeforeInitializingDestinationRoom()
        {
            string source = SourceLint.ReadStripped("Systems/Map/Streaming/RoomTransitionManager.cs");

            string restore = SourceLint.MethodBody(source, "public void ApplyRestoredRoom(");
            int restoreAbortAt = restore.IndexOf("AbortAllRunners(resetOverlay: false)", StringComparison.Ordinal);
            int restoreInitAt = restore.IndexOf("visualController.Initialize(", StringComparison.Ordinal);

            Assert.That(restoreAbortAt, Is.GreaterThanOrEqualTo(0),
                "RoomTransitionManager.ApplyRestoredRoom must abort in-flight scripts and release control lock.");
            Assert.That(restoreInitAt, Is.GreaterThanOrEqualTo(0));
            Assert.That(restoreAbortAt, Is.LessThan(restoreInitAt),
                "ApplyRestoredRoom must release the old room's lock BEFORE initializing the restored room.");

            string perform = SourceLint.MethodBody(source, "private System.Collections.IEnumerator PerformTransition(");
            int performReleaseAt = perform.IndexOf("ReleaseControlAndDialogue()", StringComparison.Ordinal);
            int performInitAt = perform.IndexOf("visualController.Initialize(", StringComparison.Ordinal);

            Assert.That(performReleaseAt, Is.GreaterThanOrEqualTo(0),
                "RoomTransitionManager.PerformTransition must release any lingering local control lock.");
            Assert.That(performInitAt, Is.GreaterThanOrEqualTo(0));
            Assert.That(performReleaseAt, Is.LessThan(performInitAt));
        }

        [Test]
        public void WiringLint_UnitNPCController_AbortsAndUnregistersRunnersOnDestroy()
        {
            string source = SourceLint.ReadStripped("Entities/Units/UnitNPCController.cs");
            string onDestroy = SourceLint.MethodBody(source, "protected override void OnDestroy()");

            Assert.That(onDestroy, Does.Contain("runner?.Abort()"),
                "UnitNPCController.OnDestroy must abort its tracked ScriptRunners.");
            Assert.That(onDestroy, Does.Contain("system?.Unregister(runner)"),
                "UnitNPCController.OnDestroy must unregister its tracked ScriptRunners from ScriptSystem.");
            Assert.That(onDestroy, Does.Contain("base.OnDestroy()"),
                "UnitNPCController.OnDestroy must chain to base.OnDestroy().");
        }
    }
}
