using System;
using MoonSharp.Interpreter;
using NUnit.Framework;
using PFE.Core.Rng;
using PFE.Core.Scripting;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Tests.Scripting
{
    [TestFixture]
    public sealed class DeveloperConsoleTests
    {
        private IRngService _rngService;
        private MoonSharpScriptEngine _engine;
        private DeveloperConsoleService _console;
        private LandMap _landMap;
        private bool _fogDisabled;
        private bool _fogRevealed;

        [SetUp]
        public void SetUp()
        {
            _rngService = new PcgRngService(0x12345678UL);
            _engine = new MoonSharpScriptEngine(_rngService);

            _landMap = new LandMap();
            _landMap.Initialize(new Vector3Int(-10, -10, 0), new Vector3Int(10, 10, 1));

            // Add 3 sample rooms
            for (int i = 0; i < 3; i++)
            {
                var room = new RoomInstance
                {
                    id = $"room_{i}",
                    landPosition = new Vector3Int(i, 0, 0),
                    isVisited = false
                };
                _landMap.AddRoom(room, room.landPosition);
            }

            _fogDisabled = false;
            _fogRevealed = false;

            _console = new DeveloperConsoleService(_engine, _landMap);
            _console.SetDependencies(
                _engine,
                _landMap,
                setFogDisabledAction: disabled => _fogDisabled = disabled,
                revealFogAction: () => _fogRevealed = true,
                isFogDisabledFunc: () => _fogDisabled);
        }

        [TearDown]
        public void TearDown()
        {
            _engine?.Dispose();
        }

        [Test]
        public void ExecuteInput_MapCommand_RevealsAllLandMapRooms()
        {
            // Verify initially unvisited
            foreach (var r in _landMap.GetAllRooms())
            {
                Assert.That(r.isVisited, Is.False);
            }
            Assert.That(_landMap.DrawAllMap, Is.False);

            string result = _console.ExecuteInput("map");

            Assert.That(result, Does.Contain("Revealed 3 rooms"));
            Assert.That(_landMap.DrawAllMap, Is.True);
            foreach (var r in _landMap.GetAllRooms())
            {
                Assert.That(r.isVisited, Is.True);
            }
            Assert.That(_fogDisabled, Is.True);
            Assert.That(_fogRevealed, Is.True);
        }

        [Test]
        public void ExecuteInput_FogToggle_TogglesFogState()
        {
            Assert.That(_fogDisabled, Is.False);

            // Toggle 1: should disable fog (reveal)
            string r1 = _console.ExecuteInput("fog");
            Assert.That(_fogDisabled, Is.True);
            Assert.That(r1, Does.Contain("DISABLED (revealed)"));

            // Toggle 2: should re-enable fog
            string r2 = _console.ExecuteInput("fog");
            Assert.That(_fogDisabled, Is.False);
            Assert.That(r2, Does.Contain("ENABLED"));
        }

        [Test]
        public void ExecuteInput_FogExplicitCommands_SetState()
        {
            _console.ExecuteInput("fog off");
            Assert.That(_fogDisabled, Is.True);

            _console.ExecuteInput("fog on");
            Assert.That(_fogDisabled, Is.False);
        }

        [Test]
        public void ExecuteInput_HelpCommand_ReturnsHelpMenu()
        {
            string help = _console.ExecuteInput("help");
            Assert.That(help, Does.Contain("map"));
            Assert.That(help, Does.Contain("fog"));
            Assert.That(help, Does.Contain("clear"));
        }

        [Test]
        public void ExecuteInput_HelpCommand_ListsSaveVerbs()
        {
            string help = _console.ExecuteInput("help");
            Assert.That(help, Does.Contain("save"));
            Assert.That(help, Does.Contain("load"));
        }

        [Test]
        public void ExecuteInput_UiVerb_IsDispatchedToUiCommandsNotLua()
        {
            // Same shape as the save-verb test below: the assertion is about the ROUTE, not the value.
            // `ui` with no argument is status — never a toggle — and its reply is a [ui] line whether or
            // not the settings asset is present, so this cannot fail for an environmental reason.
            //
            // The null settings source is the command object's test seam: going through the real
            // DebugOverlays.Settings would be a Resources.Load (an ECall the offline runner cannot
            // execute), and it would read the project's actual settings asset. Injecting null exercises
            // the same dispatch and the same "no settings" reply, without either.
            _console.SetCommandObjects(null, null, uiCommands: new DevConsoleUiCommands(() => null));

            string status = _console.ExecuteInput("ui");
            Assert.That(status, Does.StartWith("[ui]"));

            // A bare `ui buttons` is status too.
            string buttons = _console.ExecuteInput("ui buttons");
            Assert.That(buttons, Does.StartWith("[ui]"));

            // A bad state is named, not silently treated as status — otherwise `ui buttons of` would
            // report "on" and read as a command that did nothing.
            string bad = _console.ExecuteInput("ui buttons maybe");
            Assert.That(bad, Does.Contain("Unknown ui state"));
        }

        [Test]
        public void ExecuteInput_SaveVerb_IsDispatchedToSaveCommandsNotLua()
        {
            // A bare (unwired) command object: every dependency is null, so Save() returns its
            // "GameManager not available" line. That the reply is a [save] message at all is the
            // assertion - an unregistered verb would fall through to Lua and come back as "nil".
            _console.SetCommandObjects(null, null, new DevConsoleSaveCommands());

            string save = _console.ExecuteInput("save");
            Assert.That(save, Does.StartWith("[save]"));

            string status = _console.ExecuteInput("saves");
            Assert.That(status, Does.StartWith("[save]"));

            // 'load' on an unwired object must report the missing GameManager, not a load failure.
            string load = _console.ExecuteInput("load");
            Assert.That(load, Does.StartWith("[save]"));
        }

        [Test]
        public void ExecuteInput_SaveVerb_WithoutCommandObjects_FallsThroughToLua()
        {
            // The console can be opened long before the container is wired, so an unregistered
            // save verb must degrade to Lua evaluation rather than throwing. The assertion is
            // deliberately about the *absence* of a save-command reply: whether the Lua fallback
            // yields nil or a Lua error is not this test's business.
            Assert.That(_console.ExecuteInput("save"), Does.Not.StartWith("[save]"));
        }

        [Test]
        public void PlayerArmourCommands_WithoutWiring_DegradeToMessagesNotExceptions()
        {
            // The controller's own doc comment promises this: a console opened while the container is
            // only half-built answers "that command is unavailable" rather than throwing from the tool
            // you opened to debug the problem. Armour is the case that matters most right now, because
            // nothing in production wires any of it yet — so this is the state a tester will actually hit.
            //
            // A bare command object: every dependency is null, and there is no PlayerController in the
            // scene, so the provider's FindFirstObjectByType fallback returns null too.
            _console.SetCommandObjects(new DevConsolePlayerCommands(), null, null);

            Assert.That(_console.ExecuteInput("return player:ArmourIds()"),
                Does.Contain("No GameDatabase"), "The lookup must report the missing database, not throw.");

            Assert.That(_console.ExecuteInput("return player:EquipArmour('metal')"),
                Does.Contain("No player in scene"));

            Assert.That(_console.ExecuteInput("return player:UnequipArmour()"),
                Does.Contain("No player in scene"));

            Assert.That(_console.ExecuteInput("return player:WearArmour(50)"),
                Does.Contain("No player in scene"));

            Assert.That(_console.ExecuteInput("return player:Armour()"),
                Does.Contain("No player in scene"));
        }

        [Test]
        public void ExecuteInput_LuaCode_EvaluatesCorrectly()
        {
            string result = _console.ExecuteInput("return 33 * 3");
            Assert.That(result, Is.EqualTo("99"));
        }

        [Test]
        public void LuaStandardLibrary_PfeRevealMapAndToggleFog_Works()
        {
            // Call pfe.reveal_map() from Lua
            DynValue result = _engine.ExecuteString("return pfe.reveal_map()");
            Assert.That(result.String, Does.Contain("Revealed 3 rooms"));
            Assert.That(_landMap.DrawAllMap, Is.True);
            Assert.That(_fogDisabled, Is.True);

            // Call pfe.toggle_fog() from Lua - since fog was disabled (revealed) by reveal_map, toggling re-enables it
            DynValue fogResult = _engine.ExecuteString("return pfe.toggle_fog()");
            Assert.That(fogResult.String, Does.Contain("Fog of war"));
            Assert.That(_fogDisabled, Is.False);

            // Toggling again disables fog (reveals)
            _engine.ExecuteString("return pfe.toggle_fog()");
            Assert.That(_fogDisabled, Is.True);
        }

        // ── Command recall (the Up/Down list) ────────────────────────────────────
        //
        // The view half of recall is IMGUI (arrow keys in DeveloperConsoleController) and cannot be
        // reached from a fixture; the DATA half can, and it is where the two non-obvious rules live:
        // consecutive duplicates collapse, and the list is capped. `CommandHistory` had no reader at
        // all before recall, so nothing would have noticed it growing for the life of the process.

        [Test]
        public void CommandHistory_RecordsEachSubmittedLineInOrder()
        {
            _console.ExecuteInput("help");
            _console.ExecuteInput("fog off");

            Assert.That(_console.CommandHistory, Is.EqualTo(new[] { "help", "fog off" }));
        }

        [Test]
        public void CommandHistory_IsNotTheLog()
        {
            _console.ExecuteInput("return 2 + 2");

            // The log interleaves the echo and the reply; recall must hold only what was typed.
            Assert.That(_console.History.Count, Is.GreaterThan(_console.CommandHistory.Count));
            Assert.That(_console.CommandHistory, Is.EqualTo(new[] { "return 2 + 2" }));
        }

        [Test]
        public void CommandHistory_CollapsesConsecutiveDuplicates()
        {
            _console.ExecuteInput("help");
            _console.ExecuteInput("help");
            _console.ExecuteInput("fog");
            _console.ExecuteInput("help");

            Assert.That(_console.CommandHistory, Is.EqualTo(new[] { "help", "fog", "help" }),
                "Up must reach the command BEFORE a repeated one in a single press — that is the " +
                "whole reason the duplicate is dropped");
        }

        [Test]
        public void CommandHistory_KeepsOnlyTheLastHundredLines()
        {
            // 100 is MaxHistory, shared with the log. Pinned deliberately: raising one cap for the
            // log silently raises the other, and this is the assertion that says so.
            for (int i = 0; i < 130; i++)
            {
                _console.ExecuteInput($"return {i}");
            }

            Assert.That(_console.CommandHistory.Count, Is.EqualTo(100));
            Assert.That(_console.CommandHistory[0], Is.EqualTo("return 30"),
                "the oldest lines are trimmed from the front, so recall walks the most recent 100");
            Assert.That(_console.CommandHistory[99], Is.EqualTo("return 129"));
        }

        [Test]
        public void ClearHistory_ClearsTheLogButKeepsRecall()
        {
            _console.ExecuteInput("help");
            _console.ExecuteInput("clear");

            Assert.That(_console.History, Is.Empty, "'clear' is 'wipe the screen'");
            Assert.That(_console.CommandHistory, Is.EqualTo(new[] { "help", "clear" }),
                "a shell that forgot its recall on `cls` would make Up do nothing right after the " +
                "moment the last command is most wanted");
        }
    }

    /// <summary>
    /// The Up/Down walk itself. Split from the console fixture because it needs no service, no Lua
    /// engine and no scene — which is the point: the four rules that are easy to get wrong (draft
    /// stash, draft restore, stop-don't-wrap, leave-on-edit) are all reachable from here.
    /// </summary>
    [TestFixture]
    public sealed class CommandRecallCursorTests
    {
        private static readonly string[] History = { "first", "second", "third" };

        [Test]
        public void Older_ReturnsTheNewestCommandFirst()
        {
            var cursor = new CommandRecallCursor();

            Assert.That(cursor.Older(History, "draft"), Is.EqualTo("third"));
            Assert.That(cursor.Older(History, "third"), Is.EqualTo("second"));
            Assert.That(cursor.Older(History, "second"), Is.EqualTo("first"));
            Assert.That(cursor.IsWalking, Is.True);
        }

        [Test]
        public void Older_StashesTheDraftAndNewerRestoresIt()
        {
            var cursor = new CommandRecallCursor();

            // One Up lands on the NEWEST entry, so a Down from there is already "back to the draft".
            // Walk two steps in first, or this asserts nothing about walking down the list.
            cursor.Older(History, "prof du");
            Assert.That(cursor.Older(History, "third"), Is.EqualTo("second"));

            Assert.That(cursor.Newer(History), Is.EqualTo("third"));

            // Past the newest is the draft, not a repeat of the newest — otherwise Down, Down
            // silently re-submits the last command.
            Assert.That(cursor.Newer(History), Is.EqualTo("prof du"));
            Assert.That(cursor.IsWalking, Is.False, "walking past the newest ends the walk");
        }

        [Test]
        public void Older_AtTheOldestEntryStopsInsteadOfWrapping()
        {
            var cursor = new CommandRecallCursor();
            cursor.Older(History, "");
            cursor.Older(History, "");
            Assert.That(cursor.Older(History, ""), Is.EqualTo("first"));

            Assert.That(cursor.Older(History, ""), Is.Null,
                "a wrap here is indistinguishable from 'Up skipped the whole list'");
            Assert.That(cursor.Older(History, ""), Is.Null, "and it keeps stopping");
        }

        [Test]
        public void Newer_WithoutWalkingDoesNothing()
        {
            var cursor = new CommandRecallCursor();

            Assert.That(cursor.Newer(History), Is.Null,
                "Down in a fresh buffer must not recall anything");
            Assert.That(cursor.IsWalking, Is.False);
        }

        [Test]
        public void Older_WithEmptyHistoryDoesNothing()
        {
            var cursor = new CommandRecallCursor();

            Assert.That(cursor.Older(new string[0], "draft"), Is.Null);
            Assert.That(cursor.Older(null, "draft"), Is.Null);
            Assert.That(cursor.IsWalking, Is.False);
        }

        [Test]
        public void WasEdited_TellsTheUsersTypingFromTheRecallItself()
        {
            var cursor = new CommandRecallCursor();
            string recalled = cursor.Older(History, "");

            // The text field handing back exactly what recall put in is not an edit.
            Assert.That(cursor.WasEdited(recalled), Is.False);

            // One character added is.
            Assert.That(cursor.WasEdited(recalled + "x"), Is.True);
        }

        [Test]
        public void Reset_EndsTheWalkAndForgetsTheDraft()
        {
            var cursor = new CommandRecallCursor();
            cursor.Older(History, "draft");
            cursor.Reset();

            Assert.That(cursor.IsWalking, Is.False);
            Assert.That(cursor.Older(History, "new draft"), Is.EqualTo("third"),
                "a fresh walk stashes the CURRENT buffer, not the stale draft");

            Assert.That(cursor.Newer(History), Is.EqualTo("new draft"),
                "and Down restores that buffer, not the one from before the reset");
        }
    }
}
