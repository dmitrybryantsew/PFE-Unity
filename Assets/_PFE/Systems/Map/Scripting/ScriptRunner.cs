using System;
using System.Collections.Generic;
using System.Globalization;
using PFE.Core;
using PFE.Core.Endgame;
using PFE.Sim.RPG;
using PFE.Systems.Campaign;
using PFE.Systems.Security;
using UnityEngine;

namespace PFE.Systems.Map.Scripting
{
    /// <summary>
    /// The stepwise script interpreter — a port of <c>fe.serv.Script</c> (<c>Script.as</c>).
    ///
    /// <para><b>What was wrong before this existed.</b> The port ran a script's actions in a synchronous
    /// <c>for</c> loop, so <b>every authored <c>@t</c> delay and every <c>wait</c> was silently ignored</b>
    /// (<c>03_GAP_LEDGER.md</c> §2.1). A cutscene that should take twenty seconds and pause for a keypress
    /// ran instantly, and nothing went red — the commands all executed, just all at once. The
    /// <c>begin</c> land's opening (<c>beginBeg</c>) is thirteen actions with delays of 2/4/2/2/1 seconds;
    /// run synchronously it shows the last message and skips the dialogue entirely.</para>
    ///
    /// <para><b>The timing model, stated exactly.</b> AS3 <c>start()</c> fires <b>action 0
    /// immediately</b> and then sets <c>tcom = acts[0].t</c>; <c>step()</c> decrements <c>tcom</c> and,
    /// when it reaches zero, fires the <b>next</b> action and loads its <c>t</c>
    /// (<c>Script.as:123-197</c>). So an action's <c>@t</c> is the pause <b>after</b> it, not before it.
    /// The port's own field comment claims the opposite ("delay … before this action executes"), which is
    /// one of the reasons nothing consumed it.</para>
    ///
    /// <para><b>Countdown semantics.</b> <c>tcom</c> is loaded with the frame count and decremented on
    /// each subsequent step, so a delay of <c>n</c> frames elapses over <c>n + 1</c> ticks — the tick that
    /// loads it plus <c>n</c> decrements. That is the oracle's behaviour, and it is why <c>@t="10"</c> is
    /// eleven ticks rather than ten. Do not "fix" it.</para>
    ///
    /// <para><b>It names what it does not run.</b> <see cref="ScriptVocabulary.ReportedCommands"/> is the
    /// set of oracle commands with no ported consumer; each is reported <b>once per command name</b>, so a
    /// missing branch is distinguishable from a command that ran and changed nothing. A command that is
    /// neither handled nor an oracle command at all is reported too — that is how the port's invented
    /// <c>exit</c> branch stayed invisible for so long.</para>
    /// </summary>
    public sealed class ScriptRunner
    {
        /// <summary>
        /// The campaign-level host, resolved <b>per call</b> rather than held.
        ///
        /// <para><b>Why a factory and not a reference.</b> A room's trigger system is built while the
        /// world is being assembled, and that can happen before <c>CampaignManager</c> exists — the same
        /// ordering that made <c>AreaTriggerSystem.LandHost</c> a per-call read instead of a constructor
        /// argument. Capturing a null reference here would make <c>upland</c>, <c>trigger</c> and
        /// <c>gotoland</c> no-ops for the whole session while every other command worked, which is the
        /// hardest possible version of this bug to notice.</para>
        /// </summary>
        private readonly Func<ILandScriptHost> _campaign;

        private readonly Func<IScriptQuestHost> _quests;
        private readonly IScriptPresentationHost _presentation;
        private readonly IScriptObjectHost _objects;

        /// <summary>
        /// The unit half of the <c>@targ</c> table, or <c>null</c> when the caller wired none.
        ///
        /// <para><b>Why a second host rather than one widened <see cref="IScriptObjectHost"/>.</b> The
        /// oracle keeps a single <c>land.uidObjs</c> holding objects and units alike
        /// (<c>Script.as:218-236</c>), but the port's two halves have different owners:
        /// <c>AreaTriggerSystem</c> owns the object records and <c>RoomUnitSpawner</c> owns the live
        /// unit controllers. Null is a legitimate state — a fixture that exercises only object verbs
        /// passes none — and it degrades to exactly the pre-change behaviour: a unit <c>@targ</c>
        /// resolves to nothing and is reported as an unmatched uid.</para>
        /// </summary>
        private readonly IUnitCommandHost _units;

        private readonly IScriptPlayerHost _player;
        private readonly IScriptInputProbe _input;
        private readonly IScriptCatalogHost _catalog;
        private readonly Action<string> _report;

        /// <summary>Scripts mid-flight, in the order they started. AS3 keeps the same list on the land
        /// (<c>Script.as:58-61</c>) and steps every entry each frame.</summary>
        private readonly List<RunningScript> _running = new List<RunningScript>();

        /// <summary>Command names already reported as unhandled, so the notice is once per name rather
        /// than once per execution.</summary>
        private readonly HashSet<string> _reportedUnhandled = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Presentation locks this runner acquired and has not yet released. Tracked here so
        /// <see cref="Abort"/> can unwind a cutscene torn down mid-flight (room change, land transition,
        /// teleport, or save load) without stranding the player locked or staring at a stale dialogue
        /// box, while staying a silent no-op when a runner already finished cleanly.
        /// </summary>
        private bool _holdsControlLock;
        private bool _holdsDialogue;
        private bool _holdsBlackout;

        /// <summary>How many scripts are still running. Exposed so a test can watch a script finish.</summary>
        public int RunningCount => _running.Count;

        /// <summary>Whether this runner currently holds the cutscene control lock (<c>control off</c> /
        /// blocking dialogue) without having issued the matching release. For tests and diagnostics.</summary>
        public bool HoldsControlLock => _holdsControlLock;

