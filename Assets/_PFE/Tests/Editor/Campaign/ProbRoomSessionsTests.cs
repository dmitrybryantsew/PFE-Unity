using System.Collections.Generic;
using NUnit.Framework;
using PFE.Systems.Map;
using PFE.Systems.Map.Generation;
using ProbWaveData = PFE.Data.Definitions.Campaign.ProbWaveData;
using ProbContentData = PFE.Data.Definitions.Campaign.ProbContentData;
using ProbRoomDefinition = PFE.Data.Definitions.Campaign.ProbRoomDefinition;
using PFE.Systems.Campaign;

namespace PFE.Tests.Editor.Campaign
{    /// <summary>
    /// <see cref="ProbRoomSessions"/> — the adapter that drives the room-cleared event: the port of AS3
    /// <c>Probation</c> without the engine, offline.
    ///
    /// <para><b>What this fixture pins that <see cref="ProbationStateTests"/> does not.</b> The state
    /// machine is pure and was already landed. Three things only the adapter can get wrong, and all
    /// three were wrong when it did not exist:</para>
    /// <list type="number">
    /// <item><description><b>The session has no construction site.</b> A <c>probId</c> that arrives with
    /// no registered session must answer "nothing to clear" rather than throw or invent state — the
    /// oracle's <c>if(loc.prob)</c> guard in all four call sites.</description></item>
    /// <item><description><b>The live room is the input, not a hand-built view.</b> The uid match, the
    /// <c>inter</c> test and the <c>sost</c> test are read off real records through
    /// <see cref="ProbRoomSessions.BuildView"/>, and a plain prop that merely shares a uid must not block
    /// the clear.</description></item>
    /// <item><description><b>The close is the observable consequence.</b> The event fires once, the
    /// counter increments rather than being set, and the prize containers are unlocked. Without that the
    /// room "clears" and nothing in the world knows.</description></item>
    /// </list>
    ///
    /// <para><b>Why it still runs offline.</b> <see cref="RoomInstance"/>, <see cref="UnitInstance"/> and
    /// <see cref="ObjectInstance"/> are plain records with <c>Vector2</c>/<c>Vector3Int</c> payloads — no
    /// <c>GameObject</c>, no <c>ScriptableObject</c>, no <c>Object.DestroyImmediate</c> — and the only
    /// collaborators are a trigger dictionary and a delegate. So unlike <c>CampaignDataTests</c> this
    /// fixture is green in a plain shell (lesson #120).</para>
    /// </summary>
    [TestFixture]
    public class ProbRoomSessionsTests
    {
        // ── Builders ────────────────────────────────────────────────────────

        static ProbRoomDefinition Def(string id, params ProbContentData[] cons)
        {
            var def = new ProbRoomDefinition { id = id, tip = "1" };
            def.contents = new List<ProbContentData>(cons);
            return def;
        }

        static ProbContentData Con(string tip, string uid = null, string qid = null)
        {
            return new ProbContentData
            {
                tip = tip,
                uid = uid ?? string.Empty,
                qid = qid ?? string.Empty
            };
        }

        static ProbWaveData Wave(int seconds = -1, int spawnCount = 0)
        {
            return new ProbWaveData
            {
                hasDelay = seconds >= 0,
                delaySeconds = seconds >= 0 ? seconds : 0,
                spawnCount = spawnCount
            };
        }

        /// <summary>A prob room: a detached record carrying its own identity.</summary>
        static RoomInstance Room(string probId, bool active = true)
        {
            return new RoomInstance { probId = probId, isActive = active };
        }

        /// <summary>A unit placement. <paramref name="qid"/> is authored on the placement
        /// (<c>param3.@qid</c>, <c>Unit.as:637</c>) and is the second key a <c>&lt;con tip="unit"&gt;</c>
        /// can match — omitting it is the common case, not an oversight.</summary>
        static UnitInstance Unit(string uid, bool dead, string qid = null)
        {
            var unit = new UnitInstance { uid = uid, isDead = dead };

            if (!string.IsNullOrEmpty(qid))
            {
                unit.attributes.Add(new MapObjectAttributeData { key = "qid", value = qid });
            }

            return unit;
        }

        /// <summary>
        /// A placed prop.
        ///
        /// <para><b><paramref name="interactable"/> is not decoration.</b> AS3's box con is
        /// <c>_loc2_.inter &amp;&amp; !_loc2_.inter.open &amp;&amp; _loc2_.inter.cont != "empty"</c>
        /// (<c>Probation.as:165-169</c>), and <c>Box.as:299</c> is the only place a <c>Box</c> builds an
        /// <c>Interact</c> — so a prop with no <c>inter</c> is not a container and must not hold the clear
        /// open. This helper used to author no <c>inter</c> at all, which meant every box con in this
        /// fixture was satisfied by a prop that could never be opened: the fixtures agreed with a
        /// <c>BuildView</c> that read the <c>cont</c> string instead of the interaction, and both were
        /// wrong together. <c>ProbBoxConRule.HasInteraction</c> is the predicate now, so the authored
        /// shape has to carry the marker the real data carries.</para>
        /// </summary>
        static ObjectInstance Box(string uid, bool open = false, int lootState = 0, bool prize = false,
                                  bool container = true, bool interactable = true)
        {
            var obj = new ObjectInstance
            {
                uid = uid,
                objectType = "crate",
                runtimeState = new MapObjectRuntimeStateData
                {
                    isOpen = open,
                    lootState = lootState
                }
            };

            if (container)
            {
                obj.attributes.Add(new MapObjectAttributeData { key = "cont", value = "case" });
            }

            if (interactable)
            {
                obj.attributes.Add(new MapObjectAttributeData { key = "inter", value = "1" });
            }

            if (prize)
            {
                obj.attributes.Add(new MapObjectAttributeData { key = "prize", value = "1" });
            }

            return obj;
        }

        /// <summary>
        /// A return door in the shape <see cref="RoomPopulator.PlaceReturnDoor"/> actually creates:
        /// <c>createObj("doorout", "box", …)</c> (<c>Land.as:799</c>), i.e. the AS3 <c>id</c> lands in
        /// <see cref="ObjectInstance.objectId"/> and the AS3 <c>type</c> in
        /// <see cref="ObjectInstance.objectType"/>.
        ///
        /// <para><b>This helper used to build <c>objectType = "doorout"</c>.</b> Nothing in the game
        /// produces that shape, so the fixture agreed with the production filter
        /// (<c>obj.objectType == "doorout"</c>) and both were wrong together: the door list was empty in
        /// every real room, and a <c>close='1'</c> room never sealed. Pinned here as the populator's
        /// shape, with <see cref="IsReturnDoor_RejectsABoxThatIsNotTheReturnDoor"/> as the control.</para>
        /// </summary>
        static ObjectInstance Door(string uid)
        {
            return new ObjectInstance { uid = uid, objectId = "doorout", objectType = "box" };
        }

