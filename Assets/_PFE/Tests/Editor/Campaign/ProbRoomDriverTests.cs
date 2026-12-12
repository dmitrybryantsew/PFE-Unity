using System.Collections.Generic;
using System.Xml;
using NUnit.Framework;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Generation;
using ProbWaveData = PFE.Data.Definitions.Campaign.ProbWaveData;

namespace PFE.Tests.Editor.Campaign
{
    /// <summary>
    /// The three pieces that turn a prob room from "counts enemies" into "fights back": the
    /// <c>&lt;prob&gt;&lt;scr&gt;</c> event scripts, the wave spawner, and the per-step timer.
    ///
    /// <para><b>What was missing, and why nothing went red.</b> <c>ProbationState</c> was complete and
    /// green: it decided the wave to build and which event script to start. Nothing built the wave and
    /// nothing started the script, so the six wave-only probs (<c>w_raiders</c>, <c>w_zombie</c>,
    /// <c>w_robots</c>, <c>w_grif</c>, <c>w_necros</c>, <c>w_encl</c>) could never be cleared — their
    /// <c>&lt;con tip="wave"&gt;</c> gates on <c>nwave &lt; maxwave || killEn &lt; kolEn</c>
    /// (<c>Probation.as:185-188</c>), and both counters stay at zero with no spawner. 24 waves and 128
    /// authored bodies were dead data, and every fixture was green.</para>
    ///
    /// <para><b>Why this fixture can run offline.</b> The parsing half is an <c>XmlNode</c> in and a
    /// <c>[Serializable]</c> class out; the driver half needs only <c>RoomInstance</c> /
    /// <c>UnitInstance</c> records and a delegate. The one thing that genuinely cannot be arranged here
    /// is a live <c>RoomVisualController</c> — so the spawner itself is pinned by
    /// <c>ProbRoomWiringLintTests</c> and the <i>bookkeeping</i> is pinned here.</para>
    /// </summary>
    [TestFixture]
    public class ProbRoomDriverTests
    {
        // ── Builders ────────────────────────────────────────────────────────

        static ProbRoomDefinition Parse(string probElement)
        {
            var doc = new XmlDocument();
            doc.LoadXml("<game><land id='t'>" + probElement + "</land></game>");

            XmlNode node = doc.SelectSingleNode("//prob");
            Assert.IsNotNull(node, "the fixture XML does not contain a <prob> element");
            return CampaignDataParser.ParseProbRoom(node);
        }

        static ProbRoomDefinition Def(string id, params ProbWaveData[] waves)
        {
            var def = new ProbRoomDefinition { id = id, tip = "1" };
            def.contents = new List<ProbContentData>();
            def.waves = new List<ProbWaveData>(waves);
            return def;
        }

        static ProbWaveData Wave(int spawnCount)
        {
            return new ProbWaveData { hasDelay = false, delaySeconds = 0, spawnCount = spawnCount };
        }

        static RoomInstance Room(string probId)
        {
            return new RoomInstance { probId = probId, isActive = true };
        }

        static ProbRoomSessions Registry(RoomInstance room, ProbRoomDefinition def)
        {
            var sessions = new ProbRoomSessions();
            sessions.Register(room, def, def?.waves);
            return sessions;
        }

        // =====================================================================
        //  <prob><scr> — parsing
        // =====================================================================

        /// <summary>
        /// The children shape — <c>director</c>'s alarm script, copied verbatim from
        /// <c>GameData.as:125-128</c>.
        ///
        /// <para><b>Two actions, and they are the whole point.</b> The alarm's job is to destroy the
        /// room's two terminals so the schematic cannot be taken once the alarm is up; a reader that
        /// kept only the first <c>&lt;s&gt;</c> would leave the second terminal standing and the room
        /// would stay takeable.</para>
        /// </summary>
        [Test]
        public void AlarmScript_ParsesEveryChildAction()
        {
            ProbRoomDefinition def = Parse(
                "<prob id='director' level='1' tip='2'>" +
                "<con tip='box' uid='directorF1'/>" +
                "<scr eve='alarm'>" +
                "<s targ=\"directorA1\" act=\"dam\" val=\"10000\"/>" +
                "<s targ=\"directorA2\" act=\"dam\" val=\"10000\"/>" +
                "</scr></prob>");

            Assert.IsNotNull(def.alarmScript, "the alarm script was dropped entirely");
            Assert.AreEqual("alarm", def.alarmScript.eventName);
            Assert.AreEqual(2, def.alarmScript.actions.Count,
                "director's alarm destroys TWO terminals (GameData.as:125-128); one action means the " +
                "second terminal survives the alarm.");

            Assert.AreEqual("directorA1", def.alarmScript.actions[0].targ);
            Assert.AreEqual("dam", def.alarmScript.actions[0].act);
            Assert.AreEqual("10000", def.alarmScript.actions[0].val);
            Assert.AreEqual("directorA2", def.alarmScript.actions[1].targ);
        }