        /// <summary>The command names reported as unhandled so far — the same set the log carries, so a
        /// fixture can assert it rather than scrape output.</summary>
        public IEnumerable<string> ReportedUnhandled => _reportedUnhandled;

        /// <summary>
        /// Stops every script currently in flight on this runner and releases any cutscene presentation
        /// lock it acquired (<c>control off</c>, open dialogue window, or mid-flight blackout) without
        /// reaching its matching release command.
        ///
        /// <para><b>Safe and quiet when idle.</b> A runner that completed normally already closed its
        /// dialogue and released its control lock, so calling <c>Abort</c> on room teardown is a no-op
        /// and does not disturb intentional cross-room state such as <c>begin</c>'s <c>gui off</c>
        /// between <c>beginBeg</c> and <c>beginMtn</c>.</para>
        /// </summary>
        public void Abort()
        {
            bool hadRunning = _running.Count > 0;
            _running.Clear();

            if (_holdsDialogue || hadRunning)
            {
                _holdsDialogue = false;
                _presentation?.HideDialogue();
            }

            if (_holdsBlackout && hadRunning)
            {
                _holdsBlackout = false;
                _presentation?.SetBlack(0f);
            }

            if (_holdsControlLock)
            {
                _holdsControlLock = false;
                _presentation?.SetControlEnabled(true);
            }
        }

        private void SetControlLock(bool enabled)
        {
            _holdsControlLock = !enabled;
            _presentation?.SetControlEnabled(enabled);
        }

        private bool ShowTrackedDialogue(string dialogueId, int lineIndex, bool down, bool wait)
        {
            if (_presentation == null) return false;
            bool shown = _presentation.ShowDialogue(dialogueId, lineIndex, down, wait);
            if (shown) _holdsDialogue = true;
            return shown;
        }

        private void ShowTrackedRawDialogue(string text, int mod, bool push, bool wait)
        {
            if (_presentation == null) return;
            if (!string.IsNullOrEmpty(text)) _holdsDialogue = true;
            _presentation.ShowRawDialogue(text, mod, push, wait);
        }

        private void ShowTrackedLandLevel(string landId)
        {
            if (_presentation == null) return;
            if (!string.IsNullOrEmpty(landId)) _holdsDialogue = true;
            _presentation.ShowLandLevel(landId);
        }

        private void HideTrackedDialogue()
        {
            _holdsDialogue = false;
            _presentation?.HideDialogue();
        }

        private void SetTrackedBlack(float alpha)
        {
            _holdsBlackout = alpha > 0f;
            _presentation?.SetBlack(alpha);
        }

        private void SetTrackedBlackFade(float rate)
        {
            if (rate > 0f) _holdsBlackout = true;
            _presentation?.SetBlackFade(rate);
        }

        public ScriptRunner(
            Func<ILandScriptHost> campaign = null,
            Func<IScriptQuestHost> quests = null,
            IScriptPresentationHost presentation = null,
            IScriptObjectHost objects = null,
            IScriptPlayerHost player = null,
            IScriptInputProbe input = null,
            IScriptCatalogHost catalog = null,
            Action<string> report = null,
            IUnitCommandHost units = null)
        {
            _campaign = campaign;
            _quests = quests;
            _presentation = presentation;
            _objects = objects;
            _units = units;
            _player = player;
            _input = input;
            _catalog = catalog;
            _report = report ?? (message => Debug.LogWarning(message));
        }

        /// <summary>One script in flight.</summary>
        private sealed class RunningScript
        {
            public RoomInstance Room;
            public ObjectInstance Owner;

            /// <summary>
            /// The <c>uid</c>/<c>code</c> of the unit this script hangs off, when the owner is a
            /// <b>unit</b> rather than an object — AS3's <c>Script.owner</c> for a unit's own script.
            ///
            /// <para>See <see cref="CommandOwner"/>: the two owner kinds resolve <c>@targ="this"</c>
            /// through different hosts, and a running script has to remember which one it was started
            /// with because the <c>this</c> action may be several steps later.</para>
            /// </summary>
            public string UnitOwner;

            public List<MapObjectScriptActionData> Actions;

            /// <summary>Index of the action last fired — AS3 <c>ncom</c>.</summary>
            public int Ncom;

            /// <summary>Frames remaining before the next action — AS3 <c>tcom</c>.</summary>
            public int Tcom;

            /// <summary>Whether the script is blocked on the player — AS3 <c>wait</c>.</summary>
            public bool Wait;

            /// <summary>
            /// AS3 <c>dial_n</c> — the dialogue line cursor while waiting.
            ///
            /// <para><b>An <c>int</c>, and <c>-1</c> is meaningful.</b> <c>-1</c> means "the command
            /// being waited on has no line walk" — a <c>dial</c> whose <c>@t</c> is not positive — so
            /// the first keypress just closes the box. <c>0</c> and up means "walking a dialogue from
            /// this row", which is what <c>dialog</c>, <c>inform</c>, <c>landlevel</c> and <c>wait</c>
            /// set (<c>Script.as:260-295</c>, <c>:555-560</c>). Storing it as a string and comparing to
            /// <c>"-1"</c> would work for the first press and then silently never match again.</para>
            /// </summary>
            public int DialN = -1;

            /// <summary>The action being waited on — AS3 <c>actObj</c>.</summary>
            public MapObjectScriptActionData ActObj;
        }