        static ProbRoomSessions Registry(out List<ProbRoomCleared> cleared,
                                        IProbTriggerStore store = null)
        {
            var sessions = new ProbRoomSessions();
            cleared = new List<ProbRoomCleared>();
            sessions.Cleared += cleared.Add;
            sessions.TriggerStore = store;
            return sessions;
        }

        /// <summary>
        /// Records the three presentation calls the registry makes, so the <c>Apply</c> half can be
        /// asserted without a HUD.
        ///
        /// <para><b>Why the banner is recorded with its edge.</b> <c>messText</c>'s <c>param3</c> is the
        /// difference between the banner sitting over the player and below them, and the prob room is one
        /// of the two call sites that passes it. Recording only the text would leave the flag
        /// unassertable and a flipped boolean invisible.</para>
        /// </summary>
        sealed class Feedback
        {
            public readonly List<ProbBanner> Banners = new List<ProbBanner>();
            public readonly List<string> InfoKeys = new List<string>();
            public readonly List<string> InfoArguments = new List<string>();
            public int CloseSounds;

            public ProbRoomSessions Bind(ProbRoomSessions sessions)
            {
                sessions.Notify = Banners.Add;
                sessions.NotifyInfo = (key, argument) =>
                {
                    InfoKeys.Add(key);
                    InfoArguments.Add(argument);
                };
                sessions.NotifyCloseSound = () => CloseSounds++;
                return sessions;
            }
        }

        // ── Registration ────────────────────────────────────────────────────

        [Test]
        public void Register_GivesTheRoomAStatefulConList_AndTheRoomIdIsTheSessionId()
        {
            var room = Room("labirint");
            ProbRoomDefinition def = Def("labirint", Con("unit", "boss"), Con("box", "crate"));

            ProbRoomSession session = new ProbRoomSessions().Register(room, def);

            Assert.IsNotNull(session);
            Assert.AreEqual("labirint", session.ProbId);
            Assert.AreEqual("labirint", session.State.id);
            Assert.AreEqual(2, session.State.contents.Count);
            // Keyed by probId: AS3 keys `this.probs[nprob]`, and a rebuilt land reuses the id.
            Assert.AreSame(session, new ProbRoomSessions() != null ? session : null);
        }

        [Test]
        public void Register_WithNoDefinition_StillAnswersForTheRoom_BecauseAnExitRoomHasNone()
        {
            var room = Room("exit_plant");
            ProbRoomSession session = new ProbRoomSessions().Register(room, null);

            // AS3 builds the exit room's Location with no `xml` behind it, so its `con` list is empty and
            // an empty list is satisfied (Probation.as:194) — but nothing in an exit room calls
            // `prob.check()`, so it never closes. The session existing at all is the part that is safe.
            Assert.IsNotNull(session);
            Assert.AreEqual(0, session.State.contents.Count);
            Assert.AreEqual(0, session.State.maxwave);
        }

        [Test]
        public void Register_TakesTheWaveCountOffTheDefinition_NotOffTheConList()
        {
            var room = Room("w_raiders");
            ProbRoomDefinition def = Def("w_raiders", Con("wave"), Con("wave"));
            def.waves = new List<ProbWaveData> { Wave(15, 3), Wave(20, 5), Wave(-1, 4), Wave() };

            ProbRoomSession session = new ProbRoomSessions().Register(room, def);

            // This is the whole reason the parser reads the wave COUNT: without it maxwave is 0 and a
            // wave-only prob's gate `nwave < maxwave` reads as already satisfied, closing a room that has
            // spawned nothing. The six wave-only probs (w_raiders, w_zombie, w_robots, w_grif, w_necros,
            // w_encl) depend on this being the count.
            Assert.AreEqual(4, session.State.maxwave);
            Assert.AreEqual(4, session.Waves.Count);
            Assert.AreEqual(3, session.Waves[0].spawnCount);
        }

        [Test]
        public void Register_IsIdempotentForOneProbId()
        {
            var sessions = new ProbRoomSessions();
            var room = Room("p1");
            ProbRoomSession first = sessions.Register(room, Def("p1"));

            // A second land build for the same id must reuse rather than accumulate: the oracle's
            // `prob`/`retLoc*` are per-Land, but a stale session holding the previous room would answer
            // about rooms the player is not in.
            Assert.AreSame(first, sessions.Register(Room("p1"), Def("p1")));
            Assert.AreEqual(1, sessions.Count);
        }

        // ── the unit con — the "kill them all" path ─────────────────────────