        /// <summary>
        /// The self-authored shape — <c>robots</c>'s out script (<c>GameData.as:288</c>).
        ///
        /// <para><b>This is the shape a children-only reader silently drops.</b> The action lives on the
        /// <c>&lt;scr&gt;</c> itself, so a parser that only walks <c>./s</c> finds nothing and returns
        /// no script — and <c>robots</c> then never closes its doors behind the player.</para>
        /// </summary>
        [Test]
        public void SelfAuthoredScript_ParsesAsOneAction()
        {
            ProbRoomDefinition def = Parse(
                "<prob id='robots' level='1' tip='2'>" +
                "<con tip='unit' qid='robotsF1'/>" +
                "<scr eve='out' act='allact' val='close' n='1'/>" +
                "</prob>");

            Assert.IsNotNull(def.outScript, "a <scr> carrying its own act= was not read as a script");
            Assert.AreEqual("out", def.outScript.eventName);
            Assert.AreEqual(1, def.outScript.actions.Count);
            Assert.AreEqual("allact", def.outScript.actions[0].act);
            Assert.AreEqual("close", def.outScript.actions[0].val);
            Assert.AreEqual("1", def.outScript.actions[0].n);
        }

        /// <summary>
        /// <c>@n</c> stays a <b>string</b>.
        ///
        /// <para><b>The trap.</b> <c>lasertag</c> authors <c>n='d1'</c> and <c>n='d3'</c>
        /// (<c>GameData.as:278-281</c>) — door ids, not counts. Narrowing <c>@n</c> to an int the way
        /// <c>CampaignScriptAction.numericParam</c> does folds both to <c>-1</c>, which the
        /// <c>allact</c> dispatcher reads as "no id" and the doors never close.</para>
        /// </summary>
        [Test]
        public void ActionN_StaysAString()
        {
            ProbRoomDefinition def = Parse(
                "<prob id='lasertag' level='1' prize='1' tip='1'>" +
                "<con tip='box' uid='lasertagF1'/>" +
                "<scr eve='out'>" +
                "<s act='allact' val='close' n='d1'/>" +
                "<s act='allact' val='close' n='d3'/>" +
                "</scr></prob>");

            Assert.IsNotNull(def.outScript);
            Assert.AreEqual("d1", def.outScript.actions[0].n);
            Assert.AreEqual("d3", def.outScript.actions[1].n);
        }

        /// <summary>
        /// A <c>&lt;scr&gt;</c> with no <c>eve</c>, an unknown <c>eve</c>, or no actions at all is not
        /// carried.
        ///
        /// <para><b>Why "not carried" rather than "carried and ignored".</b> The oracle's four
        /// <c>if</c>s have no else, so a fifth event name would build a <c>Script</c> object that
        /// nothing ever starts. Storing it would let a later reader believe something runs it — the
        /// decoy-field shape this project keeps paying for.</para>
        /// </summary>
        [Test]
        public void UnusableScripts_AreNotCarried()
        {
            ProbRoomDefinition unknown = Parse(
                "<prob id='x' tip='1'><scr eve='bogus'><s act='mess' val='hi'/></scr></prob>");
            Assert.IsNull(unknown.alarmScript);
            Assert.IsNull(unknown.inScript);
            Assert.IsNull(unknown.outScript);
            Assert.IsNull(unknown.closeScript);

            ProbRoomDefinition empty = Parse("<prob id='y' tip='1'><scr eve='in'></scr></prob>");
            Assert.IsNull(empty.inScript, "a <scr> with no children and no act= is not a script");
        }