        /// <summary>
        /// AS3 <c>Script.start()</c> (<c>Script.as:123-144</c>).
        ///
        /// <para><b>The synchronous arm is not a shortcut, it is the oracle.</b> A script whose actions
        /// carry no delay and none of the four blocking commands runs entirely inside <c>start()</c> —
        /// <c>if(!this.onTimer) for each(…) this.com(_loc1_)</c>. Making every script stepwise would
        /// change when a room's doors open by a frame, for no gain.</para>
        /// </summary>
        /// <param name="room">The room the script belongs to — AS3 <c>Script.land</c>.</param>
        /// <param name="script">The authored action list.</param>
        /// <param name="owner">The object the script hangs off, for <c>@targ="this"</c>.</param>
        /// <param name="unitOwner">
        /// The <c>uid</c>/<c>code</c> of the <b>unit</b> the script hangs off, when it hangs off a unit
        /// rather than an object — a unit's authored death script (<c>Unit.as:4483-4489</c>), whose
        /// <c>Script.owner</c> is the <c>Unit</c> itself. Ignored when <paramref name="owner"/> is set:
        /// AS3 has one owner, not two.
        /// </param>
        public void Run(RoomInstance room, MapObjectScriptData script, ObjectInstance owner = null,
                        string unitOwner = null)
        {
            if (room == null || script?.actions == null || script.actions.Count == 0) return;

            bool onTimer = RequiresTimer(script.actions);

            if (!onTimer)
            {
                for (int i = 0; i < script.actions.Count; i++)
                {
                    Execute(room, owner, unitOwner, script.actions[i], null);
                }

                return;
            }

            // At most one in-flight instance per (owner, action list) — see RestartInPlace.
            RunningScript already = FindRunning(room, owner, unitOwner, script.actions);
            if (already != null)
            {
                RestartInPlace(already, room, owner, unitOwner);
                return;
            }

            var running = new RunningScript
            {
                Room = room,
                Owner = owner,
                UnitOwner = unitOwner,
                Actions = script.actions,
                Ncom = 0,
            };

            Execute(room, owner, unitOwner, script.actions[0], running);
            running.Tcom = FramesOf(script.actions[0]);
            _running.Add(running);
        }

        /// <summary>
        /// Starts a single-action <c>dialog</c> script for <paramref name="dialogueId"/> — the port's
        /// equivalent of <c>GUI.dialog(id)</c> (GUI.as:1717-1721) used by quest <c>begdial</c>/<c>enddial</c>.
        /// </summary>
        public bool RunDialogue(string dialogueId)
        {
            if (string.IsNullOrEmpty(dialogueId)) return false;

            var action = new MapObjectScriptActionData
            {
                act = "dialog",
                val = dialogueId,
            };

            var running = new RunningScript
            {
                Room = null,
                Owner = null,
                UnitOwner = null,
                Actions = new List<MapObjectScriptActionData> { action },
                Ncom = 0,
            };

            Execute(null, null, null, action, running);
            running.Tcom = FramesOf(action);
            _running.Add(running);
            return true;
        }

        /// <summary>
        /// The in-flight instance for this exact script, or <c>null</c>.
        ///
        /// <para>Identity is <b>room + owner reference + unit owner + the action list itself</b>.
        /// Comparing by action list reference is what makes this safe for inline
        /// <c>&lt;scr&gt;</c> blocks: two different objects may legitimately carry byte-identical
        /// scripts and both must run, so the owner is part of the key; and one object's script is
        /// always the same list instance, so the list reference is the precise discriminator.</para>
        /// </summary>
        private RunningScript FindRunning(RoomInstance room, ObjectInstance owner, string unitOwner,
                                          List<MapObjectScriptActionData> actions)
        {
            for (int i = 0; i < _running.Count; i++)
            {
                RunningScript candidate = _running[i];
                if (candidate == null) continue;
                if (!ReferenceEquals(candidate.Actions, actions)) continue;
                if (!ReferenceEquals(candidate.Owner, owner)) continue;
                if (!ReferenceEquals(candidate.Room, room)) continue;
                if (!string.Equals(candidate.UnitOwner, unitOwner, StringComparison.Ordinal)) continue;
                return candidate;
            }

            return null;
        }

        /// <summary>
        /// Rewinds an in-flight script to its first action instead of appending a second waiter.
        ///
        /// <para><b>This is AS3's shape.</b> An area's <c>scrOver</c> is a single <c>Script</c> object
        /// (<c>Area.as:151-158</c>), so a second <c>start()</c> resets that object's <c>ncom</c>,
        /// <c>tcom</c>, <c>wait</c> and <c>dial_n</c> (<c>Script.as:123-144</c>) — it does not create a
        /// second runner. The port appended a second <see cref="RunningScript"/> to a list, which is
        /// strictly worse than either behaviour: two waiters sat on one input latch, the first keypress
        /// advanced only one of them, and the other blocked forever holding the dialogue lock. The
        /// visible symptom was a script that "half ran", or a dialog that fired twice and then stopped
        /// responding.</para>
        ///
        /// <para>Rejecting the duplicate outright would have been the other option, but it diverges
        /// from the oracle for a legitimate repeat — a scripted button that re-triggers its own timer
        /// script is supposed to start over.</para>
        /// </summary>
        private void RestartInPlace(RunningScript running, RoomInstance room, ObjectInstance owner,
                                    string unitOwner)
        {
            running.Ncom = 0;
            running.Tcom = 0;
            running.Wait = false;
            running.DialN = -1;
            running.ActObj = null;

            Execute(room, owner, unitOwner, running.Actions[0], running);
            running.Tcom = FramesOf(running.Actions[0]);
        }

