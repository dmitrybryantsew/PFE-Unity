using System;
using System.Collections.Generic;
using System.Globalization;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Systems.Audio;
using PFE.Systems.Interaction;
using PFE.Systems.Inventory;
using PFE.Systems.Loot;
using PFE.Systems.Map.Actions;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Security;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Presenter component for in-room <b>container</b> props — the port of AS3 <c>fe.serv.Interact</c>'s
    /// container half: <c>actOsn()</c> → <c>loot()</c> (<c>Interact.as:1265-1328</c>, <c>:1960-2025</c>).
    ///
    /// <para><b>A prop is a container iff its resolved <c>cont</c> is non-empty and not <c>"empty"</c></b>
    /// — <see cref="ContainerRule"/>, never a family enum or an id list. AS3 has no container class;
    /// <c>cont != null</c> is the only switch (<c>Interact.as:1285-1288</c>). The resolved value is read
    /// placement-first (<c>:332-335</c>) then definition (<c>:210-213</c>), which
    /// <see cref="ContainerRule.ResolveCont"/> owns.</para>
    ///
    /// <para><b>Modelled on <see cref="DoorPropPresenter"/>, deliberately.</b> That class is the worked
    /// precedent for every seam here — admission (<c>RoomObjectVisualManager</c>), the trigger collider
    /// the cursor probe needs, <c>CanInteract</c>'s reach guard, the per-frame press guard, and
    /// <c>IHoldInteractable</c>. The only differences are the verb (roll instead of toggle) and the end
    /// state (<c>runtimeState.lootState</c> instead of <c>isOpen</c>).</para>
    ///
    /// <para><b>Opening ejects; there is no loot window.</b> AS3's container interaction spills the
    /// rolled items onto the floor as <c>fe.loc.Loot</c> props and the box becomes permanently dead
    /// (<c>setAct("loot", n)</c>, <c>:834-844</c>). The port does the same through
    /// <see cref="WorldItemPickup.Spawn"/> — a grid-loot UI would be something the oracle does not
    /// have.</para>
    /// </summary>
    [RequireComponent(typeof(BoxCollider2D))]
    public sealed class ContainerPropPresenter : MonoBehaviour, IInteractable, IHoldInteractable, IHoldInteractableForUser, IInteractableName, ISecurityObject
    {
        /// <summary>How close the player must be — AS3 <c>World.w.actionDist</c>, shared with the
        /// player's own target search so the two cannot disagree.</summary>
        public const float ActionReach = WorldConstants.ACTION_REACH;

        /// <summary>
        /// <b>Removed: the eject scatter.</b> It existed only because the port had no falling-loot model,
        /// so a burst of items would otherwise have stacked on one point. Every item is now spawned at the
        /// container's own position and lobbed by <c>LootFallRules.JumpVelocity</c>, which is the oracle's
        /// own mechanism (<c>LootGen.newLoot</c> → <c>new Loot(..., jump = true)</c>, <c>LootGen.as:293</c>),
        /// so the spread comes from the throw. If loot ever starts landing in a neat pile again, this is
        /// the note that says where the spread used to come from.
        /// </summary>
        private RoomInstance _room;
        private ObjectInstance _objectInstance;
        private MapObjectVisualDefinition _visual;
        private SpriteRenderer _renderer;
        private BoxCollider2D _triggerCollider;

        /// <summary>
        /// The service the open click and the ejected loot's landing samples play through — thread E,
        /// replacing the retired <c>SoundBus.Current</c>. Handed in by
        /// <see cref="RoomObjectVisualManager"/> at admission; null is the soundless-scene answer.
        /// </summary>
        private ISoundService _soundService;

        /// <summary>
        /// The room's trigger/script host, handed in by <see cref="RoomObjectVisualManager"/> at
        /// admission. Used for the <c>actOsn()</c> tail: <c>scrTouch</c> before the security gate
        /// (<c>Interact.as:901-905</c>) and <c>scrAct</c> after <c>prob.check()</c> (:1323-1325).
        /// Null in an offline fixture simply skips both.
        /// </summary>
        private AreaTriggerSystem _triggerSystem;

        private ObjectActionDispatcher _objectActions;

        /// <summary>
        /// The <c>allact</c> dispatcher — AS3 <c>Interact.actOsn()</c>'s <c>this.allAct()</c>
        /// (<c>Interact.as:1315-1318</c>). Built lazily with the same scene composition the door uses
        /// (<see cref="DoorPropPresenter.CreateSceneDispatcher"/>), so both presenters run the whole
        /// adapted <c>allact</c> chain, including the tagged broadcast. Settable so a test or the
        /// manager can hand in the shared instance.
        /// </summary>
        public ObjectActionDispatcher ObjectActions
        {
            get
            {
                if (_objectActions == null)
                {
                    _objectActions = DoorPropPresenter.CreateSceneDispatcher();
                }

                return _objectActions;
            }
            set => _objectActions = value;
        }

        private int _lastInteractFrame = -1;

        /// <summary>
        /// Every live presenter keyed by its <see cref="ObjectInstance"/> — the lookup the host-side
        /// interact sink uses to run a peer's admitted open: the sink has the room's data objects, and
        /// the open logic lives on this component, so the map between them has to exist somewhere.
        /// Registration happens in <see cref="Initialize"/>; <see cref="OnDestroy"/> unregisters only
        /// when THIS instance is still the registered value, so a rebuilt room's new presenter is not
        /// yanked out by its predecessor's teardown.
        /// </summary>
        private static readonly Dictionary<ObjectInstance, ContainerPropPresenter> Presenters =
            new Dictionary<ObjectInstance, ContainerPropPresenter>();

        /// <summary>The live presenter drawing <paramref name="obj"/>, or false when the object's room
        /// visuals were never built in this process (the host refuses the open with a named reason).</summary>
        public static bool TryGetPresenter(ObjectInstance obj, out ContainerPropPresenter presenter)
        {
            if (obj == null)
            {
                presenter = null;
                return false;
            }
            return Presenters.TryGetValue(obj, out presenter) && presenter != null;
        }

        private void OnDestroy()
        {
            if (_objectInstance == null) return;
            ContainerPropPresenter registered;
            if (Presenters.TryGetValue(_objectInstance, out registered) && ReferenceEquals(registered, this))
            {
                Presenters.Remove(_objectInstance);
            }
        }

        /// <summary>
        /// The sound this container makes when it opens — AS3 <c>Box.sndOpen</c>, read off the definition
        /// row's <c>@open</c> (<c>Box.as:242</c>, played at <c>:510-513</c>). Null when the row has none.
        ///
        /// <para><b>It was silent, and the data was there all along.</b> <c>chest.asset</c> ships
        /// <c>open: metal_open</c> inside its <c>legacyAttributes</c>; nothing read it. The whole family of
        /// ids the oracle references (<c>metal_open</c>, <c>wood_open</c>, <c>safe_open</c>,
        /// <c>small_open</c>, <c>metal_door_open</c>, <c>wood_door_open</c>) already resolves in
        /// <c>SoundCatalog</c>, so this needed no importer run and no new content.</para>
        /// </summary>
        public string OpenSoundId { get; private set; }

        /// <summary>
        /// The resolved <c>cont</c> for this prop — <see cref="ContainerRule.ResolveCont"/> of the
        /// placement's value over the definition's. Cached because it cannot change while the room lives.
        /// </summary>
        public string ResolvedCont { get; private set; } = string.Empty;

        public RoomInstance Room => _room;
        public ObjectInstance ObjectInstance => _objectInstance;

        /// <summary>Whether this prop is a container at all — AS3 <c>cont != null</c>.</summary>
        public bool IsContainer => ContainerRule.IsContainer(ResolvedCont);

        /// <summary>
        /// Whether this container has already been emptied — AS3 <c>cont == "empty"</c>, which the port
        /// models as <c>runtimeState.lootState &gt; 0</c> (<c>setAct("loot", n)</c> writes both,
        /// <c>Interact.as:840</c>), because <c>lootState</c> is the value that is serialised
        /// (<c>RoomStateSnapshot</c>) and the value the frame chooser already reads
        /// (<c>RoomObjectVisualManager.ResolveFrameIndex</c>).
        /// </summary>
        public bool IsLooted => _objectInstance?.runtimeState != null && _objectInstance.runtimeState.lootState > 0;

        /// <summary>
        /// The HUD prompt. "Open" while there is something to open, empty once looted — AS3
        /// <c>update()</c> (<c>Interact.as:672</c>, <c>:777-780</c>). The "empty" state string is a
        /// separate presentation concern (D12), not this label.
        ///
        /// <para><b>A locked container says so.</b> AS3 writes <c>actionText</c> from
        /// <c>lock</c>/<c>lockTip</c> before it ever reaches the open/close branch
        /// (<c>Interact.as:732-776</c>), so a safe reads "Pick lock" and a mined crate reads "Defuse".
        /// Leaving this as "Open" would let the player press and watch nothing happen.</para>
        /// </summary>
        public string ActionText
        {
            get
            {
                if (!Admits(IsContainer, IsLooted)) return string.Empty;

                string locked = SecurityGate.Prompt(_objectInstance, _room, null);
                if (locked != null) return locked;

                return "Open";
            }
        }

        /// <summary>
        /// The container's display name — AS3 <c>celObj.nazv</c>, the first line of the world-anchored
        /// interaction prompt. Resolved through the Oracle's <c>obj</c>/<c>map</c> localisation tables
        /// with placement <c>name</c>/<c>prob</c> overrides (<c>Box.as:256-376</c>).
        /// </summary>
        public string DisplayName => ResolveDisplayName(_objectInstance, PfeTextTableProvider.Shared);

        public static string ResolveDisplayName(ObjectInstance obj, PipTextTable text)
        {
            return MapObjectNameResolver.Resolve(
                obj,
                obj != null ? obj.definition : null,
                text);
        }

        /// <summary>Frames the action key must be held — AS3 <c>Interact.t_action</c>, authored as
        /// <c>time</c>. Almost every container authors none, so this is 0 and it acts on the press.
        ///
        /// <para><b>A locked container always has a hold.</b> AS3 adds the pick duration to the authored
        /// one (<c>UnitPlayer.as:1976</c>), so a safe with no <c>time</c> still takes a full second per
        /// attempt. See <c>DoorPropPresenter.HoldFrames</c> for the same reasoning.</para></summary>
        public int HoldFrames
        {
            get
            {
                return HoldFramesFor(SecurityRuntime.PlayerObject);
            }
        }

        /// <summary>
        /// The hold duration computed from <paramref name="user"/>'s own lock-pick time — AS3
        /// <c>t_action = inter.t_action + pers.getLockPickTime(lock, tip)</c>
        /// (<c>UnitPlayer.as:1976</c>). The property above has no user and falls back to the local
        /// player; the interact path uses this overload so a remote peer's lock uses the peer's sheet.
        /// </summary>
        public int HoldFramesFor(GameObject user)
        {
            int authored = _objectInstance != null ? _objectInstance.GetHoldFrames() : 0;
            return authored + SecurityGate.ExtraHoldFrames(_objectInstance, _room, user);
        }

        /// <summary>The container's own world position — the hold's range guard and the eject origin.</summary>
        public Vector3 WorldPosition => transform.position;

        public void Initialize(
            RoomInstance room,
            ObjectInstance obj,
            MapObjectVisualDefinition visual,
            SpriteRenderer renderer,
            ISoundService soundService = null,
            AreaTriggerSystem triggerSystem = null,
            ObjectActionDispatcher objectActions = null)
        {
            _room = room;
            _objectInstance = obj;
            _visual = visual;
            _renderer = renderer;
            _soundService = soundService;
            _triggerSystem = triggerSystem;
            _objectActions = objectActions;

            ResolvedCont = ContainerRule.ResolveCont(
                obj?.GetAttribute("cont", null),
                obj?.definition != null ? obj.definition.containerId : null);

            OpenSoundId = MapObjectSoundRule.OpenSound(obj?.definition?.legacyAttributes);

            if (obj != null)
            {
                Presenters[obj] = this;
            }

            _triggerCollider = GetComponent<BoxCollider2D>();
            if (_triggerCollider != null)
            {
                _triggerCollider.isTrigger = true;
                ConfigureCollider();
            }
        }

        /// <summary>
        /// Whether the player may work this container. The shape test (is it a container, is it already
        /// looted) is split out so a test can assert it without a scene, exactly as
        /// <c>DoorPropPresenter.AdmitsPlayerInteraction</c> is.
        /// </summary>
        public static bool Admits(bool isContainer, bool isLooted) => isContainer && !isLooted;

        public bool CanInteract(GameObject user)
        {
            if (!Admits(IsContainer, IsLooted)) return false;
            if (user == null) return false;

            float dist = Vector2.Distance(transform.position, user.transform.position);
            return dist <= ActionReach;
        }

        /// <summary>
        /// Open the container: roll its table, eject the results, and mark it looted. Called by the
        /// player's interaction path — this component reads no input (same ownership split as the door).
        ///
        /// <para><b>A joined client does not open locally.</b> When this process is a network client
        /// (<see cref="SimAuthorityContext.PeerRole"/>), the local roll is replaced by a latch: the press
        /// is recorded on <see cref="SimInteractCommandLatch"/> and rides the next
        /// <c>PlayerCommand</c> as the <c>InteractPressed</c> edge, the host runs the one authoritative
        /// open, and the drops come back through <c>SimRoomDelta.DroppedItems</c>. Running the roll here
        /// too would spawn a second copy of the chest on the client. The suppression lives HERE (not in
        /// the controller) because all three paths — the E-key press, the click path and the
        /// hold-completion — converge on this method.</para>
        ///
        /// <para><b>Suppression requires a wire-addressable container.</b> The host keys containers by
        /// <c>(RoomKey(room.id), spawnIndex)</c>; an object with a negative spawnIndex never went
        /// through <c>RoomInstance.AddObject</c> and cannot be addressed, so it keeps its local
        /// behaviour rather than eating the press.</para>
        /// </summary>
        public void Interact(GameObject user)
        {
            if (!Admits(IsContainer, IsLooted)) return;

            // Guarded per frame for the same reason the door is: the press can arrive twice (the
            // MessagePipe subscription and the direct poll), and a second roll on the same frame would
            // double the loot.
            if (Time.frameCount == _lastInteractFrame) return;
            _lastInteractFrame = Time.frameCount;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client
                && _room != null && !string.IsNullOrEmpty(_room.id)
                && _objectInstance != null && _objectInstance.spawnIndex >= 0)
            {
                SimInteractCommandLatch.Raise(
                    PFE.Sim.State.SimSnapshotProjectionRules.RoomKey(_room.id),
                    _objectInstance.spawnIndex);
                return;
            }

            PerformOpen(user);
        }

        /// <summary>
        /// The host-side network entry: run the authoritative open for a peer's admitted interact
        /// request. The sink has already refused everything this method could trip on (unknown room,
        /// wrong room, missing object, not a container, already looted, locked); the re-check of
        /// <see cref="Admits"/> is the idempotency guard that keeps a duplicated edge from re-rolling a
        /// chest that was opened a frame ago.
        ///
        /// <para><b>There is no local user.</b> The peer's body on the host carries no inventory or perk
        /// sheet — the peer's stats live on the client's machine — so the roll resolves definitions
        /// through the published static seams and runs with <c>ctx.Pers == null</c> (perk-dependent
        /// branches simply do not fire for remote opens; recorded as a slice-1 gap). Returns whether
        /// the open ran, so the sink's applied/refused counters stay honest.</para>
        /// </summary>
        /// <summary>
        /// Open this container on behalf of a REMOTE peer, with that peer's own sheet.
        ///
        /// <para><b>Why the user is passed instead of null.</b> The host used to open with no user,
        /// because a peer's inventory and perks live on another machine — so every perk- and
        /// skill-dependent branch (the lock roll, the mine defusal) fell back to
        /// <c>SecurityRuntime.ReadActor(null)</c>'s unknown-actor defaults. Once the peer announces a
        /// loadout the host builds a real <c>CharacterStats</c> on their body, and passing it makes
        /// those rolls use the character who actually pressed the key. A null user still means "no
        /// sheet", which is the old behaviour and remains correct for a peer who never announced.</para>
        /// </summary>
        public bool InteractHost(GameObject user = null)
        {
            if (!Admits(IsContainer, IsLooted)) return false;

            PerformOpen(user);
            return true;
        }

        private void PerformOpen(GameObject user)
        {
            // AS3 `Interact.act()` opens with the touch script (`if(this.scrTouch) { ...; return; }`,
            // Interact.as:901-905) BEFORE the mine/lock gate. The latch in AreaTriggerSystem makes it
            // one-shot, so the away room's wallsafe plays its cutscene on press one and loots on
            // press two.
            if (_triggerSystem != null && _triggerSystem.TryHandleTouchScript(_room, _objectInstance))
            {
                return;
            }

            // The lock before the loot — AS3's act() resolves mine, then lock, and only then reaches
            // actOsn() → loot() (Interact.as:911-1244, :1285-1288). A failed pick must not spill the
            // contents, which is the one thing this ordering guarantees.
            SecurityGateOutcome security = SecurityGate.TryWork(user, _objectInstance, _room);

            // AS3 runs actOsn() after a successful lock check only when `at_once > 0`
            // (`:1224-1227`); otherwise this press only clears the lock and the next one loots.
            if (!SecurityGate.ShouldFallThrough(security, _objectInstance))
            {
                return;
            }

            RunActOsn(user);
        }

        /// <summary>
        /// The container's <c>actOsn()</c> (<c>Interact.as:1265-1328</c>) without the security gate:
        /// roll and spill the contents, then run the <c>allact</c> broadcast, <c>prob.check()</c> and
        /// the inline script. Used by <see cref="PerformOpen"/> and by the <c>hack</c>/bypass command
        /// path when the object is <c>once</c>.
        /// </summary>
        public void RunActOsnFromCommand(GameObject user = null)
        {
            RunActOsn(user);
        }

        private void RunActOsn(GameObject user)
        {
            // ── The contents come from THIS container's identity ─────────────────────────────────
            //
            // `(roomKey, spawnIndex)` is the same pair `SimRoomDelta.RoomHash` names the room with,
            // plus the object's stable population index. Two peers therefore roll the same inventory
            // for the same chest without a handshake, and two chests in one room do not share one.
            //
            // The previous call passed only the container TYPE, so the roll came from a per-land
            // cursor: the chest in front of you held whatever the Nth container opened this land
            // happened to produce, which is not a thing any other machine could reproduce.
            LootContext ctx = _room != null && _objectInstance != null
                ? LootRuntime.CreateContextForContainer(
                    ResolvedCont,
                    PFE.Sim.State.SimSnapshotProjectionRules.RoomKey(_room.id),
                    _objectInstance.spawnIndex)
                : LootRuntime.CreateContext(ResolvedCont);
            if (ctx == null)
            {
                // LootRuntime has already logged why. Do NOT mark the container looted — an unready
                // runtime must not consume the container.
                return;
            }

            SecurityProfile profile = SecurityRuntime.ProfileFor(_objectInstance, _room);
            ApplyRoomDifficulty(ctx, user, profile);

            // ── The authored items come FIRST ────────────────────────────────────────────────────
            //
            // AS3 `Interact.loot()` ejects the object's own `<item>` children (`Interact.as:1973-2000`)
            // and only then rolls `cont` (`:2005-2019`). Both halves are needed and the order is
            // load-bearing: `any` is the OR of the two, and the `act` value the container ends on
            // depends on whether an *important* authored item was among them.
            //
            // This is the half that carries the campaign's first quest item. `col1` (the Cogwheel)
            // appears in NO loot table anywhere in the game — it reaches the world only through
            // `<item id="col1" imp="1"/>` on the begin land's `chest`/`wallcab`/`case`/`instr1`/
            // `instr2`/`medbox` props (186 `<item>` children across all room data). Without this call
            // those props rolled only their `cont` table, so the Cogwheel never existed and `collectHS`
            // could never be granted.
            int authored = SpillAuthoredItems(user, ctx, out bool anyImportant);

            bool anyItems = LootRoller.RollContainer(ResolvedCont, ctx);

            int spawned = SpillRolls(user, ctx) + authored;
            ReportUnmatched(ctx);

            if (!anyItems && spawned == 0)
            {
                // AS3 `itsEmpty` (Interact.as:2020-2023) — reported, not silent.
                Debug.Log($"[ContainerPropPresenter] '{ResolvedCont}' yielded nothing at " +
                          $"{transform.position.x:0.##},{transform.position.y:0.##} (itsEmpty).");
            }

            // AS3 `Interact.loot()` pays XP from the box's own `@xp` after the roll:
            // `if(!lootBroken && allDif > 0 && xp > 0) loc.takeXP(round(xp * (allDif + 1)), X, Y)`
            // (`Interact.as:2014-2018`). `allDif` is the resolved security profile's score.
            GrantContainerXp(user, profile, ctx);

            // AS3 setAct("loot", 1): saveLoot = 1, active = false, cont = "empty".
            //
            // `active = false` is deliberately NOT ported here. In the port `ObjectInstance.isActive`
            // is also the renderer's visibility flag (RoomObjectVisualManager.UpdatePresenter sets
            // `renderer.enabled = ... && obj.isActive`), so writing it would make the opened crate
            // vanish instead of showing its looted frame — the opposite of what AS3's
            // `setVisState("open")` does. The interaction gate is `lootState`, which is what
            // `ResolveFrameIndex` already reads for the looted sprite.
            //
            // The VALUE is 2, not 1, when an `imp` item was ejected — AS3 `setAct("loot", _loc5_)` where
            // `_loc5_` starts at 1 and becomes 2 (`Interact.as:1972`, `:1988-1990`, `:2024`). The port's
            // frame chooser treats any `lootState > 0` as "looted" (`ResolveFrameIndex`), so the two
            // values draw the same sprite today; 2 is stored because it is the oracle's value and
            // because `RoomStateSnapshot` round-trips it.
            _objectInstance.runtimeState.lootState = anyImportant ? 2 : 1;

            // AS3 setAct("loot", n) ends with `this.owner.setVisState("open")` (:842), and
            // `Box.setVisState` plays sndOpen on the open branch (:510-513). Played last, so a container
            // that yields nothing still clicks — the oracle's itsEmpty path reaches setAct too.
            PlayOpenSound();

            // ── The actOsn tail, in the oracle's order ──────────────────────────────────────────
            //
            // `if(Boolean(this.allact) || this.prob != null) this.allAct();` (:1315-1318) →
            // `if(this.loc.prob) this.loc.prob.check();` (:1319-1322) →
            // `if(this.scrAct) this.scrAct.start();` (:1323-1325).
            // The earlier container presenter stopped after the loot, dropping all three — which is
            // why `dataF1`'s `allact='open' allid='3'` never opened its door4s, container cons only
            // cleared on a later door press, and authored scripts never ran.
            var actionContext = new ObjectActionContext(_room, _objectInstance, user, transform.position);
            ObjectActions.Dispatch(in actionContext);

            AreaTriggerSystem.CheckProbRoomFor(_room);

            if (_triggerSystem != null && RoomObjectVisualManager.HasInteractScript(_objectInstance))
            {
                _triggerSystem.OnObjectInteracted(_room, _objectInstance);
            }
        }

        /// <summary>
        /// AS3 <c>Math.round(this.xp * (this.allDif + 1))</c>, gated on
        /// <c>!lootBroken &amp;&amp; allDif &gt; 0 &amp;&amp; xp &gt; 0</c> (<c>Interact.as:2014-2018</c>).
        /// Pure so the boundary is testable without a scene.
        /// </summary>
        public static int XpReward(float xp, int allDif, bool lootBroken)
        {
            if (lootBroken || allDif <= 0 || xp <= 0f) return 0;
            return Mathf.RoundToInt(xp * (allDif + 1f));
        }

        /// <summary>
        /// AS3 <c>this.prize ? this.allDif : 50</c> (<c>Interact.as:2013</c>). A prize container passes
        /// its own lock difficulty; an ordinary one passes the literal 50.
        /// </summary>
        public static float LootDifficulty(int allDif, bool isPrize)
        {
            return isPrize && allDif >= 0 ? allDif : 50f;
        }

        private float ReadDefinitionXp()
        {
            string raw = _objectInstance?.definition != null
                ? _objectInstance.definition.GetAttribute("xp", null)
                : null;
            if (string.IsNullOrEmpty(raw)) return 0f;
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                ? value
                : 0f;
        }

        private void GrantContainerXp(GameObject user, SecurityProfile profile, LootContext ctx)
        {
            float xp = ReadDefinitionXp();
            int allDif = profile != null ? profile.AllDif : 0;
            int amount = XpReward(xp, allDif, ctx != null && ctx.LootBroken);
            if (amount <= 0) return;

            PFE.Systems.RPG.CharacterStats stats = user != null
                ? user.GetComponent<PFE.Systems.RPG.CharacterStats>()
                : null;
            if (stats == null && user != null)
            {
                stats = user.GetComponentInParent<PFE.Systems.RPG.CharacterStats>();
            }

            if (stats == null)
            {
                Debug.LogWarning(
                    $"[ContainerPropPresenter] '{_objectInstance?.objectId}' should pay {amount} XP " +
                    "(xp×allDif), but the opener has no CharacterStats reachable — the payout was dropped.");
                return;
            }

            stats.AddXp(amount, transform.position.x, transform.position.y);
        }

        /// <summary>
        /// The open click — <c>Box.setVisState("open")</c>'s sound branch (<c>Box.as:510-513</c>).
        ///
        /// <para><b>The gate is <c>!World.w.testLoot</c>, and it is on the open branch only.</b>
        /// <see cref="MapObjectSoundRule.PlaysOnOpen"/> owns that rule; the close branch deliberately has
        /// no such gate. A scene with no <c>SoundService</c> is already silent
        /// (<see cref="_soundService"/> is null), which is the same answer the oracle gives for a prop
        /// with no <c>@open</c>.</para>
        /// </summary>
        private void PlayOpenSound()
        {
            // AS3 `World.w.testLoot` — the loot-test sweep that suppresses the click. The port has no such
            // global yet, so it is false; named here so landing the flag is one assignment, not an edit.
            const bool testLoot = false;

            if (!MapObjectSoundRule.PlaysOnOpen(OpenSoundId, testLoot)) return;

            _soundService?.Play(OpenSoundId, transform.position);
        }

        /// <summary>
        /// Ejects the container's <b>own authored</b> <c>&lt;item&gt;</c> children — the first half of
        /// AS3 <c>Interact.loot()</c> (<c>Interact.as:1973-2000</c>).
        ///
        /// <para><b>Resolution order is <c>itemTip()</c>'s, not a guess.</b> The oracle builds
        /// <c>new Item("", id, kol)</c>, whose empty tip triggers <c>Item.itemTip()</c>
        /// (<c>Item.as:314-348</c>) — which searches <c>AllData.d.item</c>, then <c>d.weapon</c>, then
        /// <c>d.armor</c>, in that order. The port's item table already contains the armour rows
        /// (they carry <c>ItemType.Equipment</c>), so <see cref="PlayerInventory.ResolveItem"/>
        /// covers the first and third, and <see cref="PlayerInventory.ResolveWeapon"/> the second.
        /// This matters for real data: <c>instr1</c> carries <c>&lt;item id="mont" kol="2"/&gt;</c> and
        /// <c>mont</c> is a <i>weapon</i>, so an item-only lookup would drop it.</para>
        ///
        /// <para><b>The two attributes, exactly.</b> <c>@kol</c> is read as
        /// <c>int(...)</c> when present and defaults to <c>1</c> when absent (<c>:1979-1986</c>) — 41 of
        /// the 186 authored rows carry one, with values 1..112. <c>@imp</c> is a <b>presence</b> test,
        /// not a value test (<c>:1977</c>, <c>:1987</c>): the oracle stores <c>Item.imp = 2</c> whenever
        /// the attribute exists, whatever it says. 100 of the 186 carry it, and every <c>col1</c> row is
        /// one of them.</para>
        ///
        /// <para><b>The scatter is the port's stand-in, as in <see cref="SpillRolls"/>.</b> The oracle
        /// hands every ejected item the same <c>X, Y</c> and lets it fall; the port has no falling-loot
        /// model, so each item gets a small deterministic offset from the loot RNG.</para>
        /// </summary>
        /// <param name="anyImportant">
        /// Whether any ejected row carried <c>@imp</c> — AS3 <c>_loc5_ == 2</c>, which becomes the
        /// container's final <c>lootState</c>.
        /// </param>
        /// <summary>
        /// Resolve an item id the way the oracle's <c>itemTip()</c> does: the interactor's own
        /// inventory first, then the published static seam (<see cref="WorldItemPickup.ItemDefinitionResolver"/>).
        /// The static fallback is what makes a host-side <b>network</b> open possible at all: the peer's
        /// body carries no <c>PlayerInventory</c> (the peer's bag lives on the client's machine), and
        /// without the seam every remote open would spill nothing. The seam is the same delegate the
        /// inventory publishes, so the two orders agree.
        /// </summary>
        private static ItemDefinition ResolveItem(GameObject user, string itemId)
        {
            PlayerInventory inventory = user != null ? user.GetComponent<PlayerInventory>() : null;
            ItemDefinition definition = inventory != null ? inventory.ResolveItem(itemId) : null;
            return definition ?? WorldItemPickup.ItemDefinitionResolver?.Invoke(itemId);
        }

        /// <summary>The weapon half of <see cref="ResolveItem"/> — the tables are disjoint, so the two
        /// resolvers can never answer for each other.</summary>
        private static WeaponDefinition ResolveWeapon(GameObject user, string weaponId)
        {
            PlayerInventory inventory = user != null ? user.GetComponent<PlayerInventory>() : null;
            WeaponDefinition definition = inventory != null ? inventory.ResolveWeapon(weaponId) : null;
            return definition ?? WorldItemPickup.WeaponDefinitionResolver?.Invoke(weaponId);
        }

        private int SpillAuthoredItems(GameObject user, LootContext ctx, out bool anyImportant)
        {
            anyImportant = false;

            if (_objectInstance?.items == null || _objectInstance.items.Count == 0) return 0;

            // No scatter and no RNG here: the spread comes from the throw (LootFallRules.JumpVelocity),
            // which is the oracle's own mechanism and is seeded through the loot stream inside the
            // pickup. `ctx.Rng` is still consumed by the roll itself, above.
            int spawned = 0;

            for (int i = 0; i < _objectInstance.items.Count; i++)
            {
                MapObjectItemData row = _objectInstance.items[i];
                if (row == null || string.IsNullOrEmpty(row.id)) continue;

                // `_loc2_ = int(_loc6_.@kol)` when present, else 1 (`Interact.as:1979-1986`).
                string kolText = row.GetAttribute("kol", null);
                int count = string.IsNullOrEmpty(kolText) ? 1 : ParseCount(kolText, row.id);

                // `if(_loc6_.@imp.length()) { _loc3_ = 2; _loc5_ = 2; }` — a presence test. An absent
                // and an empty attribute are the same answer here, which is what
                // MapObjectItemData.GetAttribute's "" default gives.
                bool important = !string.IsNullOrEmpty(row.GetAttribute("imp", null));
                if (important) anyImportant = true;

                Vector3 where = transform.position;

                // itemTip()'s order: the item table first (which holds the armour rows too), then the
                // weapon table. `mont` is the row in the shipped data that needs the second half.
                ItemDefinition itemDefinition = ResolveItem(user, row.id);
                if (itemDefinition != null)
                {
                    string fall = FallSoundFor(false, itemDefinition.legacyTip, row.id);
                    if (WorldItemPickup.Spawn(itemDefinition, count, where, autoCollect: true,
                                              jump: true, room: _room, fallSoundId: fall,
                                              soundService: _soundService) != null) spawned++;
                    continue;
                }

                WeaponDefinition weaponDefinition = ResolveWeapon(user, row.id);
                if (weaponDefinition != null)
                {
                    // A weapon is one instance with its own condition and magazine, so the count is 1
                    // whatever the row asked for — AS3 forces weapons to kol 1 (Item.as:176-178).
                    string fall = FallSoundFor(true, LootTips.Weapon, row.id);
                    if (WorldItemPickup.Spawn(weaponDefinition, 1, where, autoCollect: true,
                                              jump: true, room: _room, fallSoundId: fall,
                                              soundService: _soundService) != null) spawned++;
                    continue;
                }

                Debug.LogWarning($"[ContainerPropPresenter] '{_objectInstance.objectId}' carries " +
                                 $"<item id='{row.id}'/> but neither the item table nor the weapon " +
                                 "table resolves that id — it was not spawned. AS3 would build an " +
                                 "Item with a null xml and drop it silently (Item.itemTip).");
            }

            return spawned;
        }

        /// <summary>
        /// AS3 <c>int(_loc6_.@kol)</c>. A malformed value reads as <c>0</c> in the oracle, and
        /// <c>WorldItemPickup.Spawn</c> refuses a non-positive count — so the row would vanish with no
        /// more than that refusal's warning. Reported by id so the row is findable, then clamped to 1,
        /// which is what an absent attribute means anyway. No shipped row needs this: all 41
        /// <c>@kol</c> values in the room data are 1..112.
        /// </summary>
        private static int ParseCount(string text, string itemId)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0)
            {
                return value;
            }

            Debug.LogWarning($"[ContainerPropPresenter] <item id='{itemId}' kol='{text}'/> is not a " +
                             "positive integer; the oracle's `int()` would read 0 and spawn nothing, " +
                             "so it is clamped to 1 instead.");
            return 1;
        }

        /// <summary>
        /// Fill the room-difficulty inputs the tables scale off, from the room's
        /// <see cref="RoomDifficulty"/>, plus the two adapters the roller's remaining branches read
        /// (<c>ctx.Pers</c> and <c>ctx.Env</c>).
        ///
        /// <para><c>LocDifLevel</c> is AS3 <c>loc.locDifLevel</c>, which the port stores as
        /// <see cref="RoomDifficulty.baseDifficulty"/> — the field <c>LocationDifficultyPlanner.Apply</c>
        /// writes from <c>Land.setLocDif</c> (<c>Land.as:982-987</c>). The other three derived values
        /// (<c>lockLevel</c>, <c>mechLevel</c>, <c>weaponLevel</c>) are written by the same call, so the
        /// tables scale off real numbers rather than a hard-coded 0.</para>
        ///
        /// <para><b><c>GameStage</c>, <c>LootLimit</c> and the per-run limit store are NOT set here</b> —
        /// they are land/run scoped, so <c>LootRuntime.CreateContext</c> already filled them from the
        /// values <c>WorldBuilder.EnterLand</c> published. See <c>LootRuntime</c>.</para>
        ///
        /// <para><b><c>Pers</c> and <c>Env</c> are the D9 wiring.</b> Both were left <c>null</c> before,
        /// which is not a neutral default: with no <c>Pers</c> the <c>freel</c>/<c>barahlo</c> extra rolls
        /// never fire and money never scales by <c>capsMult × difCapsMult</c>; with no <c>Env</c> the
        /// <c>minst</c> data item, the biome arms and the <c>safe</c> bloat ambush can never be taken.
        /// The player comes from <paramref name="user"/> because that is who opened the container — the
        /// perks belong to the opener, not to the scene.</para>
        /// </summary>
        private void ApplyRoomDifficulty(LootContext ctx, GameObject user, SecurityProfile profile)
        {
            RoomDifficulty difficulty = _room?.difficulty;
            ctx.LocDifLevel = difficulty != null ? Mathf.RoundToInt(difficulty.baseDifficulty) : 0;
            ctx.WeaponLevel = difficulty != null ? difficulty.weaponLevel : 1f;

            // Interact.as:2013 — `this.prize ? this.allDif : 50`. A prize container passes its own
            // resolved lock difficulty; an ordinary one passes the literal 50, not 0.
            bool isPrize = profile != null ? profile.IsPrize : SecurityRules.ReadPrize(_objectInstance);
            ctx.AllDif = LootDifficulty(profile != null ? profile.AllDif : -1, isPrize);
            ctx.LootBroken = false;

            // The opener's perks. CharacterStats implements ILootPersFlags directly (it exists only on
            // the player — PlayerController.Awake adds it), so there is no adapter class to keep in sync.
            ctx.Pers = user != null ? user.GetComponent<PFE.Systems.RPG.CharacterStats>() : null;

            ctx.Env = new RoomLootEnvironment(
                biom: _room != null ? _room.biome : 0,
                // AS3 `loc.itemsTip` (`<options items="…">`, Location.as:512). Not imported by the port
                // yet, so the `bibl` book roll cannot be taken here; eleven authored rooms use it. This is
                // an owner-only importer change (project rule #5) and is recorded rather than faked with a
                // guess at which rooms they are.
                itemsTip: string.Empty,
                actId: LootRuntime.LandActId,
                landRnd: LootRuntime.LandRnd,
                // AS3 `param1.prob != null` — a prob room, not a grid room. The port's discriminator is a
                // non-empty probId (written only by ProbRoomBuilder; ProbTransition.AdmitsGridStep reads
                // the same field).
                hasProb: _room != null && !string.IsNullOrEmpty(_room.probId),
                lacksWeapon: weaponId => WeaponLacks(user, weaponId));
        }

        /// <summary>
        /// AS3 <c>World.w.invent.weapons[id] == null || weapons[id].variant == 0</c> — the gate on the
        /// four <c>specweap</c> unique-weapon candidates (<c>LootGen.as:745-755</c>).
        ///
        /// <para><b>A missing inventory answers <c>false</c>, deliberately.</b> The branch <i>hands out</i>
        /// the weapon when this is true, so "cannot answer" must not read as "lacks it" — that would drop
        /// <c>lsword^1</c>, <c>antidrak^1</c>, <c>quick^1</c> and <c>mlau^1</c> into the world on every
        /// roll. Returning <c>false</c> means "assume the player has it", which is the safe direction: it
        /// withholds a unique weapon rather than duplicating one. It is an assumption and is named as one
        /// here rather than silently returning a constant from the adapter.</para>
        /// </summary>
        private static bool WeaponLacks(GameObject user, string weaponId)
        {
            if (user == null || string.IsNullOrEmpty(weaponId)) return false;

            PlayerInventory inventory = user.GetComponent<PlayerInventory>();
            GameInventory gameInventory = inventory != null ? inventory.Inventory : null;
            if (gameInventory == null) return false;

            GameWeaponInstance weapon = gameInventory.GetWeapon(weaponId);
            return weapon == null || weapon.Variant == 0;
        }

        /// <summary>
        /// Eject every rolled item as a world pickup near the container. Returns how many were actually
        /// spawned. A roll whose id resolves to no definition <b>in the table its tip names</b> is
        /// <b>named in a warning</b>, never dropped silently.
        /// </summary>
        private int SpillRolls(GameObject user, LootContext ctx)
        {
            // No scatter and no RNG here: the spread comes from the throw (LootFallRules.JumpVelocity),
            // which is the oracle's own mechanism and is seeded through the loot stream inside the
            // pickup. `ctx.Rng` is still consumed by the roll itself, above.
            int spawned = 0;

            for (int i = 0; i < ctx.Results.Count; i++)
            {
                LootRoll roll = ctx.Results[i];

                // A weapon roll's id lives in ContentType.Weapon, not ContentType.Item, so the item
                // resolver answers null for it — permanently, for every weapon. Asking the right table is
                // the whole fix for the "rolled 'r32' … it was not spawned" line in the play-test log;
                // asking the wrong one loses the weapon while losing nothing visible.
                if (LootTips.IsWeaponTip(roll.Tip))
                {
                    WeaponDefinition weapon = ResolveWeapon(user, roll.ItemId);
                    if (weapon == null)
                    {
                        Debug.LogWarning($"[ContainerPropPresenter] '{ResolvedCont}' rolled '{roll.ItemId}' " +
                                         "(tip '" + roll.Tip + "') but no WeaponDefinition resolves it — it " +
                                         "was not spawned. The tip names the weapon table, so this id is " +
                                         "absent from ContentType.Weapon rather than from the item table.");
                        continue;
                    }

                    // A weapon is one instance with its own condition, magazine and respect state, so the
                    // count is 1 whatever the roll asked for — AS3 forces weapons to kol 1 (Item.as:176-178).
                    //
                    // `Variant` and `Condition` ride along, exactly as on enemy drops: the roller computes
                    // the `^N` tier and `sost`, and `Invent.take` builds the instance with
                    // `hp = round(char[v].@maxhp * sost * multHP)` (Invent.as:1068-1075). Dropping them
                    // made a container's unique `lsword^1` arrive as a base `lsword` at 100% condition.
                    Vector3 weaponWhere = transform.position;
                    if (WorldItemPickup.Spawn(weapon, 1, weaponWhere, autoCollect: true,
                                              variant: roll.Variant,
                                              condition: roll.Condition * roll.HpMultiplier,
                                              jump: true, room: _room,
                                              fallSoundId: FallSoundFor(true, LootTips.Weapon, roll.ItemId),
                                              soundService: _soundService) != null)
                    {
                        spawned++;
                    }

                    continue;
                }

                ItemDefinition definition = ResolveItem(user, roll.ItemId);
                if (definition == null)
                {
                    // An armour roll resolves here: armour rows ARE item rows (they carry
                    // ItemType.Equipment), so they were never the missing half. Reported with the id and
                    // the tip so a genuinely absent row is a visible gap, not a silently thinner table.
                    Debug.LogWarning($"[ContainerPropPresenter] '{ResolvedCont}' rolled '{roll.ItemId}' " +
                                     "(tip '" + roll.Tip + "') but no ItemDefinition resolves it — it was " +
                                     "not spawned.");
                    continue;
                }

                Vector3 where = transform.position;
                if (WorldItemPickup.Spawn(definition, roll.Quantity, where, autoCollect: true,
                                          jump: true, room: _room,
                                          fallSoundId: FallSoundFor(false, roll.Tip, roll.ItemId),
                                          soundService: _soundService) != null)
                {
                    spawned++;
                }
            }

            return spawned;
        }

        /// <summary>
        /// The landing sample for one ejected item — AS3 <c>Loot.sndFall</c>, resolved by
        /// <see cref="LootFallRules.ResolveFallSoundId(ILootItemCatalog, bool, string, string)"/>.
        ///
        /// <para>Kept as a one-line local rather than inlined at the four call sites, because the three
        /// drop sites in the game must pass the same arguments in the same order: the ladder is
        /// tip-routed, and a call site that passed <c>isWeapon: false</c> for a weapon would silently fall
        /// back to <c>fall_item</c>.</para>
        /// </summary>
        private static string FallSoundFor(bool isWeapon, string tip, string itemId)
            => LootFallRules.ResolveFallSoundId(LootRuntime.Catalog, isWeapon, tip, itemId);

        /// <summary>
        /// Report any table key that matched no branch. AS3 is silent (the <c>if/else if</c> chain falls
        /// through), which is how <c>cont="*"</c> produced an empty container unnoticed for years (Q1).
        /// </summary>
        private void ReportUnmatched(LootContext ctx)
        {
            for (int i = 0; i < ctx.UnmatchedKeys.Count; i++)
            {
                Debug.LogWarning($"[ContainerPropPresenter] container key '{ctx.UnmatchedKeys[i]}' matched " +
                                 "no loot table — nothing was rolled. (AS3 is silent here; see Q1.)");
            }
        }

        private void ConfigureCollider()
        {
            if (_triggerCollider == null) return;

            if (!Admits(IsContainer, IsLooted))
            {
                // Not a container (or already empty): leave no target box, so the cursor probe cannot
                // select it and pressing E does nothing.
                _triggerCollider.enabled = false;
                return;
            }

            _triggerCollider.enabled = true;
            GetVisualBounds(out Vector2 size, out Vector2 offset);
            _triggerCollider.size = size;
            _triggerCollider.offset = offset;
        }

        private void GetVisualBounds(out Vector2 size, out Vector2 offset)
        {
            if (_renderer != null && _renderer.sprite != null)
            {
                size = (Vector2)_renderer.sprite.bounds.size;
                offset = (Vector2)_renderer.sprite.bounds.center;
                return;
            }

            float w = _visual != null ? Mathf.Max(0.2f, _visual.pixelSize.x * 0.01f) : 0.4f;
            float h = _visual != null ? Mathf.Max(0.2f, _visual.pixelSize.y * 0.01f) : 0.4f;
            size = new Vector2(w, h);
            offset = Vector2.zero;
        }
    }
}