        /// <summary>
        /// All four event names land in their own slot, and only in it.
        ///
        /// <para>One room never authors all four, so this is the only place the switch is exercised
        /// completely — and a copy-paste that assigned two events to the same field would otherwise be
        /// invisible until the one room that authors the overwritten event was reached.</para>
        /// </summary>
        [Test]
        public void AllFourEvents_LandInTheirOwnSlot()
        {
            ProbRoomDefinition def = Parse(
                "<prob id='z' tip='1'>" +
                "<scr eve='alarm'><s act='mess' val='a'/></scr>" +
                "<scr eve='in'><s act='mess' val='b'/></scr>" +
                "<scr eve='out'><s act='mess' val='c'/></scr>" +
                "<scr eve='close'><s act='mess' val='d'/></scr>" +
                "</prob>");

            Assert.AreEqual("a", def.alarmScript?.actions[0].val);
            Assert.AreEqual("b", def.inScript?.actions[0].val);
            Assert.AreEqual("c", def.outScript?.actions[0].val);
            Assert.AreEqual("d", def.closeScript?.actions[0].val);
        }

        // =====================================================================
        //  The four event scripts — the state machine's decision
        // =====================================================================

        /// <summary>
        /// <c>Location.signal</c> starts the alarm script; a room without one asks for nothing.
        ///
        /// <para>The oracle guards twice — <c>if(prob &amp;&amp; prob.alarmScript)</c>
        /// (<c>Location.as:2916-2919</c>) — so the "no script" answer must be "no effect", not "run an
        /// empty script".</para>
        /// </summary>
        [Test]
        public void Alarm_RequestsTheScriptOnlyWhenOneIsAuthored()
        {
            var withScript = new ProbationState();
            withScript.alarmScript = new MapObjectScriptData();
            Assert.IsTrue(withScript.Alarm().RunAlarmScript);

            var without = new ProbationState();
            Assert.IsFalse(without.Alarm().RunAlarmScript);
        }

        /// <summary>
        /// <c>over()</c> starts the in script <b>unconditionally</b> — including on a cleared room.
        ///
        /// <para><b>This looks like a bug in the oracle and is not.</b> <c>Location.reactivate</c> calls
        /// <c>over()</c> on every entry (<c>Probation.as:228-244</c>), so a cleared room re-runs it; the
        /// door branches are no-ops by then (<c>closed</c> blocks <c>defaultProb</c>, <c>activateProb</c>
        /// refuses), but the <c>inScript.start()</c> on <c>:235-238</c> is outside both guards.</para>
        /// </summary>
        [Test]
        public void Enter_RunsTheInScriptEvenOnAClearedRoom()
        {
            var state = new ProbationState();
            state.inScript = new MapObjectScriptData();

            Assert.IsTrue(state.Over(new ProbRoomView(), playerAboveTopThreshold: false).RunInScript,
                "over() must start the in script on the first entry");

            state.closed = true;
            Assert.IsTrue(state.Over(new ProbRoomView(), playerAboveTopThreshold: false).RunInScript,
                "over() re-runs on EVERY entry (Location.reactivate), so a cleared room runs its in " +
                "script again — the door branches are the ones that are no-ops by then.");
        }

        /// <summary>
        /// <c>out()</c> starts the out script <b>only while the room is uncleared</b>.
        ///
        /// <para><b>Cleared and uncleared diverge completely</b> (<c>Probation.as:246-264</c>): a cleared
        /// room loots its prizes and returns early, an uncleared one runs the out script and resets the
        /// wave. <c>lasertag</c> and <c>robots</c> are the two authors, and both exist to close doors
        /// behind a player who is <i>leaving a fight</i> — a cleared room's doors must stay open.</para>
        /// </summary>
        [Test]
        public void Leave_RunsTheOutScriptOnlyWhileUncleared()
        {
            var state = new ProbationState();
            state.outScript = new MapObjectScriptData();

            ProbEffects uncleared = state.Out();
            Assert.IsTrue(uncleared.RunOutScript, "an uncleared room must run its out script");
            Assert.IsFalse(uncleared.LootAllPrizes);

            state.closed = true;
            ProbEffects cleared = state.Out();
            Assert.IsFalse(cleared.RunOutScript,
                "a CLEARED room returns early at Probation.as:248-252, so its out script never runs — " +
                "running it would re-close the doors the clear just opened.");
            Assert.IsTrue(cleared.LootAllPrizes);
        }

        /// <summary><c>closeProb</c> starts the close script; the counter write and the event are the
        /// adapter's (<c>Probation.as:201-226</c>).</summary>
        [Test]
        public void Close_RunsTheCloseScript()
        {
            var withScript = new ProbationState();
            withScript.closeScript = new MapObjectScriptData();
            Assert.IsTrue(withScript.CloseProb(new ProbRoomView()).RunCloseScript);

            Assert.IsFalse(new ProbationState().CloseProb(new ProbRoomView()).RunCloseScript);
        }