        /// <summary>
        /// Starts an <b>authored</b> script by id — AS3 <c>Area.scrOver.start()</c> where
        /// <c>scrOver</c> came from <c>Game.getScript(@scr, area)</c> (<c>Area.as:151-158</c>,
        /// <c>:354-368</c>).
        ///
        /// <para><b>Why this is not just <c>Run</c> with a lookup bolted on.</b> A room's area carries
        /// <c>scr="beginBeg"</c> — a <i>reference</i> — while a room's object carries inline
        /// <c>&lt;scr&gt;&lt;s act="…"/&gt;&lt;/scr&gt;</c> blocks. Both reach <c>Script.start()</c> in the
        /// oracle and both must reach one interpreter here; the difference is only where the action list
        /// is read from. Folding the lookup into <c>Run</c> would make the inline path pay for a
        /// catalogue it never uses, and would hide the fact that an unresolvable id is a
        /// <i>data</i> failure rather than a script failure.</para>
        /// </summary>
        /// <returns><c>false</c> when the id could not be resolved, so a caller can distinguish "the
        /// area fired and its script was missing" from "the area never fired".</returns>
        public bool RunAuthored(RoomInstance room, string scriptId, ObjectInstance owner = null,
                                string unitOwner = null)
        {
            if (string.IsNullOrEmpty(scriptId)) return false;

            if (_catalog == null)
            {
                ReportOnce("(catalogue)", $"[ScriptRunner] the area references the authored script " +
                                          $"'{scriptId}', but no script catalogue is wired, so nothing " +
                                          "started.");
                return false;
            }

            if (!_catalog.TryGetScript(scriptId, out MapObjectScriptData script))
            {
                // The catalogue host reports the miss by id; nothing further to add here.
                return false;
            }

            Run(room, script, owner, unitOwner);
            return true;
        }