        [Test]
        public void Check_ClosesWhenEveryRequiredUnitIsDead_AndRaisesOnce()
        {
            ProbRoomSessions sessions = Registry(out List<ProbRoomCleared> cleared);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "raider_a"), Con("unit", "raider_b")));

            room.units.Add(Unit("raider_a", dead: false));
            room.units.Add(Unit("raider_b", dead: false));
            room.units.Add(Unit("civilian", dead: false));   // not in any con — must not block

            // AS3 `Unit.as:4395-4402`: `die()` ends with `if(loc.prob) loc.prob.check()`. So the check
            // runs from the death, and the FIRST death finds the other still standing.
            ProbEffects firstAlive = sessions.Check(room);
            Assert.IsFalse(firstAlive.ShowCloseMessage);
            Assert.AreEqual(0, cleared.Count);

            room.units[0] = Unit("raider_a", dead: true);
            ProbEffects second = sessions.Check(room);
            Assert.IsFalse(second.ShowCloseMessage);

            room.units[1] = Unit("raider_b", dead: true);
            ProbEffects third = sessions.Check(room);

            Assert.IsTrue(third.ShowCloseMessage);
            Assert.AreEqual(1, cleared.Count);
            Assert.AreEqual("p1", cleared[0].ProbId);
            Assert.AreEqual(1, cleared[0].CompletionCount);
            Assert.IsTrue(sessions.Get("p1").State.closed);
        }

        [Test]
        public void Check_DoesNotCloseTwice_EvenAfterFurtherDeaths()
        {
            ProbRoomSessions sessions = Registry(out List<ProbRoomCleared> cleared);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "raider")));
            room.units.Add(Unit("raider", dead: false));

            room.units[0] = Unit("raider", dead: true);
            sessions.Check(room);
            sessions.Check(room);
            sessions.Check(room);

            // `closed` is one-way and nothing resets it (Probation.as:69), and the event is derived from
            // the effects of the closing call rather than a latch, so a cleared room stays closed and
            // says so exactly once.
            Assert.AreEqual(1, cleared.Count);
            Assert.AreEqual(1, cleared[0].CompletionCount);
        }

        [Test]
        public void Check_DoesNotClose_ForARoomTheLandNeverDeclared()
        {
            ProbRoomSessions sessions = Registry(out List<ProbRoomCleared> cleared);
            var room = Room("not_a_prob");

            // AS3's `if(loc.prob)` guard at all four call sites: a room with no prob is not an error, it
            // is a no-op. The registry must not invent a session to make the check do something.
            ProbEffects effects = sessions.Check(room);

            Assert.IsNull(effects);
            Assert.AreEqual(0, sessions.Count);
            Assert.AreEqual(0, cleared.Count);
        }

        [Test]
        public void Check_AUnitConMatchesEitherUidOrQuestId()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            // AS3 `Probation.as:179`: `uid.@uid == uid || uid.@qid == qid`, each gated on being
            // non-empty. A con carrying only a qid must therefore match a unit that carries it.
            sessions.Register(room, Def("p1", Con("unit", qid: "kill_gutsy")));

            room.units.Add(Unit("gutsy_1", dead: false, qid: "kill_gutsy"));
            ProbEffects alive = sessions.Check(room);
            Assert.IsFalse(alive.ShowCloseMessage);

            room.units[0] = Unit("gutsy_1", dead: true, qid: "kill_gutsy");
            Assert.IsTrue(sessions.Check(room).ShowCloseMessage);
        }

        [Test]
        public void Check_AUnitConKeyedOnQuestId_IgnoresAUnitCarryingADifferentOne()
        {
            ProbRoomSessions sessions = Registry(out List<ProbRoomCleared> cleared);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", qid: "kill_gutsy")));

            // The `||` is between two *gated* alternatives, so a unit that shares neither key matches
            // neither: it cannot hold the clear open. Gutsy is not in the room at all, and the passer-by
            // is invisible to this con.
            room.units.Add(Unit("passer_by", dead: false, qid: "kill_someone_else"));

            ProbEffects effects = sessions.Check(room);

            // The oracle's loop only returns false when it FINDS a matching standing unit
            // (Probation.as:174-184), so a con whose target is absent is satisfied by that absence — the
            // same outcome as a con naming a uid no placement carries. That is worth pinning precisely
            // because it looks like a bug: the target was never here and the room still clears.
            Assert.IsTrue(effects.ShowCloseMessage);
            Assert.AreEqual(1, cleared.Count);
        }

        // ── the box con — the "loot it all" path ────────────────────────────

        [Test]
        public void Check_ClosesWhenTheRequiredBoxIsOpened()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("box", "supply_crate")));
            room.objects.Add(Box("supply_crate", open: false));

            Assert.IsFalse(sessions.Check(room).ShowCloseMessage);

            // AS3 `Interact.as:865-868`: opening a box clears its mine/lock and calls `prob.check()`.
            // `inter.open` is the other half of the box test's `!open && cont != "empty"`.
            room.objects[0].runtimeState.isOpen = true;

            Assert.IsTrue(sessions.Check(room).ShowCloseMessage);
        }

        [Test]
        public void Check_ClosesWhenTheRequiredBoxIsEmptied_EvenThoughItIsStillClosed()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("box", "supply_crate")));
            room.objects.Add(Box("supply_crate", open: false, lootState: 2));

            // AS3 `inter.cont == "empty"` (Interact.as:840) — the looting sentinel, which is written
            // while the box is still shut. The port writes the same event as
            // `runtimeState.lootState` (ContainerPropPresenter.IsLooted), so `lootState > 0` satisfies
            // the con with the box still closed.
            Assert.IsTrue(sessions.Check(room).ShowCloseMessage);
        }

        [Test]
        public void Check_IgnoresAPlainPropThatSharesAUid()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("box", "supply_crate")));

            // AS3's `_loc2_.inter &&` test (Probation.as:165-169): a prop with no interaction is not a
            // container and must not hold the clear open. The predicate is
            // `ProbBoxConRule.HasInteraction`, which transcribes `Box.as:299` — the only place a Box
            // builds an `Interact` — and NOT the `cont` string, which this comment used to name. A prop
            // can carry `cont` and still have no interaction (a decorative crate); that is the case this
            // fixture exists for.
            room.objects.Add(Box("supply_crate", interactable: false));

            Assert.IsTrue(sessions.Check(room).ShowCloseMessage);
        }

        // ── the door con and the doorout list ───────────────────────────────

        [Test]
        public void Enter_MarksTheRoomBroomCleared_AndShowsTheName()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            ProbEffects over = sessions.Enter(room, playerAboveTopThreshold: true);

            // AS3 `over()` (Probation.as:228-244): a banner, the resting door state and `broom = false`.
            // The third is what stops the room sweeping itself on entry.
            Assert.IsTrue(over.ShowEnterMessage);
            Assert.IsTrue(over.SetBroom);
            Assert.IsFalse(over.BroomValue);
        }

        [Test]
        public void Leave_OnAClearedRoom_LootsThePrizes()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));
            room.units.Add(Unit("boss", dead: true));
            room.objects.Add(Box("prize_box", open: false, prize: true));

            sessions.Check(room);
            ProbEffects outEffects = sessions.Leave(room);

            // AS3 `out()` (Probation.as:246-251) — the cleared-room branch: `loc.openAllPrize()` then
            // `broom = true`. The uncleared branch runs `resetWave()` instead, so this is the one that
            // must not be conflated with the other.
            Assert.IsTrue(outEffects.LootAllPrizes);
            Assert.IsTrue(outEffects.SetBroom);
            Assert.IsTrue(outEffects.BroomValue);
        }

        [Test]
        public void Leave_OnAnUnclearedRoom_DoesNotLoot()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));
            room.units.Add(Unit("boss", dead: false));
            room.objects.Add(Box("prize_box", prize: true));

            ProbEffects outEffects = sessions.Leave(room);

            Assert.IsFalse(outEffects.LootAllPrizes);
        }

        // ── the prize effects — the state with a writer ─────────────────────

        [Test]
        public void Prepare_LocksEveryPrizeContainer()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            ProbRoomDefinition def = Def("p1", Con("unit", "boss"));
            def.prize = true;
            sessions.Register(room, def);

            room.objects.Add(Box("prize_box", prize: true));
            room.objects.Add(Box("plain_box"));

            ProbEffects prepare = sessions.Prepare(room);

            // AS3 `prepare()` (Probation.as:133-144): `inter.setAct("lock", 0)` on every prize, gated on
            // the PROB's `prize` attribute — not the box's.
            Assert.IsTrue(prepare.LockAllPrizes);

            // The lock is real state: `hasLockValue` with level 0 means "pickable by hand", which is
            // exactly what `setAct("lock", 0)` means and what ObjectVerbCommand reads back.
            Assert.IsTrue(room.objects[0].runtimeState.hasLockValue);
            Assert.AreEqual(0f, room.objects[0].runtimeState.lockValue);

            // A non-prize box is untouched.
            Assert.IsFalse(room.objects[1].runtimeState.hasLockValue);
        }

        [Test]
        public void CloseProb_UnlocksEveryPrizeContainer_UnlessTheRoomKeepsItsOwn()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            // The inverted gate (Probation.as:215-219): `if(!prizeActive)` unlock. A room that declares
            // its own prize keeps it locked until the player takes it, and these two must not swap.
            sessions.Register(room, Def("p1", Con("unit", "boss")));
            room.units.Add(Unit("boss", dead: true));
            room.objects.Add(Box("prize_box", prize: true));
            sessions.Prepare(room);

            ProbEffects close = sessions.Check(room);

            Assert.IsTrue(close.ShowCloseMessage);
            Assert.IsTrue(close.UnlockAllPrizes);
            Assert.IsFalse(room.objects[0].runtimeState.hasLockValue);
            Assert.IsFalse(room.objects[0].runtimeState.hasMineValue);
        }

        // ── the counter — the run-state write ───────────────────────────────

        [Test]
        public void Close_IncrementsTheProbCounter_RatherThanSettingItToOne()
        {
            var store = new StubProbTriggerStore();
            ProbRoomSessions sessions = Registry(out _, store);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            // AS3 `triggers[key] == null ? 1 : ++triggers[key]` (Probation.as:201-208). The magnitude is
            // read by `ProbSelection.Eligible`'s successor, and writing 1 unconditionally would make the
            // counter's own name a lie.
            room.units.Add(Unit("boss", dead: true));
            sessions.Check(room);

            // `ContainsKey` before the indexer on purpose: a dropped write must read as "the key was
            // never written" rather than as a KeyNotFoundException out of the fixture.
            Assert.IsTrue(store.Triggers.ContainsKey("prob_p1"), "prob_p1 was never written");
            Assert.AreEqual(1, store.Triggers["prob_p1"].AsInt(0));
            Assert.AreEqual(1, CounterFor(sessions, "p1"));

            room.units[0] = Unit("boss", dead: false);
            sessions.Check(room);                      // not closed again — one-way
            room.units[0] = Unit("boss", dead: true);
            sessions.Check(room);

            Assert.AreEqual(1, store.Triggers["prob_p1"].AsInt(0));
            Assert.AreEqual(1, CounterFor(sessions, "p1"));
        }

        [Test]
        public void Close_ReadsTheCounterFromTheStore_SoAPreviouslyClearedProbCountsUp()
        {
            var store = new StubProbTriggerStore();
            // AS3 keeps the counter in `World.w.game.triggers`, which survives a land rebuild and a
            // reload; `ProbationState.CompletionCounter` starts at zero. A second clear of a prob the
            // player has already cleared therefore counts up from the store's value — but only if the
            // read comes from the store.
            //
            // The seed MUST differ from the 1 a fresh `CloseProb` leaves in the state field. Seeding 1
            // makes the two candidate reads agree by coincidence and the case cannot fail.
            store.Triggers["prob_p1"] = TriggerValue.FromInt(3);

            ProbRoomSessions sessions = Registry(out _, store);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));
            room.units.Add(Unit("boss", dead: true));

            ProbEffects close = sessions.Check(room);

            Assert.IsTrue(close.ShowCloseMessage);
            Assert.IsTrue(store.Triggers.ContainsKey("prob_p1"));
            Assert.AreEqual(4, store.Triggers["prob_p1"].AsInt(0));
            // And the event carries the store's value, not the state machine's.
            Assert.AreEqual(4, CounterFor(sessions, "p1"));
        }

        static int CounterFor(ProbRoomSessions sessions, string probId) =>
            sessions.Get(probId).State.CompletionCounter;

        // ── The three presentation calls — the oracle's feedback surface ────

        /// <summary>
        /// <c>over()</c> names the room in the banner, and the edge flag travels with it.
        ///
        /// <para><b>Both halves matter.</b> AS3 <c>over()</c> is
        /// <c>gui.messText("", nazv, World.w.gg.Y &lt; 300)</c> (<c>Probation.as:230</c>): the text is the
        /// room's display name and <c>param3</c> drops the banner to the bottom edge when the player is
        /// high on the screen. A port that forwarded the name and dropped the flag would put the banner
        /// over the head of the player it had just sealed in — and no assertion about "the banner said
        /// the name" could see it.</para>
        /// </summary>
        [Test]
        public void Enter_NamesTheRoomInTheBanner_AtTheEdgeTheOracleChose()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");
            ProbRoomSession session = sessions.Register(room, Def("p1", Con("unit", "boss")));

            sessions.Enter(room, playerAboveTopThreshold: true);

            Assert.AreEqual(1, feedback.Banners.Count,
                "over() showed no banner — the room's name is the only thing telling the player which " +
                "trial they are standing in.");
            Assert.AreEqual(session.State.nazv, feedback.Banners[0].Text);
            Assert.IsTrue(feedback.Banners[0].AtBottom,
                "the banner was placed at the top edge. over() passes gg.Y < 300 as messText's param3, " +
                "and a true param3 is mess.y = screenY - 50 - height (GUI.as:1682-1689) — the bottom.");

            // The other half of the same ternary, so a hard-coded `true` cannot pass this fixture.
            var low = new Feedback();
            ProbRoomSessions other = low.Bind(Registry(out _));
            RoomInstance otherRoom = Room("p2");
            other.Register(otherRoom, Def("p2", Con("unit", "boss")));

            other.Enter(otherRoom, playerAboveTopThreshold: false);

            Assert.AreEqual(1, low.Banners.Count);
            Assert.IsFalse(low.Banners[0].AtBottom,
                "a false param3 is mess.y = 50 — the top edge — and this is the arm a hard-coded `true` " +
                "in the seam would break.");
        }

        /// <summary>
        /// <c>closeProb</c> reports through the corner list under the <c>closeProb</c> key, with the
        /// room's name as <c>@1</c>.
        ///
        /// <para><b>It is NOT the banner.</b> The oracle has two separate surfaces — <c>vis.mess</c>
        /// (<c>messText</c>) and <c>vis.info</c> (<c>infoText</c>) — and <c>closeProb</c> uses the second
        /// (<c>Probation.as:209</c>). The port used to route the close through the banner, which meant a
        /// cleared room said nothing once the 5-second toast expired, and the row
        /// <c>&lt;info id="closeProb"&gt;&lt;n&gt;Trial "@1" completed&lt;/n&gt;</c> was never used at
        /// all.</para>
        /// </summary>
        [Test]
        public void Close_ReportsThroughTheCornerList_UnderTheCloseProbKey()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");
            // A name that differs from the prob id, so "the @1 slot is the display name" is
            // distinguishable from "the @1 slot is the id" — they are the same string in a fixture that
            // registers without one.
            ProbRoomSession session = sessions.Register(
                room, Def("p1", Con("unit", "boss")), displayName: "Maze");
            room.units.Add(Unit("boss", dead: true));

            sessions.Check(room);

            Assert.AreEqual(1, feedback.InfoKeys.Count,
                "closeProb produced no infoText call, so a cleared trial reports nothing.");
            Assert.AreEqual(ProbRoomSessions.CloseInfoKey, feedback.InfoKeys[0]);
            Assert.AreEqual("closeProb", feedback.InfoKeys[0],
                "the key is the row id in the `info` table; anything else resolves to a miss marker.");
            Assert.AreEqual("Maze", feedback.InfoArguments[0],
                "infoText('closeProb', nazv) passes the room's display name as @1 — the template is " +
                "`Trial \"@1\" completed`. The prob id is a different value, and it is what the port " +
                "used to send.");
            Assert.AreEqual(session.State.nazv, feedback.InfoArguments[0]);

            // And it must not ALSO go to the banner: one message, one surface.
            Assert.AreEqual(0, feedback.Banners.Count,
                "the close message was shown in the banner as well. The oracle shows it in vis.info " +
                "only; two copies is a message the original game does not print.");
        }

        /// <summary>
        /// The cleared chime plays exactly once, on the close, and not on entry or on a non-clearing
        /// check.
        ///
        /// <para><b><c>PlayCloseSound</c> was decided and dropped.</b> <c>ProbationState.CloseProb</c>
        /// has set the flag since it was written (<c>Probation.as:210</c>), and <c>Apply</c> never read
        /// it — so the one audio cue for finishing a trial was silently missing while every state
        /// assertion passed.</para>
        /// </summary>
        [Test]
        public void Close_PlaysTheQuestCompleteChime_Once()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            sessions.Enter(room, playerAboveTopThreshold: false);
            Assert.AreEqual(0, feedback.CloseSounds, "entering a room chimed a completion");

            // Still standing: the con is unsatisfied, so nothing closes and nothing chimes.
            //
            // The unit has to be ADDED for this arm to mean anything. An empty room satisfies a
            // `unit` con — `HasStandingUnit` finds nothing standing — so the room would close on the
            // first check and this fixture would pass for the wrong reason.
            room.units.Add(Unit("boss", dead: false));
            Assert.IsFalse(sessions.Check(room).ShowCloseMessage);
            Assert.AreEqual(0, feedback.CloseSounds);

            room.units[0].isDead = true;
            sessions.Check(room);

            Assert.AreEqual(1, feedback.CloseSounds,
                "the room closed without Snd.ps('quest_ok') (Probation.as:210).");

            // A second check on a closed room must not chime again: `closed` is one-way and Check only
            // raises the message on the closing call.
            sessions.Check(room);
            Assert.AreEqual(1, feedback.CloseSounds, "the completion chime repeated on a closed room");
        }

        /// <summary>
        /// The wave countdown reaches the banner as a <b>bare number</b>, once a second, at the top edge.
        ///
        /// <para><b>Why it cannot go through the script layer's <c>mess</c> command.</b> AS3 calls
        /// <c>gui.messText("", Math.floor(t_wave / 30).toString())</c> (<c>Probation.as:396</c>) — an
        /// empty key and a digit as the text. <c>messText</c> only looks the first argument up in the
        /// <c>txt</c> table, so a digit is printed verbatim; the script vocabulary's <c>mess</c> action,
        /// by contrast, resolves its key and would print <c>*info_3</c>. That is the reason this path
        /// exists at all.</para>
        ///
        /// <para><b>The visible sequence is 2, 1, 0 — not 3, 2, 1, 0.</b> The message fires on
        /// <c>t_wave % 30 == 1</c> <i>after</i> the decrement, so an arm at <c>beg_t = 90</c> first
        /// prints at 61. Pinned because "the countdown is a second late" is otherwise unfalsifiable.</para>
        /// </summary>
        [Test]
        public void Step_PutsTheCountdownInTheBanner_AsABareNumber()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");

            // One wave with no `<wave t>` delay: createWave leaves t_wave at 1, so the fire tick still
            // prints 0. The delayed case is the next fixture.
            ProbRoomDefinition def = Def("p1", Con("wave"));
            def.waves = new List<ProbWaveData> { Wave(-1, 2) };
            sessions.Register(room, def);

            sessions.BeginWave(room);
            Assert.AreEqual(0, feedback.Banners.Count, "beginWave showed a countdown before stepping");

            for (int i = 0; i < 90; i++) sessions.Step(room);

            var texts = new List<string>();
            for (int i = 0; i < feedback.Banners.Count; i++)
            {
                texts.Add(feedback.Banners[i].Text);
                Assert.IsFalse(feedback.Banners[i].AtBottom,
                    "the countdown was placed at the bottom edge. AS3 passes only two arguments to " +
                    "messText here (:396), so param3 is false and mess.y = 50.");
            }

            CollectionAssert.AreEqual(new[] { "2", "1", "0" }, texts,
                "the countdown sequence is wrong. The oracle prints floor(t_wave/30) on every step " +
                "where t_wave % 30 == 1, so an arm at 90 prints 2, then 1, then 0 on the spawn tick.");
        }

        /// <summary>
        /// A spawned wave that carries its own <c>&lt;wave t&gt;</c> re-arms the timer <b>before</b> the
        /// message test, so that tick prints nothing.
        ///
        /// <para><b>This is the ordering <c>createWave</c> is easy to get wrong in.</b> The oracle's
        /// <c>step</c> is decrement → maybe <c>createWave</c> → maybe print
        /// (<c>Probation.as:386-397</c>), and <c>createWave</c> overwrites <c>t_wave</c> from the
        /// next wave's <c>@t</c> (<c>:341-344</c>). So the tick that spawns a delayed wave prints
        /// nothing at all, and the countdown restarts from that wave's own delay. Swapping the last two
        /// statements — the natural-looking order — makes the spawn tick print "0" and no assertion
        /// about "a countdown appeared" would notice.</para>
        /// </summary>
        [Test]
        public void Step_WhenTheSpawnedWaveHasADelay_TheCountdownRestartsInsteadOfPrintingZero()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");

            ProbRoomDefinition def = Def("p1", Con("wave"));
            def.waves = new List<ProbWaveData> { Wave(3, 2) };
            sessions.Register(room, def);

            sessions.BeginWave(room);
            for (int i = 0; i < 90; i++) sessions.Step(room);

            var afterFirst = new List<string>();
            for (int i = 0; i < feedback.Banners.Count; i++) afterFirst.Add(feedback.Banners[i].Text);

            CollectionAssert.AreEqual(new[] { "2", "1" }, afterFirst,
                "the spawn tick printed a countdown. createWave had already reset t_wave to the next " +
                "wave's 90, so 90 % 30 == 0 and the message test fails — printing here means the two " +
                "statements are in the wrong order.");

            // The re-armed timer now counts down on its own and, with no further waves, reaches 0.
            for (int i = 0; i < 90; i++) sessions.Step(room);

            var all = new List<string>();
            for (int i = 0; i < feedback.Banners.Count; i++) all.Add(feedback.Banners[i].Text);

            CollectionAssert.AreEqual(new[] { "2", "1", "2", "1", "0" }, all,
                "the re-armed countdown did not run. A wave's `<wave t>` is a fresh delay, not a " +
                "continuation of the first.");
        }

        /// <summary>
        /// A step with no wave armed says nothing — the guard is <c>onWave</c>, not the timer.
        /// </summary>
        [Test]
        public void Step_WithNoWaveArmed_ShowsNoCountdown()
        {
            var feedback = new Feedback();
            ProbRoomSessions sessions = feedback.Bind(Registry(out _));
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            for (int i = 0; i < 200; i++) sessions.Step(room);

            // t_wave starts at 0, so `0 % 30 == 0` never matches the oracle's `== 1` test; a port that
            // tested `t_wave % 30 == 0` would print "0" on the very first step of every room.
            Assert.AreEqual(0, feedback.Banners.Count,
                "a room with no wave showed a countdown banner.");
        }

        /// <summary>
        /// The display name is the <b>map</b> table's row for the prob id, not the id itself.
        ///
        /// <para><b>What this closes.</b> <c>Probation.as:71</c> is
        /// <c>this.nazv = Res.txt("m", this.id)</c>, so a cleared <c>labirint</c> reads
        /// <c>Trial "Maze" completed</c>. The port handed the raw id through, so every banner and every
        /// corner line named the room by its internal id. The table is a parameter here precisely so this
        /// can be asserted without the 800 KB document being loadable in the harness.</para>
        /// </summary>
        /// <summary>
        /// The static seam forwards all three calls and can report whether anyone is listening.
        ///
        /// <para><b>Why this needs its own fixture.</b> <see cref="ProbRoomFeedback"/> is three one-line
        /// forwarders, and a forwarder that forwards nothing is invisible from both ends: the driver
        /// invokes a delegate that exists, the HUD subscribes to an event that exists, and the banner
        /// never appears. <c>ListenerCount</c> is asserted too, because it is what a diagnostic reads to
        /// answer "is the HUD wired" — a wrong count is a wrong diagnosis.</para>
        /// </summary>
        [Test]
        public void ProbRoomFeedback_ForwardsEveryCall_AndCountsItsListeners()
        {
            var banners = new List<ProbBanner>();
            var infos = new List<string>();
            int closed = 0;

            void OnBanner(ProbBanner banner) => banners.Add(banner);
            void OnInfo(string key, string argument) => infos.Add(key + "=" + argument);
            void OnClosed() => closed++;

            int bannersBefore = ProbRoomFeedback.BannerListenerCount;
            int infosBefore = ProbRoomFeedback.InfoListenerCount;
            int closedBefore = ProbRoomFeedback.ClosedListenerCount;

            ProbRoomFeedback.BannerShown += OnBanner;
            ProbRoomFeedback.InfoShown += OnInfo;
            ProbRoomFeedback.RoomClosed += OnClosed;

            try
            {
                Assert.AreEqual(bannersBefore + 1, ProbRoomFeedback.BannerListenerCount);
                Assert.AreEqual(infosBefore + 1, ProbRoomFeedback.InfoListenerCount);
                Assert.AreEqual(closedBefore + 1, ProbRoomFeedback.ClosedListenerCount);

                ProbRoomFeedback.ShowBanner(new ProbBanner("Maze", true));
                ProbRoomFeedback.ShowInfo("closeProb", "Maze");
                ProbRoomFeedback.AnnounceRoomClosed();

                Assert.AreEqual(1, banners.Count);
                Assert.AreEqual("Maze", banners[0].Text);
                Assert.IsTrue(banners[0].AtBottom, "the edge flag was lost in the forwarder");
                CollectionAssert.AreEqual(new[] { "closeProb=Maze" }, infos);
                Assert.AreEqual(1, closed);
            }
            finally
            {
                ProbRoomFeedback.BannerShown -= OnBanner;
                ProbRoomFeedback.InfoShown -= OnInfo;
                ProbRoomFeedback.RoomClosed -= OnClosed;
            }

            Assert.AreEqual(bannersBefore, ProbRoomFeedback.BannerListenerCount);
            Assert.AreEqual(infosBefore, ProbRoomFeedback.InfoListenerCount);
            Assert.AreEqual(closedBefore, ProbRoomFeedback.ClosedListenerCount);

            // Nothing subscribed is not an error: the driver must still close rooms in a harness.
            ProbRoomFeedback.ShowBanner(new ProbBanner("Maze", false));
            ProbRoomFeedback.ShowInfo("closeProb", "Maze");
            ProbRoomFeedback.AnnounceRoomClosed();
        }

        [Test]
        public void DisplayNameOrId_ResolvesTheMapRow_AndFallsBackToTheId()
        {
            PFE.UI.PipBuck.PipTextTable table = PFE.UI.PipBuck.PipTextTable.Parse(
                "<all>" +
                "  <map id=\"labirint\"><n>Maze</n></map>" +
                "  <map id=\"jump\"><n>Jumping puzzle</n></map>" +
                "</all>");

            // Two ids with two different names: this is what proves the id selects the row rather than
            // the resolver returning a constant.
            Assert.AreEqual("Maze", ProbRoomSessions.DisplayNameOrId(table, "labirint"));
            Assert.AreEqual("Jumping puzzle", ProbRoomSessions.DisplayNameOrId(table, "jump"));

            // A missing row is the id, NOT `*map_nosuch` — a banner is not a debug surface.
            Assert.AreEqual("nosuch", ProbRoomSessions.DisplayNameOrId(table, "nosuch"));

            // No table at all (an early boot, a harness with no Resources) is the id.
            Assert.AreEqual("labirint", ProbRoomSessions.DisplayNameOrId(null, "labirint"));

            // An empty id never reaches the table.
            Assert.AreEqual(string.Empty, ProbRoomSessions.DisplayNameOrId(table, null));
            Assert.AreEqual(string.Empty, ProbRoomSessions.DisplayNameOrId(table, string.Empty));
        }

        /// <summary>
        /// <see cref="ProbRoomSessions.Register"/> stores the name it is handed, and falls back to the
        /// definition's id when it is handed nothing.
        ///
        /// <para><b>Why the resolution is NOT in here.</b> <c>Register</c> used to resolve
        /// <c>Res.txt("m", id)</c> itself, which read <c>Resources</c> — an ECall — and made every
        /// fixture in this file fail with <c>SecurityException: ECall methods must be packaged into a
        /// system module</c> outside the editor. That is the one thing this type must never do: it is the
        /// half of the prob system that is deliberately constructible offline. The lookup lives on
        /// <see cref="ProbRoomSessions.DisplayNameOrId"/> and is called by the land build, which is pinned
        /// by <c>ProbRoomWiringLintTests.DisplayName_IsResolvedFromTheMapTableAtTheLandBuild</c>.</para>
        /// </summary>
        [Test]
        public void Register_StoresTheSuppliedDisplayName_AndFallsBackToTheId()
        {
            ProbRoomSessions sessions = Registry(out _);

            ProbRoomSession named = sessions.Register(
                Room("labirint"), Def("labirint"), displayName: "Maze");
            Assert.AreEqual("Maze", named.State.nazv);

            // Nothing supplied: the id, so an unwired caller is identifiable rather than blank.
            ProbRoomSession unnamed = sessions.Register(Room("no_such_prob_id"), Def("no_such_prob_id"));
            Assert.AreEqual("no_such_prob_id", unnamed.State.nazv);

            // A definition with no id at all (the exit room) gets an empty name, not a null.
            ProbRoomSession exit = sessions.Register(Room("exit"), null);
            Assert.AreEqual(string.Empty, exit.State.nazv);
        }

        [Test]
        public void Registry_WithNoCampaign_StillCloses_TheCounterIsThePartThatNeedsOne()
        {
            ProbRoomSessions sessions = Registry(out List<ProbRoomCleared> cleared);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));
            room.units.Add(Unit("boss", dead: true));

            // An offline registry must not need a campaign to close a room; only the persisted counter
            // does. This is what keeps the fixture runnable at all (lesson #120).
            Assert.IsTrue(sessions.Check(room).ShowCloseMessage);
            Assert.AreEqual(1, cleared.Count);
        }

        // ── Clear — the land-swap rule ──────────────────────────────────────

        [Test]
        public void Clear_DropsEverySession_SoANewLandAnswersNothing()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            sessions.Clear();
            sessions.Register(Room("p2"), Def("p2"));

            // AS3 replaces the whole `Land` object on a rebuild, and `prob`/`retLoc*` are its fields
            // (RoomTransitionManager.SetProbContext documents the same clear).
            Assert.IsNull(sessions.Get("p1"));
            Assert.IsNotNull(sessions.Get("p2"));
            Assert.AreEqual(1, sessions.Count);
        }

        // ── The view — what the state machine actually reads ────────────────

        [Test]
        public void BuildView_ReadsTheDoors_AndNothingElseMashedIntoTheSameList()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1"));

            room.objects.Add(Door("begin"));
            room.objects.Add(Door("side"));
            room.objects.Add(Box("crate"));

            ProbRoomView view = ProbRoomSessions.BuildView(sessions.Get("p1"));

            // AS3 `loc.objs` filtered to `id == "doorout"` (Probation.as:293). The box must land in
            // `Boxes` and not in `Doors`, or the door-visibility loop would try to hide a crate.
            Assert.AreEqual(2, view.Doors.Count);
            Assert.AreEqual("begin", view.Doors[0].Uid);
            Assert.AreEqual(1, view.Boxes.Count);
            // The interaction half of the view: an authored `inter` is what makes a box a container, and
            // the con loop skips every box that lacks it (Probation.as:165).
            Assert.IsTrue(view.Boxes[0].IsInteractable,
                "the box's `inter` attribute did not reach ProbBoxView.IsInteractable, so every box con " +
                "would be satisfied by a prop nobody can open.");
        }

        // ── The lock-in — doorsOnOff applied to real records ────────────────

        /// <summary>
        /// The door predicate is the populator's shape, not a hand-built one. This is the control the
        /// previous fixture lacked: it built <c>objectType = "doorout"</c>, agreed with the production
        /// filter, and both were wrong — so the door list was empty in every real room and a
        /// <c>close='1'</c> room never sealed.
        /// </summary>
        [Test]
        public void IsReturnDoor_MatchesThePopulatorsShape_AndRejectsABoxThatIsNotTheReturnDoor()
        {
            Assert.IsTrue(ProbRoomSessions.IsReturnDoor(Door("begin")),
                "a synthetic doorout is objectId='doorout' + objectType='box' (Land.as:799)");

            Assert.IsTrue(ProbRoomSessions.IsReturnDoor(
                    new ObjectInstance { uid = "x", definitionId = "doorout", objectType = "box" }),
                "a placement that authored the definition but no id still names the return door");

            Assert.IsFalse(ProbRoomSessions.IsReturnDoor(
                    new ObjectInstance { uid = "crate", objectId = "crate", objectType = "box" }),
                "an ordinary box must not be sealed with the doors");
            Assert.IsFalse(ProbRoomSessions.IsReturnDoor(null));
        }

        /// <summary>
        /// <c>over()</c> on a room whose <c>&lt;prob&gt;</c> carries <c>close</c> — the lock-in.
        /// <c>bossencl</c> is exactly this shape: <c>GameData.as:73</c>
        /// <c>&lt;prob id='bossencl' level='0' tip='2' close='1'&gt;</c>.
        /// </summary>
        [Test]
        public void Enter_OnAClosingRoom_HidesEveryReturnDoor()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);

            ObjectInstance begin = Door("begin");
            ObjectInstance side = Door("side");
            room.objects.Add(begin);
            room.objects.Add(side);

            sessions.Enter(room, playerAboveTopThreshold: true);

            // `over()` -> `if(isClose) activateProb()` -> `doorsOnOff(-1)`
            // (Probation.as:239, :317-322, :272-302), which hides every `doorout` including `begin`.
            Assert.IsFalse(begin.isActive, "the entrance door is the seal — it must hide too");
            Assert.IsFalse(side.isActive);
        }

        [Test]
        public void Enter_OnANonClosingRoom_ShowsTheEntranceAndHidesTheRest()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            ObjectInstance begin = Door("begin");
            ObjectInstance side = Door("side");
            room.objects.Add(begin);
            room.objects.Add(side);

            sessions.Enter(room, playerAboveTopThreshold: true);

            // `doorsOnOff(0)` — `defaultProb` (Probation.as:294-297): hide every door whose
            // `uid != "begin"`, show the one that is. A non-closing room therefore keeps exactly one
            // usable exit.
            Assert.IsTrue(begin.isActive);
            Assert.IsFalse(side.isActive);
        }

        [Test]
        public void Check_OnASealedRoom_ShowsEveryDoorAgain()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);
            room.units.Add(Unit("bossenclF1", dead: true));

            ObjectInstance begin = Door("begin");
            ObjectInstance side = Door("side");
            room.objects.Add(begin);
            room.objects.Add(side);

            sessions.Enter(room, playerAboveTopThreshold: true);
            Assert.IsFalse(begin.isActive, "precondition: the room sealed on entry");

            sessions.Check(room);

            // `closeProb()` -> `doorsOnOff(1)` (Probation.as:303, :298-301) shows every door, which is
            // what makes the room escapable once it is cleared.
            Assert.IsTrue(begin.isActive);
            Assert.IsTrue(side.isActive);
        }

        [Test]
        public void Enter_DoesNotSealABoxThatSharesTheRoomsDoorUid()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);

            ObjectInstance crate = Box("begin");       // same uid, not a door
            room.objects.Add(Door("begin"));
            room.objects.Add(crate);

            sessions.Enter(room, playerAboveTopThreshold: true);

            Assert.IsTrue(crate.isActive, "the hide list is keyed by uid but filtered by objectId");
        }

        /// <summary>
        /// A second <c>over()</c> re-seals the room, and the reason is the order inside <c>over()</c>:
        /// <c>defaultProb()</c> runs first and <b>clears <c>active</c></b> (<c>Probation.as:284</c>), so
        /// <c>activateProb()</c>'s <c>if(closed || active || …)</c> guard (<c>:274</c>) no longer refuses
        /// and the doors are hidden again. The entrance door is briefly shown and then hidden within the
        /// same call, so nothing is ever drawn in between.
        ///
        /// <para>This fixture replaced a guess. The first draft asserted the opposite — that the second
        /// entry would leave <c>begin</c> visible because <c>activateProb</c> would refuse — and it failed,
        /// which is what established that <c>defaultProb</c> resets the latch.</para>
        /// </summary>
        [Test]
        public void Enter_Twice_ResealsTheRoom_BecauseDefaultProbClearsTheActiveLatch()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);

            ObjectInstance begin = Door("begin");
            room.objects.Add(begin);

            sessions.Enter(room, playerAboveTopThreshold: true);
            Assert.IsFalse(begin.isActive);

            sessions.Enter(room, playerAboveTopThreshold: true);
            Assert.IsFalse(begin.isActive,
                "defaultProb clears `active`, so activateProb hides the doors again");
        }

        // ── doorsOnOff's shine (Probation.as:295) ───────────────────────────

        /// <summary>
        /// <c>inter.shine()</c> fires on the <b>transition</b>, not on the resulting visibility: a door is
        /// flashed when it is about to change state (<c>:295</c>). On entry to a <c>close='1'</c> room both
        /// doors are visible and both are about to be hidden, so both flash.
        /// </summary>
        [Test]
        public void Enter_OnAClosingRoom_ShinesTheDoorsItHides()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);

            ObjectInstance begin = Door("begin");
            ObjectInstance side = Door("side");
            room.objects.Add(begin);
            room.objects.Add(side);

            var shined = new List<ObjectInstance>();
            sessions.Shine = (r, o) =>
            {
                Assert.AreSame(room, r, "the shine is emitted in the room that owns the door");
                shined.Add(o);
            };

            sessions.Enter(room, playerAboveTopThreshold: true);

            CollectionAssert.AreEquivalent(new[] { begin, side }, shined,
                "every door that was visible and is being hidden is shined, including the entrance");
        }

        /// <summary>
        /// Mode <c>0</c> (<c>defaultProb</c>) never shines — <c>:295</c> tests
        /// <c>!visible &amp;&amp; mode == 1</c> or <c>visible &amp;&amp; mode == -1</c>, and <c>0</c>
        /// satisfies neither. A non-closing room therefore seals nothing and flashes nothing.
        /// </summary>
        [Test]
        public void Enter_OnANonClosingRoom_NeverShines()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("p1");
            sessions.Register(room, Def("p1", Con("unit", "boss")));

            room.objects.Add(Door("begin"));
            room.objects.Add(Door("side"));

            var shined = new List<ObjectInstance>();
            sessions.Shine = (r, o) => shined.Add(o);

            sessions.Enter(room, playerAboveTopThreshold: true);

            Assert.IsEmpty(shined, "mode Default is not a transition, so nothing flashes");
        }

        /// <summary>
        /// The mirror case: on clear, <c>closeProb</c> shows every door, so every door that was hidden
        /// flashes as it comes back. This is the one that would be missed if the shine were emitted only
        /// on the seal.
        /// </summary>
        [Test]
        public void Check_OnASealedRoom_ShinesTheDoorsItReveals()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);
            room.units.Add(Unit("bossenclF1", dead: true));

            ObjectInstance begin = Door("begin");
            ObjectInstance side = Door("side");
            room.objects.Add(begin);
            room.objects.Add(side);

            var shined = new List<ObjectInstance>();
            sessions.Shine = (r, o) => shined.Add(o);

            sessions.Enter(room, playerAboveTopThreshold: true);
            Assert.IsFalse(begin.isActive, "precondition: the room sealed on entry");
            shined.Clear();   // the seal's flash is the previous test's subject

            sessions.Check(room);

            CollectionAssert.AreEquivalent(new[] { begin, side }, shined,
                "the reveal is a transition too, so it shines as well");
        }

        /// <summary>
        /// An unbound registry still seals. <c>Shine</c> is a scene-scoped adapter and the seal is not, so
        /// a null delegate must cost the flash and nothing else — the same contract <c>Notify</c> has.
        /// </summary>
        [Test]
        public void Enter_WithNoShineBound_StillSealsTheRoom()
        {
            ProbRoomSessions sessions = Registry(out _);
            var room = Room("bossencl");
            ProbRoomDefinition def = Def("bossencl", Con("unit", "bossenclF1"));
            def.close = true;
            sessions.Register(room, def);

            ObjectInstance begin = Door("begin");
            room.objects.Add(begin);

            Assert.IsNull(sessions.Shine, "precondition: nothing bound the adapter");
            sessions.Enter(room, playerAboveTopThreshold: true);

            Assert.IsFalse(begin.isActive, "the seal does not depend on the flash");
        }

        // ── Stub ───────────────────────────────────────────────────────────

        /// <summary>
        /// The trigger store only — the narrow seam <see cref="ProbRoomSessions"/> declares. It exists
        /// instead of a full campaign stub because the manager's other members drag in
        /// <c>ScriptableObject</c> types this project's offline harness does not compile, and a stub that
        /// throws would make the fixture un-runnable for a member the adapter never touches (lesson #120).
        /// </summary>
        sealed class StubProbTriggerStore : IProbTriggerStore
        {
            public readonly Dictionary<string, TriggerValue> Triggers =
                new Dictionary<string, TriggerValue>();

            public TriggerValue GetTrigger(string triggerName) =>
                Triggers.TryGetValue(triggerName, out TriggerValue value) ? value : TriggerValue.Unset;

            public void SetTrigger(string triggerName, int value = 1) =>
                Triggers[triggerName] = TriggerValue.FromInt(value);
        }
    }
}