        // =====================================================================
        //  The adapter — dispatch through the two delegates
        // =====================================================================

        /// <summary>
        /// Every event the state machine requests reaches <c>RunScript</c> with the room the script
        /// belongs to.
        ///
        /// <para><b>The room, not just the script.</b> The runner that has to execute it is per-room
        /// state owned by <c>AreaTriggerSystem</c>, so a delegate handed only the script could not find
        /// the interpreter. That is why the signature carries both, and why this asserts both.</para>
        /// </summary>
        [Test]
        public void EventScripts_AreHandedToTheRunnerWithTheirRoom()
        {
            RoomInstance room = Room("director");
            ProbRoomDefinition def = Def("director");
            def.alarmScript = new MapObjectScriptData { eventName = "alarm" };
            def.closeScript = new MapObjectScriptData { eventName = "close" };

            ProbRoomSessions sessions = Registry(room, def);

            var started = new List<(RoomInstance room, string eve)>();
            sessions.RunScript = (r, s) => started.Add((r, s.eventName));

            sessions.Alarm(room);
            Assert.AreEqual(1, started.Count, "the alarm script was decided but never started");
            Assert.AreSame(room, started[0].room);
            Assert.AreEqual("alarm", started[0].eve);

            sessions.Check(room); // the room's contents list is empty, so this closes it
            Assert.AreEqual(2, started.Count, "closeProb's script was decided but never started");
            Assert.AreEqual("close", started[1].eve);
        }

        /// <summary>
        /// A room with no <c>&lt;scr&gt;</c> asks for nothing — the delegate must not be called with a
        /// null script, because the runner would then have to decide what "run nothing" means.
        /// </summary>
        [Test]
        public void ARoomWithNoEventScripts_CallsTheRunnerZeroTimes()
        {
            RoomInstance room = Room("sentinels");
            ProbRoomSessions sessions = Registry(room, Def("sentinels"));

            int calls = 0;
            sessions.RunScript = (r, s) => calls++;

            sessions.Alarm(room);
            sessions.Enter(room, false);
            sessions.Leave(room);
            sessions.Check(room);

            Assert.AreEqual(0, calls);
        }

        // =====================================================================
        //  The wave spawner — the bookkeeping half
        // =====================================================================

        /// <summary>
        /// <c>createWave</c>'s spawn index reaches the spawner, and the bodies it returns become the
        /// room's wave units.
        ///
        /// <para><b>Both halves have to agree on the count.</b> <c>kolEn</c> grows by the payload size
        /// inside the state machine; <c>resetWave</c> finds "the units this room's waves created" from
        /// this list. A spawner that returned fewer bodies than <c>kolEn</c> would leave the room
        /// waiting for a kill that can never happen.</para>
        /// </summary>
        [Test]
        public void Step_HandsTheWaveToTheSpawner_AndKeepsItsBodies()
        {
            RoomInstance room = Room("w_raiders");
            ProbRoomSessions sessions = Registry(room, Def("w_raiders", Wave(2)));

            int spawnedIndex = -1;
            sessions.SpawnWave = (session, index) =>
            {
                spawnedIndex = index;

                // What RoomPopulator.SpawnWaveUnit does in production: the record goes into the room's
                // list, and the spawner returns it so the session can find it later.
                var bodies = new List<UnitInstance>();
                for (int i = 0; i < 2; i++)
                {
                    var unit = new UnitInstance { uid = "wave" + i };
                    room.units.Add(unit);
                    bodies.Add(unit);
                }

                return bodies;
            };

            sessions.BeginWave(room);

            // BegT is 90 and the oracle decrements BEFORE testing, so the wave fires on the 89th step
            // (Probation.as:382-393) — not the 90th.
            for (int i = 0; i < ProbationState.BegT - 2; i++) sessions.Step(room);

            Assert.AreEqual(-1, spawnedIndex, "a wave fired early — the countdown is off by a step");
            Assert.AreEqual(0, room.units.Count);

            sessions.Step(room);

            Assert.AreEqual(0, spawnedIndex, "the FIRST wave is index 0");
            Assert.AreEqual(2, room.units.Count, "the wave's bodies never reached the room");
            Assert.AreEqual(2, sessions.For(room).WaveUnits.Count,
                "the session does not remember the bodies it spawned, so resetWave can never disable them");
            Assert.AreEqual(1, sessions.For(room).State.nwave);
            Assert.AreEqual(2, sessions.For(room).State.kolEn);
        }