        /// <summary>
        /// AS3 <c>Script.analiz</c>'s <c>onTimer</c> decision (<c>Script.as:73-96</c>): a positive
        /// <c>@t</c> anywhere, or one of the four blocking commands.
        /// </summary>
        public static bool RequiresTimer(List<MapObjectScriptActionData> actions)
        {
            if (actions == null) return false;

            for (int i = 0; i < actions.Count; i++)
            {
                MapObjectScriptActionData action = actions[i];
                if (action == null) continue;

                if (FramesOf(action) > 0) return true;
                if (ScriptVocabulary.ForcesTimer(action.act)) return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>Math.round(param1.@t * World.fps)</c> (<c>Script.as:91</c>) — converted <b>once</b>, at
        /// read time, exactly as the oracle converts it once in <c>analiz</c> rather than per step.
        /// </summary>
        public static int FramesOf(MapObjectScriptActionData action)
        {
            if (action == null || string.IsNullOrEmpty(action.t)) return 0;

            if (!float.TryParse(action.t, NumberStyles.Float, CultureInfo.InvariantCulture, out float seconds))
            {
                return 0;
            }

            int frames = (int)Math.Round(seconds * ScriptVocabulary.FramesPerSecond, MidpointRounding.AwayFromZero);
            return frames > 0 ? frames : 0;
        }

        /// <summary>
        /// AS3 <c>Script.step()</c> (<c>Script.as:146-197</c>). Called once per sim tick from
        /// <c>SimTickOrder.Scripts</c>, which sits beside <c>Triggers</c> because a script is what a
        /// trigger produces.
        /// </summary>
        public void SimTick()
        {
            // Iterated by index and backwards, because a step can start another script (a `gotoland`
            // that arrives somewhere with an entry script) and because a step can finish this one.
            for (int i = _running.Count - 1; i >= 0; i--)
            {
                if (i >= _running.Count) continue;
                Step(_running[i], i);
            }
        }

        private void Step(RunningScript running, int index)
        {
            if (running.Tcom > 0)
            {
                running.Tcom--;
            }

            if (running.Tcom > 0) return;

            if (running.Wait)
            {
                // AS3 Script.as:154-183, reproduced line for line.
                //
                //   if(keyPressed2)      dial_n = 10000;      // right-click: skip to the end
                //   else if(!keyPressed) return;              // nothing pressed: stay blocked
                //   if(dial_n < 0)       { dialText(); wait = false; }
                //   else { ++dial_n; if(dialText(val, dial_n, opt1>0, true)) { ...blocked...; return; }
                //          dialText(); controlOn(); wait = false; }
                //   keyPressed = keyPressed2 = false;
                //
                // The `dialText` return value is the whole mechanism: it is false only when row
                // `dial_n` does not exist, so the loop walks a monologue one press at a time and only
                // releases when it runs off the end. A port that released after a single press would
                // show `begDial`'s first Littlepip line and drop the other two.
                //
                // ONE PRESS, ONE LINE. Both probe members are event latches, not levels: the oracle
                // sets `keyPressed` in a mouse-down handler and clears it after consuming it, so
                // holding a button down advances exactly once. Reading the held state instead — which
                // this branch used to do — walks the monologue at the tick rate (30 lines a second),
                // which reads as "the dialogue skipped itself".
                if (_input == null)
                {
                    // No probe: the script must NOT block for ever. Release the block and let the
                    // missing seam be reported by whoever wired a runner without one.
                    running.Wait = false;
                }
                else
                {
                    if (_input.AdvancePressed)
                    {
                        running.DialN = 10000;
                    }
                    else if (!_input.ActionKeyPressed)
                    {
                        return;
                    }

                    if (running.DialN < 0)
                    {
                        // A `dial` whose @t is not positive: the first press simply closes the box.
                        HideTrackedDialogue();
                        running.Wait = false;
                    }
                    else
                    {
                        running.DialN++;
                        bool stillHasLines = ShowTrackedDialogue(
                            running.ActObj?.val,
                            running.DialN,
                            ParseInt(running.ActObj?.opt1) > 0,
                            true);

                        if (stillHasLines)
                        {
                            // AS3 `World.w.ctr.active = false` + `return` — the controller stays locked
                            // and the script stays blocked on the next press.
                            SetControlLock(false);
                            _input.ClearPresses();
                            return;
                        }

                        HideTrackedDialogue();
                        SetControlLock(true);
                        running.Wait = false;
                    }

                    _input.ClearPresses();
                }
            }

            running.Ncom++;
            if (running.Ncom >= running.Actions.Count)
            {
                // AS3 `this.running = false; World.w.gui.dialText();` (Script.as:187-191). The hide is
                // load-bearing and easy to drop: a `dial` with a positive `@t` does NOT block
                // (`Script.as:251-255` only sets `wait` when `t <= 0`), so `beginBeg`'s three `begDial`
                // lines are shown on a timer by three separate actions and nothing ever walks them off
                // screen. Without this the third line — "I'd better get going" — stays up for the rest
                // of the session, over the world, with the player already in control.
                HideTrackedDialogue();
                _running.RemoveAt(index);
                return;
            }

            MapObjectScriptActionData next = running.Actions[running.Ncom];
            Execute(running.Room, running.Owner, running.UnitOwner, next, running);
            running.Tcom = FramesOf(next);
        }

        /// <summary>
        /// AS3 <c>Script.com(action)</c> (<c>Script.as:199-562</c>).
        ///
        /// <para><b>The <c>@targ</c> test comes first and it is not a branch of the command chain.</b>
        /// With a <c>@targ</c> the oracle forwards <c>act</c>+<c>val</c> to that object's own
        /// <c>command()</c> and <b>none</b> of the campaign <c>if</c>-chain runs (<c>:218-236</c>). The
        /// two vocabularies overlap in spelling — <c>off</c> and <c>open</c> are object commands while
        /// <c>openland</c> is a campaign one — so dispatching by name alone would send an object command
        /// into the campaign chain.</para>
        /// </summary>
        private void Execute(RoomInstance room, ObjectInstance owner, string unitOwner,
                             MapObjectScriptActionData action, RunningScript running)
        {
            if (action == null) return;

            string command = Normalise(action.act);
            if (command.Length == 0) return;

            // Resolved once per action, not once per script: a `gotoland` action can rebuild the world
            // (and with it the campaign's current land) part-way through a script.
            ILandScriptHost campaign = _campaign?.Invoke();
            IScriptQuestHost quests = _quests?.Invoke();

            if (running != null)
            {
                running.ActObj = action;
                running.Wait = false;
                running.DialN = -1;
            }

            // AS3 clears both key latches at the TOP of every command (`Script.as:215`). It matters:
            // without it, one press satisfies the dialogue walk and the blocking command that follows.
            _input?.ClearPresses();

            if (!string.IsNullOrEmpty(action.targ))
            {
                // AS3 Script.as:218-236 — two different resolutions, and they must not be merged:
                //
                //   if(param1.targ == "this") _loc2_ = this.owner;              // a REFERENCE
                //   else                      _loc2_ = land.uidObjs[param1.targ]; // an id LOOKUP
                //
                // The port used to collapse both into one string and look it up. That silently broke
                // `this` for every object with a blank `uid` (the common case — a room object carries a
                // generated `code` and an empty `uid`, and `uid ?? code` does not fall through on ""),
                // which is why 57 authored `act="off" targ="this"` actions were dropped with a
                // "no object matches that uid or code" warning. See the overload's remarks.
                if (string.Equals(action.targ, "this", StringComparison.OrdinalIgnoreCase))
                {
                    CommandOwner(room, owner, unitOwner, command, action.val);
                    return;
                }

                string target = action.targ;

                // AS3 has ONE table here (`land.uidObjs[param1.targ]`, Script.as:225) holding objects
                // and units alike, so a `@targ` naming either resolves. The port splits the lookup
                // because the two halves have different owners, and this is the one place that keeps
                // the oracle's behaviour observable: ask the object host, then the unit host.
                //
                // Object first, deliberately. `sign` exists on both (`Obj.command` sets a marker;
                // `UnitNPC.command` shows the NPC's objective icon), and an id can only name one thing
                // in AS3 — so the order is unobservable there and the object host is the one that
                // existed before this change. A miss from both is what the warning below reports.
                bool handled = false;

                if (_objects != null)
                {
                    handled = _objects.ObjectCommand(room, target, command, action.val);
                }

                if (!handled && _units != null)
                {
                    handled = _units.UnitCommand(room, target, command, action.val);
                }

                if (!handled && _objects == null && _units == null)
                {
                    ReportOnce("(object host)", $"a `@targ` command ('{command}' on '{target}') has no " +
                                                "object host wired, so the object was not touched.");
                }
                else if (!handled)
                {
                    Debug.LogWarning($"[ScriptRunner] `{command}` names target '{target}', but no object " +
                                     "or unit in the room matches that uid or code.");
                }

                return;
            }

            switch (command)
            {
                // ── Staging ────────────────────────────────────────────────────────────────────────
                case "control off": SetControlLock(false); break;
                case "control on": SetControlLock(true); break;
                case "gui off": _presentation?.SetGuiEnabled(false); break;
                case "gui on": _presentation?.SetGuiEnabled(true); break;

                case "mess":
                    if (_presentation == null) ReportMissing("mess");
                    else _presentation.ShowMessage(action.val, ParseInt(action.opt1) > 0,
                                                   ParseInt(action.opt2) > 0);
                    break;

                case "dial":
                    // Script.as:251-259 — `if(param1.t <= 0) this.wait = true;` then
                    // `dialText(val, n, opt1>0, wait)`. A `dial` with a positive @t is a timed caption
                    // that does not block; one without blocks on a keypress. Note the line index is the
                    // authored `@n`, not a cursor — the walk only starts if the script is blocked.
                    if (running != null && FramesOf(action) <= 0) running.Wait = true;
                    if (_presentation == null) ReportMissing("dial");
                    else
                    {
                        ShowTrackedDialogue(action.val, ParseInt(action.n),
                                            ParseInt(action.opt1) > 0,
                                            running?.Wait ?? false);
                    }

                    break;

                case "dialog":
                    // Script.as:260-272 — a whole dialogue from row 0, always blocking, and only when
                    // `World.w.dialOn` (the player's "show dialogue" setting) is on.
                    if (_presentation == null) ReportMissing("dialog");
                    else if (ShowTrackedDialogue(action.val, 0, ParseInt(action.opt1) > 0, true))
                    {
                        if (running != null)
                        {
                            running.Wait = true;
                            running.DialN = 0;
                        }

                        SetControlLock(false);
                    }

                    break;

                case "inform":
                    // Script.as:273-280 — `dialText(<r mod={opt2} push={opt1>0}>{val}</r>, 0, false, true)`.
                    // The text is shown verbatim: this is the one command that does NOT go through the
                    // `txt` table, which is why the presentation seam has a raw form as well as a
                    // lookup form.
                    if (_presentation == null) ReportMissing("inform");
                    else
                    {
                        SetControlLock(false);
                        ShowTrackedRawDialogue(action.val, ParseInt(action.opt2),
                                               ParseInt(action.opt1) > 0, true);
                        if (running != null)
                        {
                            running.Wait = true;
                            running.DialN = 0;
                        }
                    }

                    break;

                case "landlevel":
                    // Script.as:281-295 — only when `dialOn`, and only for a land the game knows.
                    if (_presentation == null) ReportMissing("landlevel");
                    else
                    {
                        SetControlLock(false);
                        ShowTrackedLandLevel(action.val);
                        if (running != null)
                        {
                            running.Wait = true;
                            running.DialN = 0;
                        }
                    }

                    break;

                case "black": SetTrackedBlack(ParseFloat(action.val)); break;
                case "dblack": SetTrackedBlackFade(ParseFloat(action.val)); break;
                case "anim": _presentation?.PlayPlayerAnimation(action.val, ParseInt(action.opt1) > 0); break;
                case "turn": _presentation?.TurnPlayer(ParseFloat(action.val) > 0f); break;
                case "music": _presentation?.PlayMusic(action.val, ParseInt(action.n)); break;

                case "music_rep":
                    // `if(pers.rep >= pers.repGood)` (Script.as:350-353). The port has no reputation
                    // reading here, so the track plays — the alternative is a silent no-op that looks
                    // like a missing branch.
                    _presentation?.PlayMusic(action.val, ParseInt(action.n));
                    break;

                case "show":
                    // Script.as:416-419 — `World.w.cam.showOn = false`. Clears the scripted focus set
                    // by `show targ="unit"` (CameraFollow.ShowOn) and the camera's opening pan.
                    CameraFollow.ClearShowOn();
                    _presentation?.ClearCameraIntro();
                    break;
                case "pip": _presentation?.OpenPipPage(action.val, action.n); break;

                // ── Progression ────────────────────────────────────────────────────────────────────
                case "upland":
                    if (campaign == null) ReportMissing("upland");
                    else campaign.UpLandLevel();
                    break;

                case "openland":
                    if (campaign == null) ReportMissing("openland");
                    else campaign.OpenLand(action.val);
                    break;

                case "refill":
                    if (campaign == null) ReportMissing("refill");
                    else campaign.RefillVendors();
                    break;

                case "passed":
                    if (campaign == null) ReportMissing("passed");
                    else campaign.MarkPassed();
                    break;

                case "trigger":
                    if (campaign == null) ReportMissing("trigger");
                    else campaign.SetTrigger(action.val, TriggerValue.FromScriptCommandN(action.n));
                    break;

                case "gotoland":
                    if (campaign == null) ReportMissing("gotoland");
                    else campaign.GotoLand(action.val, NValue(action), GotolandCoordinates(action));
                    break;

                case "goto":
                    if (_objects == null) ReportMissing("goto");
                    else GotoXY(action.val);
                    break;

                case "quest":
                    if (quests == null) ReportMissing("quest");
                    else quests.AddQuest(action.val);
                    break;

                case "showstage":
                    if (quests == null) ReportMissing("showstage");
                    else quests.ShowQuest(action.val, action.n);
                    break;

                case "stage":
                    if (quests == null) ReportMissing("stage");
                    else quests.CloseQuest(action.val, action.n);
                    break;

                case "allact":
                    if (_objects == null) ReportMissing("allact");
                    else _objects.RunAllAct(room, action.val, action.n);
                    break;

                // ── Player ─────────────────────────────────────────────────────────────────────────
                case "take":
                    if (_player == null) ReportMissing("take");
                    else _player.TakeItem(action.val, NValue(action));
                    break;

                case "armor":
                    if (_player == null) ReportMissing("armor");
                    else _player.ChangeArmor(action.val);
                    break;

                case "xp":
                    if (_player == null) ReportMissing("xp");
                    else _player.GrantXp((int)ParseFloat(action.val));
                    break;

                case "perk":
                    if (_player == null) ReportMissing("perk");
                    else _player.AddPerk(action.val);
                    break;

                case "eff":
                    if (_player == null) ReportMissing("eff");
                    else _player.AddEffect(action.val, ParseInt(action.opt1), ParseInt(action.opt2));
                    break;

                case "remeff":
                    if (_player == null) ReportMissing("remeff");
                    else _player.RemoveEffect(action.val);
                    break;

                case "weapch":
                    if (_player == null) ReportMissing("weapch");
                    else _player.ChangeWeapon(action.val);
                    break;

                // `alicorn` — `World.w.gg.alicornOn()/alicornOff()` (Script.as:510-519). The oracle
                // compares **`val`**, not `n`: `if(param1.val <= 0)`, so an absent `@val` is an OFF.
                case "alicorn":
                    if (_player == null) ReportMissing("alicorn");
                    else _player.SetAlicorn(AlicornArmorRules.IsOn(ParseInt(action.val)));
                    break;

                // ── Security ───────────────────────────────────────────────────────────────────────
                case "alarm":
                    // AS3 `Script.as:480-483` — `World.w.loc.signal()`. This is the tripwire half of the
                    // alarm system: the shipped rooms raise one from an invisible `<obj id="area">` whose
                    // own `<scr>` is `<s act="alarm"/><s act="off" targ="this"/>`
                    // (RoomsProb.as:5923, RoomsSerial.as:2953), and a raider's per-unit `alarm` script
                    // reaches the same branch (UnitRaider.as:800-806).
                    if (room == null) ReportMissing("alarm");
                    else SecurityRuntime.RaiseAlarm(room, AlarmOrigin(room, owner), owner?.objectId);
                    break;

                // Robocells — `World.w.loc.robocellActivate()` (Script.as:502-505). Every armed
                // robocell in the room ejects one robot and is spent; `genA1`'s inline script in
                // rooms_prob/generator and the robocell trigger rooms in rooms_nio/rooms_prob all
                // author this command. It is `robocellActivate`, not `signal`: a scripted room
                // chooses robots explicitly rather than piggybacking on the alarm.
                case "robots":
                    if (room == null) ReportMissing("robots");
                    else RobocellNetwork.ActivateRoom(room);
                    break;

                // ── Prob-room wave ────────────────────────────────────────────────────────────────
                case "wave":
                    // AS3 `Script.as:523-529` — `World.w.loc.prob.beginWave()`, and the ONLY caller of
                    // it in the oracle. The six wave-only prob rooms each author a button
                    // `<obj id="knop1"><scr><s act="wave"/></scr></obj>`; pressing it starts the
                    // countdown. Without this branch those rooms could never start a wave at all, so
                    // their `tip="wave"` con could never be satisfied and the room could never clear.
                    //
                    // Resolved through the scene's transition manager rather than injected, because
                    // `beginWave` lives on the registry that owns the prob rooms and a room script has
                    // no reference to it — the same allowlisted seam `alarm` uses for
                    // `SecurityRuntime`. A null answer is "this land has no prob rooms", which
                    // `BeginWave` reports as null.
                    if (room == null) ReportMissing("wave");
                    else PFE.Systems.Map.Streaming.RoomTransitionManager.Instance?.ProbSessions?.BeginWave(room);
                    break;

                // ── The endings ───────────────────────────────────────────────────────────────────
                case "gameover":
                    // `World.w.endgame(1)` (Script.as:541-544) — the bad ending, unconditionally. This is
                    // what the alicorn death runs at `t_die == 150` and what the authored `gameover`
                    // block is made of (GameData.as:1704-1710).
                    GameOverFlow.RequestGameOver();
                    break;

                case "endgame":
                    // `World.w.endgame()` (Script.as:536-540) — `param1` defaults to 0, so this is the
                    // good/normal ending chosen by reputation, not the game over.
                    GameOverFlow.RequestEndgame();
                    break;

                // ── Blocking ───────────────────────────────────────────────────────────────────────
                case "wait":
                    // `this.wait = true; this.dial_n = 0;` (Script.as:555-560) — block until the action key.
                    if (running != null)
                    {
                        running.Wait = true;
                        running.DialN = 0;
                    }

                    break;

                default:
                    ReportCommand(command);
                    break;
            }
        }

        /// <summary>
        /// The <c>@targ="this"</c> arm — AS3 <c>_loc2_ = this.owner; _loc2_.command(act, val)</c>
        /// (<c>Script.as:222-236</c>). The owner is passed by reference, never by id.
        ///
        /// <para><b>The oracle is silent when the owner is null</b> — <c>if(_loc2_)</c> guards the call,
        /// so a script with no owner simply does nothing. The port reports it instead, because "a script
        /// commanded 'this' and there was no 'this'" is a <i>wiring</i> fault (a caller that dropped the
        /// owner) rather than authored data, and the silent form is what let it go unnoticed while 57
        /// room scripts quietly did nothing.</para>
        ///
        /// <para><b>A unit owner is a different host, not a missing object.</b> AS3's <c>Script.owner</c>
        /// for a unit's own script — the death script <c>Unit.as:1580-1582</c> builds, the alarm script
        /// <c>Unit.as:1566-1585</c> builds, and the dialogue scripts <c>NPC.as:322</c> builds — is the
        /// <c>Unit</c>. <c>Unit.command</c> (<c>Unit.as:4784-4811</c>) forwards to <c>Obj.command</c>
        /// (<c>Obj.as:221-229</c> — whose verb is <c>show</c>, the camera focus) and adds the
        /// <c>activate</c>/<c>fraction</c> pair; the raider family's subclasses add
        /// <c>turn</c>/<c>off</c>/<c>on</c> (<c>UnitRaider.as:1559-1588</c>). An action a unit class does
        /// not implement is a <b>no-op</b> in the oracle, not an error: routing it through the unit host
        /// keeps every implemented verb working — including the alarm script's
        /// <c>&lt;s act="off" targ="this"/&gt;</c> on <c>overseer</c> — and says plainly once when one
        /// is refused.</para>
        /// </summary>
        private void CommandOwner(RoomInstance room, ObjectInstance owner, string unitOwner,
                                  string command, string value)
        {
            if (owner == null && !string.IsNullOrEmpty(unitOwner))
            {
                if (_units == null)
                {
                    ReportOnce("(unit owner)", $"`{command}` targets 'this' on a unit, but no unit host is " +
                                               "wired, so nothing was commanded.");
                    return;
                }

                if (_units.UnitCommand(room, unitOwner, command, value)) return;

                ReportOnce("(unit owner)",
                    $"[ScriptRunner] `{command}` targets 'this' on unit '{unitOwner}', which does not " +
                    "understand it. AS3's `Unit.command` only answers the verbs its class implements " +
                    "(`show`, `activate`, `fraction`, and the raider family's `turn`/`off`/`on`), so the " +
                    "oracle treats this as a no-op — nothing is broken.");
                return;
            }

            if (owner == null)
            {
                ReportOnce("(no owner)",
                    $"[ScriptRunner] `{command}` targets 'this', but the script was started with no owner " +
                    "object, so nothing was commanded. Whoever started the script must pass the object " +
                    "the script hangs off.");
                return;
            }

            if (_objects == null)
            {
                ReportOnce("(object host)", $"a `@targ=\"this\"` command ('{command}') has no object host " +
                                            "wired, so the object was not touched.");
                return;
            }

            if (!_objects.ObjectCommand(room, owner, command, value))
            {
                Debug.LogWarning($"[ScriptRunner] `{command}` on 'this' was refused by the object host. " +
                                 "The owner exists but the command is not one the object understands.");
            }
        }

        /// <summary>
        /// AS3 <c>goto val</c> (<c>Script.as:435-442</c>): <c>val</c> is a <c>"x y"</c> pair and the
        /// command is a no-op unless it splits into exactly two parts — the oracle's
        /// <c>if(_loc5_.length == 2)</c>.
        /// </summary>
        private void GotoXY(string value)
        {
            if (string.IsNullOrEmpty(value)) return;

            string[] parts = value.Split(' ');
            if (parts.Length != 2)
            {
                Debug.LogWarning($"[ScriptRunner] `goto '{value}'` is not an 'x y' pair, so nothing moved " +
                                 "(AS3's split requires exactly two parts).");
                return;
            }

            _objects.GotoXY(parts[0], parts[1]);
        }

        /// <summary>
        /// Where the alarm's <c>budilo</c> pulse originates, in room-local pixels.
        ///
        /// <para><b>AS3's script path has no origin at all.</b> <c>Location.signal()</c> takes only a
        /// duration and only sets the two timers (<c>:2912-2920</c>); the pulse origin belongs to
        /// <c>Interact</c>, which uses its own owner's position (<c>:642</c>). A script-raised alarm
        /// therefore has no "where", so the port uses the raising object when there is one and the room
        /// centre otherwise — the pulse only decides who hears it, and both answers are better than a
        /// pulse at (0,0).</para>
        /// </summary>
        private static Vector2 AlarmOrigin(RoomInstance room, ObjectInstance owner)
        {
            if (owner != null) return owner.position;

            float w = room != null ? room.width : WorldConstants.ROOM_WIDTH;
            float h = room != null ? room.height : WorldConstants.ROOM_HEIGHT;
            return new Vector2(w * WorldConstants.TILE_SIZE * 0.5f, h * WorldConstants.TILE_SIZE * 0.5f);
        }

        /// <summary>AS3's <c>gotoland</c> branches on <c>@n</c> (<c>Script.as:443-456</c>).</summary>
        /// <summary>
        /// AS3 <c>action.n</c>, with the oracle's own default.
        ///
        /// <para><b>The default is <c>-1</c>, not <c>0</c>.</b> <c>Script.analiz</c> initialises
        /// <c>var _loc6_:String = "-1";</c> (<c>Script.as:70</c>) and only overwrites it when the
        /// <c>n</c> attribute is authored (<c>:95-98</c>), so <b>every action without an <c>n</c> carries
        /// <c>"-1"</c></b> — which is why <c>take</c>'s first test is <c>if(param1.n &lt; 0)</c>
        /// (<c>:302</c>). Reading the absence as <c>0</c> sent a bare <c>&lt;s act="take" val="x"/&gt;</c>
        /// down the <i>add</i> branch with a quantity of zero: the oracle withdraws one, the port did
        /// nothing at all.</para>
        /// </summary>
        private static int NValue(MapObjectScriptActionData action)
        {
            if (action == null || string.IsNullOrEmpty(action.n)) return -1;
            return ParseInt(action.n);
        }

        private static string GotolandCoordinates(MapObjectScriptActionData action)
        {
            if (NValue(action) != 1) return null;
            return $"{action.opt1 ?? string.Empty}:{action.opt2 ?? string.Empty}";
        }

        private static string Normalise(string command) =>
            string.IsNullOrEmpty(command) ? string.Empty : command.Trim().ToLowerInvariant();

        private static int ParseInt(string raw) => QuestRules.ParseIntOrDefault(raw, 0);

        private static float ParseFloat(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 0f;
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                ? value
                : 0f;
        }

        /// <summary>
        /// Report a command the oracle has but the port does not run — once per name.
        ///
        /// <para>The wording differs by whether the command exists in the oracle at all, because those are
        /// different findings: "not ported yet" versus "this command is an invention".</para>
        /// </summary>
        private void ReportCommand(string command)
        {
            if (ScriptVocabulary.IsReported(command))
            {
                ReportOnce(command,
                    $"[ScriptRunner] `{command}` is an oracle command (Script.as:199-562) with no ported " +
                    "consumer, so it was not executed. See ScriptVocabulary.ReportedCommands.");
                return;
            }

            ReportOnce(command,
                $"[ScriptRunner] `{command}` is not an oracle command at all — Script.com " +
                "(Script.as:199-562) has no such branch. Either the authored data carries a typo, or the " +
                "port invented it (as it did with `exit`).");
        }

        private void ReportMissing(string command)
        {
            ReportOnce("(host for " + command + ")",
                $"[ScriptRunner] `{command}` needs a host that is not wired, so it did nothing.");
        }

        private void ReportOnce(string key, string message)
        {
            if (_reportedUnhandled.Add(key)) _report(message);
        }
    }
}