        /// <summary>
        /// <c>resetWave</c> disables the bodies and drops them from the room — <c>sost = 4</c> and
        /// <c>disabled = true</c> (<c>Probation.as:368-380</c>).
        ///
        /// <para><b>The list removal is the port's half of <c>disabled</c>.</b>
        /// <c>RoomUnitSpawner.RefreshAll</c> treats a record that is no longer in <c>room.units</c> as
        /// stale and destroys its GameObject, which is what "disabled" means here. Marking
        /// <c>isDead</c> alone would leave the body alive in the world — and <c>CheckDeaths</c> reads the
        /// live controller, which is still <c>IsAlive</c>, so it could not be miscounted as a wave
        /// kill.</para>
        /// </summary>
        [Test]
        public void LeavingAnUnclearedWaveRoom_DisablesTheSpawnedBodies()
        {
            RoomInstance room = Room("w_zombie");
            ProbRoomSessions sessions = Registry(room, Def("w_zombie", Wave(2)));

            UnitInstance a = null;
            UnitInstance b = null;

            sessions.SpawnWave = (session, index) =>
            {
                a = new UnitInstance { uid = "za" };
                b = new UnitInstance { uid = "zb" };
                room.units.Add(a);
                room.units.Add(b);
                return new List<UnitInstance> { a, b };
            };

            sessions.BeginWave(room);
            for (int i = 0; i < ProbationState.BegT; i++) sessions.Step(room);

            Assert.AreEqual(2, room.units.Count, "arrange failed: the wave did not spawn");

            ProbEffects effects = sessions.Leave(room);

            Assert.IsTrue(effects.DisableAllWaveUnits);
            Assert.IsTrue(a.isDead, "a reset wave body must be removed from play (sost = 4)");
            Assert.IsTrue(b.isDead);
            Assert.AreEqual(0, room.units.Count,
                "the bodies are still in room.units, so RoomUnitSpawner will never destroy them and " +
                "the re-entry fight starts with the old wave still standing.");
            Assert.AreEqual(0, sessions.For(room).WaveUnits.Count, "the wave list must not be kept");
            Assert.IsFalse(sessions.For(room).State.onWave, "resetWave stops the timer");
        }

        /// <summary>
        /// A spawner that returns nothing still advances the counters — the oracle's own behaviour when
        /// a room authors no <c>enspawn</c> markers: <c>waveSpawn</c> returns null and <c>++kolEn</c>
        /// runs anyway (<c>Probation.as:335-340</c>).
        ///
        /// <para><b>Why this is worth a test rather than a comment.</b> "No delegate" and "a delegate
        /// that spawned nothing" must be the same thing, because the failure they cause — a room that
        /// can never be cleared — has to be visible in the counters rather than silently absorbed.</para>
        /// </summary>
        [Test]
        public void AWaveThatSpawnsNothing_StillAdvancesTheCounters()
        {
            RoomInstance room = Room("w_encl");
            ProbRoomSessions sessions = Registry(room, Def("w_encl", Wave(3)));
            sessions.SpawnWave = (session, index) => new List<UnitInstance>();

            sessions.BeginWave(room);
            for (int i = 0; i < ProbationState.BegT; i++) sessions.Step(room);

            Assert.AreEqual(1, sessions.For(room).State.nwave);
            Assert.AreEqual(3, sessions.For(room).State.kolEn,
                "kolEn is what the <con tip='wave'> gate compares killEn against; dropping it would " +
                "let the room clear with the wave unspawned.");
        }

        /// <summary>
        /// A room that is not a prob answers nothing to any of the five entry points — the oracle's
        /// <c>if(loc.prob)</c> guard, at the adapter.
        /// </summary>
        [Test]
        public void ANonProbRoom_AnswersNothing()
        {
            var sessions = new ProbRoomSessions();
            var room = new RoomInstance { isActive = true };

            Assert.IsNull(sessions.Step(room));
            Assert.IsNull(sessions.BeginWave(room));
            Assert.IsNull(sessions.Alarm(room));
            Assert.IsNull(sessions.CheckWave(room, true));
        }
    }
}
